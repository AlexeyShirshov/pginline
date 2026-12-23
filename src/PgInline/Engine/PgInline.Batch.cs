using PgInline.Interop;

namespace PgInline;

public sealed partial class PgInline
{
    public PgBatchResult ExecuteBatch(IEnumerable<PgBatchCommand> commands, PgBatchMode mode = PgBatchMode.Atomic,
        PgCommandOptions options = default) => ExecuteBatchAsync(commands, mode, options).GetAwaiter().GetResult();

    public Task<PgBatchResult> ExecuteBatchAsync(IEnumerable<PgBatchCommand> commands,
        PgBatchMode mode = PgBatchMode.Atomic, PgCommandOptions options = default) =>
        SubmitBatch(commands, mode, options, null);

    internal Task<PgBatchResult> SubmitBatch(IEnumerable<PgBatchCommand> commands, PgBatchMode mode,
        PgCommandOptions options, PgTransaction? transaction)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (mode is not (PgBatchMode.Atomic or PgBatchMode.Sequential))
            throw new ArgumentOutOfRangeException(nameof(mode));
        options.Validate();
        // Validate and snapshot all inputs before dispatch. No caller enumerator
        // or converter runs on the dispatcher or the native worker.
        var packets = new List<byte[]>();
        long total = 0;
        foreach (var command in commands)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(command);
            if (packets.Count == 1024) throw new ArgumentException("Batch exceeds 1024 commands.", nameof(commands));
            byte[] packet = command.Encode(options.ResultFormat);
            total += packet.Length;
            if (total > 64L * 1024 * 1024) throw new ArgumentException("Batch request exceeds 64 MiB.", nameof(commands));
            packets.Add(packet);
        }
        var enqueued = Enqueue(() =>
        {
            EnsureUsable();
            if (transaction is not null) EnsureTransaction(transaction);
            return RunBatch(packets, mode, options);
        }, options.CancellationToken);
        return AttachBinaryCatalogAfterBatchAsync(enqueued, options.CancellationToken);
    }

    private PgBatchResult RunBatch(List<byte[]> packets, PgBatchMode mode, PgCommandOptions options)
    {
        if (packets.Count == 0) return new PgBatchResult(Array.Empty<PgResult>());
        if (TransactionState == PgTransactionState.Failed)
            throw new InvalidOperationException("The shared transaction is aborted; roll back before batching.");
        bool atomic = mode == PgBatchMode.Atomic;
        bool nested = atomic && TransactionState == PgTransactionState.Active;
        string savepoint = nested ? "pginline_batch_" + Guid.NewGuid().ToString("N") : "";
        var completed = new List<PgResult>(packets.Count);
        bool boundaryStarted = false;
        int failedIndex = 0;
        try
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            if (atomic)
            {
                _ = Exchange(WireRequest.Simple(nested ? "SAVEPOINT " + savepoint : "BEGIN"), ReplyKind.Query);
                boundaryStarted = true;
            }
            // Timeout applies per member, matching the ordinary command API.
            foreach (var packet in packets)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                PgResult result = Exchange(packet, ReplyKind.Query, options, batchMember: true).Result;
                completed.Add(result);
                failedIndex++;
                if (atomic && TransactionState != PgTransactionState.Active)
                    throw new InvalidOperationException("Atomic batch lost its native transaction.");
            }
            if (atomic)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                var result = Exchange(WireRequest.Simple(nested ? "RELEASE SAVEPOINT " + savepoint : "COMMIT"), ReplyKind.Query).Result;
                if (nested ? TransactionState != PgTransactionState.Active :
                    TransactionState != PgTransactionState.Idle || result.CommandTag != "COMMIT")
                    throw new InvalidOperationException("Atomic batch did not complete its native transaction boundary.");
                boundaryStarted = false;
            }
            return new PgBatchResult(completed.AsReadOnly());
        }
        catch (Exception error)
        {
            PgBatchRollback rollback = atomic ? PgBatchRollback.Unknown : PgBatchRollback.NotRequested;
            Exception? cleanupError = null;
            if (boundaryStarted && !_failed && TransactionState is (PgTransactionState.Active or PgTransactionState.Failed))
            {
                try
                {
                    _ = Exchange(WireRequest.Simple(nested ? "ROLLBACK TO SAVEPOINT " + savepoint : "ROLLBACK"), ReplyKind.Query);
                    if (nested) _ = Exchange(WireRequest.Simple("RELEASE SAVEPOINT " + savepoint), ReplyKind.Query);
                    if (TransactionState != (nested ? PgTransactionState.Active : PgTransactionState.Idle))
                        throw new InvalidOperationException("Incorrect state after batch rollback.");
                    rollback = PgBatchRollback.RolledBack;
                }
                catch (Exception cleanup) { cleanupError = cleanup; }
            }
            if (atomic && !nested && boundaryStarted && !_failed &&
                failedIndex == packets.Count && TransactionState == PgTransactionState.Idle &&
                error is PgSqlException)
                rollback = PgBatchRollback.RolledBack;
            if (error is OperationCanceledException && cleanupError is null &&
                (!atomic || !boundaryStarted || rollback == PgBatchRollback.RolledBack))
                throw;
            throw new PgBatchException(failedIndex, completed.ToArray(), rollback, TransactionState, error, cleanupError);
        }
    }
}

public sealed partial class PgTransaction
{
    public PgBatchResult ExecuteBatch(IEnumerable<PgBatchCommand> commands, PgBatchMode mode = PgBatchMode.Atomic,
        PgCommandOptions options = default) => ExecuteBatchAsync(commands, mode, options).GetAwaiter().GetResult();
    public Task<PgBatchResult> ExecuteBatchAsync(IEnumerable<PgBatchCommand> commands,
        PgBatchMode mode = PgBatchMode.Atomic, PgCommandOptions options = default) =>
        _owner.SubmitBatch(commands, mode, options, this);
}
