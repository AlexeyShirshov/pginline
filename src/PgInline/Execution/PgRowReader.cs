using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using PgInline.Interop;

namespace PgInline;

/// <summary>Sequential, one-row-at-a-time reader. The native producer is
/// backpressured by bounded buffers; an individual row is materialized in
/// managed memory. No other session command can run until the reader ends.</summary>
public sealed class PgRowReader : IDisposable, IAsyncDisposable
{
    private readonly IReaderOwner _owner;
    private readonly Channel<byte[]> _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });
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

    internal PgRowReader(IReaderOwner owner, CancellationToken token, PgFormat resultFormat = PgFormat.Text,
        IPgBinaryTypeCatalog? binaryCatalog = null)
    {
        _owner = owner;
        _binaryCatalog = binaryCatalog;
        _binaryResults = resultFormat == PgFormat.Binary;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _token = _cancellation.Token;
        _discardToken = _discard.Token;
    }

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
                int n = count > (nuint)(64 * 1024) ? 64 * 1024 : checked((int)count);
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
                if (!await _channel.Reader.WaitToReadAsync(_discardToken).ConfigureAwait(false))
                {
                    var failure = await _producer.Task.ConfigureAwait(false);
                    if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
                    throw new EndOfStreamException("PostgreSQL stream ended before ReadyForQuery.");
                }
                if (!_channel.Reader.TryRead(out _chunk)) continue;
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
            while (_channel.Reader.TryRead(out _)) { }
        }
        _owner.ReleaseReader(this);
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
                    await DrainAsync().ConfigureAwait(false);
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
