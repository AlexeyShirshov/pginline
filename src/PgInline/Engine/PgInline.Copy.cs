using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using PgInline.Interop;

namespace PgInline;

/// <summary>Native COPY completion. Bytes count transfer payload, not wire framing
/// or durable effects. Rows is PostgreSQL's actual COPY command count.</summary>
public sealed record PgCopyResult(long Rows, long BytesTransferred, PgFormat Format, int ColumnCount, string CommandTag);

public sealed partial class PgInline
{
    public PgCopyResult CopyFrom(string sql, Stream source, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyFromAsync(sql, source, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyFromAsync(string sql, Stream source, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        SubmitCopyFrom(sql, source, options, progress, null);

    public PgCopyResult CopyTo(string sql, Stream destination, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyToAsync(sql, destination, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyToAsync(string sql, Stream destination, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        SubmitCopyTo(sql, destination, options, progress, null);

    /// <summary>Typed binary COPY FROM. Supply exact target column OIDs in SQL
    /// order, and rows of immutable parameters. The engine validates column
    /// OIDs/format before consuming the enumerable. Enumeration is lazy.</summary>
    public PgCopyResult CopyBinary(string sql, IReadOnlyList<uint> columnTypeOids, IEnumerable<PgParameter[]> rows,
        PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyBinaryAsync(sql, columnTypeOids, rows, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyBinaryAsync(string sql, IReadOnlyList<uint> columnTypeOids, IEnumerable<PgParameter[]> rows,
        PgCommandOptions options = default, IProgress<long>? progress = null) =>
        SubmitBinaryCopy(sql, columnTypeOids, rows, options, progress, null);

    internal Task<PgCopyResult> SubmitCopyFrom(string sql, Stream source, PgCommandOptions options,
        IProgress<long>? progress, PgTransaction? transaction)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("COPY source must be readable.", nameof(source));
        options.Validate();
        byte[] packet = WireRequest.Simple(sql);
        return Enqueue(() =>
        {
            using var transfer = new CopyTransfer(true,
                (memory, token) => source.ReadAsync(memory, token).AsTask().GetAwaiter().GetResult(), null, progress);
            return RunCopy(packet, transfer, true, null, options, transaction);
        }, options.CancellationToken);
    }

    internal Task<PgCopyResult> SubmitCopyTo(string sql, Stream destination, PgCommandOptions options,
        IProgress<long>? progress, PgTransaction? transaction)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("COPY destination must be writable.", nameof(destination));
        options.Validate();
        byte[] packet = WireRequest.Simple(sql);
        return Enqueue(() =>
        {
            using var transfer = new CopyTransfer(false, null, destination, progress);
            return RunCopy(packet, transfer, false, null, options, transaction);
        }, options.CancellationToken);
    }

    internal Task<PgCopyResult> SubmitBinaryCopy(string sql, IReadOnlyList<uint> columnTypeOids,
        IEnumerable<PgParameter[]> rows, PgCommandOptions options, IProgress<long>? progress, PgTransaction? transaction)
    {
        ArgumentNullException.ThrowIfNull(columnTypeOids);
        ArgumentNullException.ThrowIfNull(rows);
        uint[] types = columnTypeOids.ToArray();
        if (types.Length == 0 || types.Length > short.MaxValue || types.Contains(0u))
            throw new ArgumentException("Specify nonzero OIDs for the binary COPY columns.", nameof(columnTypeOids));
        options.Validate();
        byte[] packet = WireRequest.Simple(sql);
        return Enqueue(() =>
        {
            var source = new BinaryCopyInput(types, rows);
            try
            {
                using var transfer = new CopyTransfer(true, source.Read, null, progress);
                var result = RunCopy(packet, transfer, true, types, options, transaction);
                source.Dispose();
                return result;
            }
            catch
            {
                // Preserve the actual SQL or source error if cleanup also fails.
                try { source.Dispose(); } catch (Exception) { }
                throw;
            }
        }, options.CancellationToken);
    }

    private unsafe PgCopyResult RunCopy(byte[] packet, CopyTransfer transfer, bool import, uint[]? types,
        PgCommandOptions options, PgTransaction? transaction)
    {
        EnsureUsable();
        if (transaction is not null) EnsureTransaction(transaction);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken, _copyShutdown.Token);
        linked.Token.ThrowIfCancellationRequested();
        ulong id = checked(++_nextRequest);
        transfer.RequestId = id;
        transfer.Session = _session;
        using var control = new CommandControl(id, options with { CancellationToken = linked.Token }, transfer.StopIo, _session);
        var handle = GCHandle.Alloc(transfer);
        try
        {
            fixed (byte* input = packet)
            fixed (uint* expected = types)
            {
                delegate* unmanaged[Cdecl]<nint, byte*, nuint, int> read = import ? &CopyTransfer.Read : null;
                _session.ValidateSupported();
                int rc = NativeMethods.Copy(_session.Value, input, (nuint)packet.Length, id, import ? 1 : 2,
                    expected, types?.Length ?? -1, read, &CopyTransfer.Write,
                    GCHandle.ToIntPtr(handle), out byte ready, out var output);
                try
                {
                    if (rc != 0 && rc != 1) Fail();
                    CheckStatus(rc, output, "Native COPY failed");
                    SetState((PgTransactionState)ready);
                    if (transfer.SqlError is { } sqlError)
                    {
                        Exception translated = control.Translate(sqlError);
                        if (!ReferenceEquals(translated, sqlError)) throw translated;
                        if (transfer.IoError is { } ioError && sqlError.SqlState == "57014")
                            ExceptionDispatchInfo.Capture(ioError).Throw();
                        throw sqlError;
                    }
                    if (transfer.IoError is { } ioFailure)
                    {
                        if (control.CancellationError(ioFailure) is { } cancelled) throw cancelled;
                        ExceptionDispatchInfo.Capture(ioFailure).Throw();
                    }
                    return transfer.GetResult();
                }
                finally { NativeMethods.Free(output.Data); }
            }
        }
        finally { handle.Free(); }
    }
}

public sealed partial class PgTransaction
{
    public PgCopyResult CopyFrom(string sql, Stream source, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyFromAsync(sql, source, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyFromAsync(string sql, Stream source, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        _owner.SubmitCopyFrom(sql, source, options, progress, this);
    public PgCopyResult CopyTo(string sql, Stream destination, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyToAsync(sql, destination, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyToAsync(string sql, Stream destination, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        _owner.SubmitCopyTo(sql, destination, options, progress, this);
    public PgCopyResult CopyBinary(string sql, IReadOnlyList<uint> columnTypeOids, IEnumerable<PgParameter[]> rows,
        PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyBinaryAsync(sql, columnTypeOids, rows, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyBinaryAsync(string sql, IReadOnlyList<uint> columnTypeOids, IEnumerable<PgParameter[]> rows,
        PgCommandOptions options = default, IProgress<long>? progress = null) =>
        _owner.SubmitBinaryCopy(sql, columnTypeOids, rows, options, progress, this);
}
