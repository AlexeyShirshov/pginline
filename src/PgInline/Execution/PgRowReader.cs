using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using PgInline.Interop;

namespace PgInline;

/// <summary>Sequential, one-row-at-a-time reader. The native producer is
/// backpressured by bounded buffers; the buffered row path materializes an
/// individual row in managed memory, while field streaming delivers one
/// field's portions without materializing the row. No other session command
/// can run until the reader ends.</summary>
public sealed class PgRowReader : IDisposable, IAsyncDisposable
{
    private const int MaxTransportChunkSize = 64 * 1024;

    private readonly IReaderOwner? _owner;
    private readonly Channel<byte[]> _channel;
    private readonly TaskCompletionSource<Exception?> _producer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly object _lifetimeGate = new();
    private readonly CancellationTokenSource _cancellation;
    private readonly CancellationTokenSource _discard = new();
    private readonly CancellationToken _token, _discardToken;
    private bool _resourcesReleased;
    private readonly byte[] _header = new byte[5];
    private byte[]? _chunk;
    private int _chunkOffset;
    private string?[]? _row;
    private byte[]?[]? _binaryRow;
    private readonly bool _binaryResults;
    private IPgBinaryTypeCatalog? _binaryCatalog;

    // Catalog bound at reader creation from the owning PgInline lifetime
    // (tests may set a fake seam). Streaming cannot fetch the catalog while
    // the reader owns the session, so production streaming enum/domain
    // reads use only mappings already cached in this lifetime and refuse
    // explicitly otherwise; see PgInline.BinaryCatalog.cs.
    internal IPgBinaryTypeCatalog? BinaryCatalog
    {
        get => _binaryCatalog;
        set => _binaryCatalog = value;
    }
    private bool _hasResult, _resultEnded, _finished, _disposed;
    private readonly byte[] _fieldCount = new byte[2];
    private readonly byte[] _fieldSize = new byte[4];
    private bool _streamingRow, _fieldEndPending;
    private int _streamNextField, _streamCurrentField = -1, _streamFieldRemaining, _streamRowRemaining;

    internal PgRowReader(IReaderOwner owner, CancellationToken token, PgFormat resultFormat = PgFormat.Text,
        IPgBinaryTypeCatalog? binaryCatalog = null)
        : this(owner, CreateTransportChannel(), token, resultFormat, binaryCatalog)
    {
    }

    // Internal seam for managed-boundary unit tests without an engine: the
    // owner is null (release then skips the reservation) and the caller feeds
    // the transport channel directly and completes it via CompleteProducer.
    internal PgRowReader(IReaderOwner? owner, Channel<byte[]> transport, CancellationToken token,
        PgFormat resultFormat = PgFormat.Text, IPgBinaryTypeCatalog? binaryCatalog = null)
    {
        _owner = owner;
        _channel = transport;
        _binaryCatalog = binaryCatalog;
        _binaryResults = resultFormat == PgFormat.Binary;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _token = _cancellation.Token;
        _discardToken = _discard.Token;
    }

    private static Channel<byte[]> CreateTransportChannel() => Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });

    private sealed class StreamResultEndedException : Exception;

    internal CancellationToken Token => _token;

    public IReadOnlyList<PgField> Fields { get; private set; } = Array.Empty<PgField>();
    public int FieldCount => Fields.Count;
    public string CommandTag { get; private set; } = "";
    public long? AffectedRows => PgResult.ParseAffectedRows(CommandTag);

    public int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        for (int i = 0; i < Fields.Count; ++i)
            if (string.Equals(Fields[i].Name, name, StringComparison.Ordinal)) return i;
        throw new IndexOutOfRangeException(name);
    }

    private string?[] CurrentRow => _row ?? throw new InvalidOperationException("The reader is not positioned on a row.");
    private bool IsBinary(int ordinal) => Fields[ordinal].Format == PgFormat.Binary;
    private byte[]? BinaryValue(int ordinal) =>
        (_binaryRow ?? throw new InvalidOperationException("The reader is not positioned on a row."))[ordinal];

    public bool IsNull(int ordinal) =>
        IsBinary(ordinal) ? BinaryValue(ordinal) is null : CurrentRow[ordinal] is null;

    public string? GetText(int ordinal) =>
        IsBinary(ordinal)
            ? throw new InvalidOperationException("The field is in binary result format and has no text representation; read it with a typed getter.")
            : CurrentRow[ordinal];

    public T Get<T>(int ordinal)
    {
        if (IsBinary(ordinal))
        {
            byte[] value = BinaryValue(ordinal) ?? throw new InvalidOperationException("The PostgreSQL field is NULL.");
            using var catalogScope = PgBinaryCatalogAmbient.Enter(_binaryCatalog);
            return PgScalarCodec.DecodeBinary<T>(Fields[ordinal].TypeOid, value);
        }
        return PgScalarCodec.Decode<T>(Fields[ordinal].TypeOid,
            CurrentRow[ordinal] ?? throw new InvalidOperationException("The PostgreSQL field is NULL."));
    }

    public T Get<T>(int ordinal, PgCodec<T> codec) => GetValue(ordinal, codec).Value;

    public PgValue<T> GetValue<T>(int ordinal, PgCodec<T> codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        if (!IsBinary(ordinal))
            return codec.Read(Fields[ordinal].TypeOid, CurrentRow[ordinal]);
        using var catalogScope = PgBinaryCatalogAmbient.Enter(_binaryCatalog);
        return codec.ReadBinary(Fields[ordinal].TypeOid, BinaryValue(ordinal));
    }

    public T? GetNullable<T>(int ordinal) where T : struct => IsNull(ordinal) ? null : Get<T>(ordinal);

    /// <summary>Reads the next portion of one field's value without materializing
    /// the row. Portions are the field's wire bytes (the UTF-8 text representation
    /// returned by <see cref="GetText(int)"/>) in order, each at most one 64 KiB
    /// transport chunk and possibly less when the transport chunk ends earlier.
    /// A <see langword="null"/> portion means the field is SQL NULL and has been
    /// consumed; an empty array means the field is fully delivered (also the single
    /// result for an empty field). The first call for an ordinal advances to the
    /// next row, skipping fields before it; calling with the same ordinal after the
    /// end marker does the same, while calling with a different ordinal abandons
    /// the remainder of the current field (skipped cleanly, never mixed into the
    /// next field, row or result) and continues on this row when the target is
    /// ahead. Row getters are not positioned while a field is being streamed;
    /// <see cref="ReadAsync(CancellationToken)"/> and
    /// <see cref="NextResultAsync(CancellationToken)"/> skip any remainder first.</summary>
    public byte[]? ReadFieldChunk(int ordinal) => ReadFieldChunkAsync(ordinal).GetAwaiter().GetResult();

    /// <summary>Asynchronous counterpart of <see cref="ReadFieldChunk(int)"/>.</summary>
    public async Task<byte[]?> ReadFieldChunkAsync(int ordinal, CancellationToken cancellationToken = default)
    {
        if ((uint)ordinal >= (uint)Fields.Count)
            throw new ArgumentOutOfRangeException(nameof(ordinal));
        await _readGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var registration = cancellationToken.UnsafeRegister(static value => ((PgRowReader)value!).Abort(), this);
            if (_finished || !_hasResult || _resultEnded)
                throw new InvalidOperationException("The reader has no active result row to stream.");
            _discardToken.ThrowIfCancellationRequested();
            try
            {
                return await ReadFieldChunkCoreAsync(ordinal).ConfigureAwait(false);
            }
            catch (StreamResultEndedException)
            {
                throw new InvalidOperationException(
                    "The current result has ended; use NextResultAsync to move to the next result.");
            }
            catch (Exception ex)
            {
                if (!_finished && !_disposed) await FailReadAsync(ex).ConfigureAwait(false);
                throw;
            }
        }
        finally { _readGate.Release(); }
    }

    private async Task<byte[]?> ReadFieldChunkCoreAsync(int ordinal)
    {
        if (_fieldEndPending)
        {
            _fieldEndPending = false;
            if (_streamNextField == ordinal + 1) return Array.Empty<byte>();
        }
        if (_streamingRow && _streamCurrentField >= 0 && ordinal != _streamCurrentField)
            await SkipStreamFieldRemainderAsync().ConfigureAwait(false);
        if (!_streamingRow || ordinal < _streamNextField)
        {
            if (_streamingRow) await SkipStreamRowRemainderAsync().ConfigureAwait(false);
            _row = null;
            if (!await AdvanceToStreamRowAsync().ConfigureAwait(false))
                throw new StreamResultEndedException();
        }
        while (_streamNextField < ordinal)
        {
            int skipped = await ReadStreamFieldSizeAsync().ConfigureAwait(false);
            if (skipped > 0) await SkipStreamBytesAsync(skipped).ConfigureAwait(false);
            _streamNextField++;
        }
        if (_streamCurrentField < 0)
        {
            int size = await ReadStreamFieldSizeAsync().ConfigureAwait(false);
            if (size < 0)
            {
                _streamNextField++;
                return null;
            }
            if (size == 0)
            {
                _streamNextField++;
                return Array.Empty<byte>();
            }
            _streamCurrentField = ordinal;
            _streamFieldRemaining = size;
        }
        byte[] chunk = await TakeStreamChunkAsync(Math.Min(_streamFieldRemaining, MaxTransportChunkSize)).ConfigureAwait(false);
        _streamFieldRemaining -= chunk.Length;
        if (_streamFieldRemaining == 0)
        {
            _streamCurrentField = -1;
            _streamNextField++;
            _fieldEndPending = true;
        }
        return chunk;
    }

    private async Task<bool> AdvanceToStreamRowAsync()
    {
        while (true)
        {
            var (kind, length) = await HeaderAsync().ConfigureAwait(false);
            switch (kind)
            {
                case 'D':
                    await ConsumeAsync(_fieldCount, _fieldCount.Length, copy: true).ConfigureAwait(false);
                    int count = BinaryPrimitives.ReadUInt16BigEndian(_fieldCount);
                    if (count != Fields.Count)
                        throw new InvalidDataException("DataRow does not match RowDescription.");
                    _streamingRow = true;
                    _streamNextField = 0;
                    _streamCurrentField = -1;
                    _streamFieldRemaining = 0;
                    _fieldEndPending = false;
                    _streamRowRemaining = length - _fieldCount.Length;
                    return true;
                case 'C':
                    CommandTag = WireResult.ReadCommandTag(await BodyAsync(length).ConfigureAwait(false));
                    _resultEnded = true;
                    return false;
                case 'E':
                    await ErrorAsync(length).ConfigureAwait(false);
                    throw new InvalidDataException("Unreachable error response.");
                case 'Z':
                case 'T':
                case 'I':
                    throw new InvalidDataException("Result ended without CommandComplete.");
                default:
                    await SkipAsync(length).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task<int> ReadStreamFieldSizeAsync()
    {
        await ConsumeAsync(_fieldSize, _fieldSize.Length, copy: true).ConfigureAwait(false);
        _streamRowRemaining -= _fieldSize.Length;
        int size = BinaryPrimitives.ReadInt32BigEndian(_fieldSize);
        if (size < -1 || size > _streamRowRemaining)
            throw new InvalidDataException("Invalid field length.");
        return size;
    }

    private async Task SkipStreamBytesAsync(int count)
    {
        await SkipAsync(count).ConfigureAwait(false);
        _streamRowRemaining -= count;
    }

    private async Task SkipStreamFieldRemainderAsync()
    {
        if (_streamCurrentField < 0) return;
        await SkipStreamBytesAsync(_streamFieldRemaining).ConfigureAwait(false);
        _streamFieldRemaining = 0;
        _streamCurrentField = -1;
        _streamNextField++;
    }

    private async Task SkipStreamRowRemainderAsync()
    {
        if (!_streamingRow) return;
        _fieldEndPending = false;
        await SkipStreamFieldRemainderAsync().ConfigureAwait(false);
        while (_streamNextField < Fields.Count)
        {
            int size = await ReadStreamFieldSizeAsync().ConfigureAwait(false);
            if (size > 0) await SkipStreamBytesAsync(size).ConfigureAwait(false);
            _streamNextField++;
        }
        if (_streamRowRemaining != 0)
            throw new InvalidDataException("Unexpected trailing PostgreSQL message bytes.");
        _streamingRow = false;
    }

    private async Task<byte[]> TakeStreamChunkAsync(int maxCount)
    {
        while (true)
        {
            _discardToken.ThrowIfCancellationRequested();
            if (_chunk is null || _chunkOffset == _chunk.Length)
            {
                _chunk = null;
                if (!await FillChunkAsync().ConfigureAwait(false)) continue;
                _chunkOffset = 0;
            }
            var chunk = _chunk!;
            int n = Math.Min(maxCount, chunk.Length - _chunkOffset);
            byte[] portion = chunk.AsMemory(_chunkOffset, n).ToArray();
            _chunkOffset += n;
            _streamRowRemaining -= n;
            return portion;
        }
    }

    private async Task<bool> FillChunkAsync()
    {
        if (!await _channel.Reader.WaitToReadAsync(_discardToken).ConfigureAwait(false))
        {
            var failure = await _producer.Task.ConfigureAwait(false);
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            throw new EndOfStreamException("PostgreSQL stream ended before ReadyForQuery.");
        }
        return _channel.Reader.TryRead(out _chunk);
    }

    /// <summary>Request cooperative cancellation and stop delivering rows.
    /// The session remains reserved until native recovery finishes.</summary>
    public void Cancel() => Abort();

    internal void Abort()
    {
        lock (_lifetimeGate)
        {
            if (_resourcesReleased) return;
            _cancellation.Cancel();
            _discard.Cancel();
        }
    }

    internal void StopOutput()
    {
        lock (_lifetimeGate)
        {
            if (!_resourcesReleased) _discard.Cancel();
        }
    }

    // Called on the managed interop dispatcher, never on PostgreSQL's worker.
    // No managed exception may cross the C callback boundary.
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static unsafe int Receive(nint context, byte* bytes, nuint count)
    {
        try
        {
            var reader = (PgRowReader)GCHandle.FromIntPtr(context).Target!;
            while (count != 0 && !reader._discardToken.IsCancellationRequested)
            {
                int n = count > (nuint)MaxTransportChunkSize ? MaxTransportChunkSize : checked((int)count);
                byte[] chunk = new ReadOnlySpan<byte>(bytes, n).ToArray();
                try
                {
                    reader._channel.Writer.WriteAsync(chunk, reader._discardToken).AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (reader._discardToken.IsCancellationRequested)
                {
                    break;
                }
                bytes += n;
                count -= (nuint)n;
            }
            return 0; // discard still consumes native output to its boundary
        }
        catch (Exception) { return 1; }
    }

    internal void CompleteProducer(Exception? error)
    {
        _producer.TrySetResult(error);
        _channel.Writer.TryComplete();
    }

    internal async Task<PgRowReader> InitializeAsync()
    {
        await _readGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _ = await FindResultAsync().ConfigureAwait(false);
            return this;
        }
        catch (Exception ex)
        {
            if (!_finished && !_disposed) await FailReadAsync(ex).ConfigureAwait(false);
            throw;
        }
        finally { _readGate.Release(); }
    }

    public bool Read() => ReadAsync().GetAwaiter().GetResult();
    public bool NextResult() => NextResultAsync().GetAwaiter().GetResult();

    public async Task<bool> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _readGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var registration = cancellationToken.UnsafeRegister(static value => ((PgRowReader)value!).Abort(), this);
            if (_finished) return false;
            _discardToken.ThrowIfCancellationRequested();
            _row = null;
            _binaryRow = null;
            if (!_hasResult || _resultEnded) return false;
            if (_streamingRow) await SkipStreamRowRemainderAsync().ConfigureAwait(false);
            return await ReadRowAsync(materialize: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_finished && !_disposed) await FailReadAsync(ex).ConfigureAwait(false);
            throw;
        }
        finally { _readGate.Release(); }
    }

    public async Task<bool> NextResultAsync(CancellationToken cancellationToken = default)
    {
        await _readGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var registration = cancellationToken.UnsafeRegister(static value => ((PgRowReader)value!).Abort(), this);
            if (_finished) return false;
            _discardToken.ThrowIfCancellationRequested();
            _row = null;
            _binaryRow = null;
            if (_streamingRow) await SkipStreamRowRemainderAsync().ConfigureAwait(false);
            while (_hasResult && !_resultEnded)
                _ = await ReadRowAsync(materialize: false).ConfigureAwait(false);
            if (_finished) return false;
            return await FindResultAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_finished && !_disposed) await FailReadAsync(ex).ConfigureAwait(false);
            throw;
        }
        finally { _readGate.Release(); }
    }

    private async Task<bool> FindResultAsync()
    {
        _hasResult = false;
        _resultEnded = false;
        _binaryRow = null;
        Fields = Array.Empty<PgField>();
        CommandTag = "";
        while (true)
        {
            var (kind, length) = await HeaderAsync().ConfigureAwait(false);
            switch (kind)
            {
                case 'T':
                    Fields = Array.AsReadOnly(WireResult.ReadFields(await BodyAsync(length).ConfigureAwait(false), _binaryResults));
                    _hasResult = true;
                    return true;
                case 'C':
                    CommandTag = WireResult.ReadCommandTag(await BodyAsync(length).ConfigureAwait(false));
                    _hasResult = _resultEnded = true;
                    return true;
                case 'I':
                    if (length != 0) throw new InvalidDataException("Malformed EmptyQueryResponse.");
                    _hasResult = _resultEnded = true;
                    return true;
                case 'E':
                    await ErrorAsync(length).ConfigureAwait(false);
                    throw new InvalidDataException("Unreachable error response.");
                case 'Z':
                    await ReadyAsync(length).ConfigureAwait(false);
                    return false;
                case 'D':
                case 'G':
                case 'H':
                case 'W':
                    throw new NotSupportedException("Unexpected row or unsupported COPY response.");
                default:
                    await SkipAsync(length).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task<bool> ReadRowAsync(bool materialize)
    {
        while (true)
        {
            var (kind, length) = await HeaderAsync().ConfigureAwait(false);
            switch (kind)
            {
                case 'D':
                    if (materialize)
                    {
                        if (_binaryResults)
                        {
                            (_row, _binaryRow) = WireResult.ReadRowValues(await BodyAsync(length).ConfigureAwait(false), Fields);
                        }
                        else
                        {
                            _row = WireResult.ReadRow(await BodyAsync(length).ConfigureAwait(false), Fields.Count);
                            _binaryRow = null;
                        }
                    }
                    else
                        await SkipAsync(length).ConfigureAwait(false);
                    return true;
                case 'C':
                    CommandTag = WireResult.ReadCommandTag(await BodyAsync(length).ConfigureAwait(false));
                    _resultEnded = true;
                    return false;
                case 'E':
                    await ErrorAsync(length).ConfigureAwait(false);
                    throw new InvalidDataException("Unreachable error response.");
                case 'Z':
                case 'T':
                case 'I':
                    throw new InvalidDataException("Result ended without CommandComplete.");
                default:
                    await SkipAsync(length).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task ErrorAsync(int length)
    {
        var error = WireResult.ReadError(await BodyAsync(length).ConfigureAwait(false));
        await DrainAsync(error).ConfigureAwait(false);
    }

    private async Task DrainAsync(PgSqlException? error = null)
    {
        while (!_finished)
        {
            var (kind, length) = await HeaderAsync().ConfigureAwait(false);
            if (kind == 'Z')
            {
                await ReadyAsync(length).ConfigureAwait(false);
                break;
            }
            if (kind == 'E')
            {
                var next = WireResult.ReadError(await BodyAsync(length).ConfigureAwait(false));
                error ??= next;
            }
            else
                await SkipAsync(length).ConfigureAwait(false);
        }
        if (error is not null) throw error;
    }

    private async Task ReadyAsync(int length)
    {
        if (length != 1) throw new InvalidDataException("Invalid ReadyForQuery length.");
        byte[] status = await BodyAsync(length).ConfigureAwait(false);
        if (status[0] != (byte)'I' && status[0] != (byte)'T' && status[0] != (byte)'E')
            throw new InvalidDataException("Invalid ReadyForQuery state.");
        await FinishAsync().ConfigureAwait(false);
    }

    private async Task<(char Kind, int Length)> HeaderAsync()
    {
        await ConsumeAsync(_header, _header.Length, copy: true).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32BigEndian(_header.AsSpan(1));
        if (size < 4 || size > 0x3fffffff)
            throw new InvalidDataException("PostgreSQL message exceeds the supported per-frame size.");
        return ((char)_header[0], size - 4);
    }

    private async Task<byte[]> BodyAsync(int length)
    {
        var body = new byte[length];
        await ConsumeAsync(body, length, copy: true).ConfigureAwait(false);
        return body;
    }

    private Task SkipAsync(int length) => ConsumeAsync(Memory<byte>.Empty, length, copy: false);

    private async Task ConsumeAsync(Memory<byte> destination, int count, bool copy)
    {
        while (count > 0)
        {
            _discardToken.ThrowIfCancellationRequested();
            if (_chunk is null || _chunkOffset == _chunk.Length)
            {
                _chunk = null;
                if (!await FillChunkAsync().ConfigureAwait(false)) continue;
                _chunkOffset = 0;
            }
            var chunk = _chunk!;
            int n = Math.Min(count, chunk.Length - _chunkOffset);
            if (copy)
            {
                chunk.AsMemory(_chunkOffset, n).CopyTo(destination);
                destination = destination[n..];
            }
            _chunkOffset += n;
            count -= n;
        }
    }

    private async Task FinishAsync()
    {
        var error = await _producer.Task.ConfigureAwait(false);
        _finished = true;
        _row = null;
        _binaryRow = null;
        Release();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    private async Task FailReadAsync(Exception original)
    {
        if (_finished) return;
        Abort();
        var error = await _producer.Task.ConfigureAwait(false);
        _finished = true;
        _row = null;
        _binaryRow = null;
        Release();
        if (error is not null && original is OperationCanceledException or EndOfStreamException)
            ExceptionDispatchInfo.Capture(error).Throw();
    }

    private void Release()
    {
        lock (_lifetimeGate)
        {
            if (_resourcesReleased) return;
            _resourcesReleased = true;
            _cancellation.Dispose();
            _discard.Dispose();
            _chunk = null;
            _streamingRow = false;
            _fieldEndPending = false;
            _streamCurrentField = -1;
            _streamFieldRemaining = 0;
            _streamRowRemaining = 0;
            _streamNextField = 0;
            while (_channel.Reader.TryRead(out _)) { }
        }
        _owner?.ReleaseReader(this);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        await _readGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            _row = null;
            _binaryRow = null;
            if (_finished) return;
            // Normal early disposal drains the query, preserving transactions.
            // Cancellation/disposal of the session switches the producer to discard.
            try
            {
                if (_discardToken.IsCancellationRequested)
                    await FinishAsync().ConfigureAwait(false);
                else
                {
                    if (_streamingRow) await SkipStreamRowRemainderAsync().ConfigureAwait(false);
                    await DrainAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (!_finished) await FailReadAsync(ex).ConfigureAwait(false);
                if (ex is not OperationCanceledException) throw;
            }
        }
        finally { _readGate.Release(); }
    }
}
