using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace PgInline.Interop;

/// <summary>One synchronous interop caller owns application I/O. Only bounded
/// chunks cross the native worker boundary. No user callback runs in PostgreSQL.</summary>
internal sealed class CopyTransfer : IDisposable
{
    private readonly bool _import;
    private readonly Func<Memory<byte>, CancellationToken, int>? _source;
    private readonly Stream? _destination;
    private readonly IProgress<long>? _progress;
    private readonly CancellationTokenSource _io = new();
    private readonly byte[] _scratch = new byte[64 * 1024];
    private readonly byte[] _header = new byte[5];
    private int _headerCount, _remaining, _bodyOffset;
    private byte[]? _body;
    private char _kind;
    private bool _began, _done, _completed, _ready;
    private PgFormat _format;
    private int _columns;
    private string? _tag;
    private PgSqlException? _sqlError;
    private Exception? _ioError;
    private long _bytes;
    internal ulong RequestId { get; set; }
    internal SessionHandle Session { get; set; }
    /// <summary>True only on the #88 S5 session path, where the caller
    /// already proved pool allocation + child-transport gate before any
    /// native COPY call; the default-only guard then stays skipped and
    /// the cancel below routes strictly by <see cref="Session"/>.</summary>
    internal bool SessionPrevalidated { get; set; }
    internal PgSqlException? SqlError => _sqlError;
    internal Exception? IoError => _ioError;

    internal CopyTransfer(bool import, Func<Memory<byte>, CancellationToken, int>? source,
        Stream? destination, IProgress<long>? progress)
    {
        _import = import;
        _source = source;
        _destination = destination;
        _progress = progress;
    }

    internal void StopIo()
    {
        // Cancellation is also allowed during application stream I/O. A user
        // cancellation handler must never escape a native callback or timer.
        try { _io.Cancel(); }
        catch (AggregateException) { }
    }

    private void FailedIo(Exception error)
    {
        _ioError ??= error;
        // A non-default session is rejected here, before any native cancel
        // (callers in native callbacks catch and map it to a failed transfer),
        // unless the S5 session path prevalidated allocation+gate.
        if (!SessionPrevalidated)
            Session.ValidateSupported();
        NativeMethods.Cancel(Session.Value, RequestId);
        StopIo();
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static unsafe int Read(nint context, byte* bytes, nuint capacity)
    {
        try
        {
            var transfer = (CopyTransfer)GCHandle.FromIntPtr(context).Target!;
            return transfer.ReadInput(new Span<byte>(bytes, checked((int)capacity)));
        }
        catch (Exception) { return -1; }
    }

    private int ReadInput(Span<byte> destination)
    {
        try
        {
            if (!_import || !_began || _source is null)
                throw new InvalidDataException("COPY input requested before CopyInResponse.");
            if (_ioError is not null) return -1;
            _io.Token.ThrowIfCancellationRequested();
            int capacity = Math.Min(destination.Length, _scratch.Length);
            int count = _source(_scratch.AsMemory(0, capacity), _io.Token);
            _io.Token.ThrowIfCancellationRequested();
            if ((uint)count > (uint)capacity)
                throw new InvalidDataException("COPY source returned an invalid byte count.");
            _scratch.AsSpan(0, count).CopyTo(destination);
            if (count != 0) Advance(count);
            return count;
        }
        catch (Exception ex) { FailedIo(ex); return -1; }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static unsafe int Write(nint context, byte* bytes, nuint count)
    {
        try
        {
            var transfer = (CopyTransfer)GCHandle.FromIntPtr(context).Target!;
            transfer.Receive(new ReadOnlySpan<byte>(bytes, checked((int)count)));
            return 0;
        }
        catch (Exception) { return 1; } // malformed protocol, not application I/O
    }

    private void Receive(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            if (_ready) throw new InvalidDataException("COPY response continued after ReadyForQuery.");
            if (_headerCount != 5)
            {
                int count = Math.Min(5 - _headerCount, bytes.Length);
                bytes[..count].CopyTo(_header.AsSpan(_headerCount));
                _headerCount += count;
                bytes = bytes[count..];
                if (_headerCount != 5) continue;
                _kind = (char)_header[0];
                int size = BinaryPrimitives.ReadInt32BigEndian(_header.AsSpan(1));
                if (size < 4) throw new InvalidDataException("Invalid COPY message length.");
                _remaining = size - 4;
                _bodyOffset = 0;
                // CopyData can be arbitrarily large; stream its body directly.
                // All other COPY protocol control frames are small.
                if (_kind != 'd')
                {
                    if (_remaining > 1024 * 1024) throw new InvalidDataException("Oversized COPY control message.");
                    _body = new byte[_remaining];
                }
                else
                {
                    if (_import || !_began || _done || _completed || _sqlError is not null)
                        throw new InvalidDataException("Unexpected CopyData response.");
                    _body = null;
                }
                if (_remaining == 0) FinishFrame();
                continue;
            }

            int n = Math.Min(_remaining, bytes.Length);
            if (_kind == 'd') WriteOutput(bytes[..n]);
            else bytes[..n].CopyTo(_body!.AsSpan(_bodyOffset));
            bytes = bytes[n..];
            _bodyOffset += n;
            _remaining -= n;
            if (_remaining == 0) FinishFrame();
        }
    }

    private void FinishFrame()
    {
        ReadOnlySpan<byte> body = _body;
        switch (_kind)
        {
            case 'G':
            case 'H':
                if (_began || _completed || _sqlError is not null || (_kind == 'G') != _import || body.Length < 3)
                    throw new InvalidDataException("Unexpected COPY format response.");
                _columns = BinaryPrimitives.ReadUInt16BigEndian(body[1..]);
                if (body[0] > 1 || body.Length != 3 + 2 * _columns)
                    throw new InvalidDataException("Invalid COPY format response.");
                _format = (PgFormat)body[0];
                for (int i = 0; i < _columns; i++)
                    if (BinaryPrimitives.ReadUInt16BigEndian(body[(3 + 2 * i)..]) != body[0])
                        throw new InvalidDataException("Mixed or invalid COPY column formats.");
                _began = true;
                break;
            case 'd':
                break;
            case 'c':
                if (_import || !_began || _done || !body.IsEmpty)
                    throw new InvalidDataException("Unexpected CopyDone response.");
                _done = true;
                break;
            case 'C':
                if (!_began || _completed || (!_import && !_done) || _sqlError is not null)
                    throw new InvalidDataException("Unexpected COPY CommandComplete.");
                _tag = WireResult.ReadCommandTag(body);
                if (!_tag.StartsWith("COPY ", StringComparison.Ordinal) || !PgResult.ParseAffectedRows(_tag).HasValue)
                    throw new InvalidDataException("Invalid COPY command tag.");
                _completed = true;
                break;
            case 'E':
                if (_sqlError is not null)
                    throw new InvalidDataException("Unexpected duplicate COPY ErrorResponse.");
                _sqlError = WireResult.ReadError(body);
                break;
            case 'Z':
                if (body.Length != 1 || (body[0] != (byte)'I' && body[0] != (byte)'T' && body[0] != (byte)'E') ||
                    (!_completed && _sqlError is null))
                    throw new InvalidDataException("COPY did not reach a valid ReadyForQuery.");
                _ready = true;
                break;
            case 'N': // NoticeResponse
            case 'S': // ParameterStatus
            case 'A': // NotificationResponse
                break;
            default:
                throw new InvalidDataException($"Unsupported COPY response message '{_kind}'.");
        }
        _headerCount = 0;
        _remaining = _bodyOffset = 0;
        _body = null;
    }

    private void WriteOutput(ReadOnlySpan<byte> bytes)
    {
        if (_ioError is not null) return; // still consume protocol to ReadyForQuery
        try
        {
            _io.Token.ThrowIfCancellationRequested();
            while (!bytes.IsEmpty)
            {
                int count = Math.Min(_scratch.Length, bytes.Length);
                bytes[..count].CopyTo(_scratch);
                _destination!.WriteAsync(_scratch.AsMemory(0, count), _io.Token).AsTask().GetAwaiter().GetResult();
                Advance(count);
                bytes = bytes[count..];
            }
        }
        catch (Exception ex) { FailedIo(ex); }
    }

    private void Advance(int count)
    {
        _bytes = checked(_bytes + count);
        _progress?.Report(_bytes);
    }

    internal PgCopyResult GetResult()
    {
        if (!_ready || _headerCount != 0 || !_completed || _tag is null)
            throw new InvalidDataException("Incomplete COPY response.");
        if (_ioError is not null) ExceptionDispatchInfo.Capture(_ioError).Throw();
        return new PgCopyResult(PgResult.ParseAffectedRows(_tag)!.Value, _bytes, _format, _columns, _tag);
    }

    public void Dispose() => _io.Dispose();
}
