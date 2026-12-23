namespace PgInline;

/// <summary>One SQL statement and its positional bindings. Parameter values
/// are immutable and the supplied array is copied at construction.</summary>
public sealed class PgBatchCommand
{
    private readonly PgParameter[] _parameters;
    public string Sql { get; }
    public IReadOnlyList<PgParameter> Parameters { get; }

    public PgBatchCommand(string sql, params PgParameter[] parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentNullException.ThrowIfNull(parameters);
        _parameters = (PgParameter[])parameters.Clone();
        foreach (var parameter in _parameters) ArgumentNullException.ThrowIfNull(parameter);
        Sql = sql;
        Parameters = Array.AsReadOnly(_parameters);
    }

    internal byte[] Encode(PgFormat resultFormat) => Interop.WireRequest.Query(Sql, _parameters, resultFormat);
}

public enum PgBatchMode
{
    /// <summary>New transaction when idle, savepoint inside an existing transaction.</summary>
    Atomic,
    /// <summary>One native Sync per command, retaining PostgreSQL's current transaction behavior.</summary>
    Sequential
}

public enum PgBatchRollback
{
    NotRequested,
    RolledBack,
    Unknown
}

/// <summary>One result per input statement, in input order.</summary>
public sealed record PgBatchResult(IReadOnlyList<PgResult> Results);

/// <summary>Failure of a batch member or its enclosing transaction boundary.
/// Completed results describe executed commands, not necessarily committed effects.</summary>
public sealed class PgBatchException : Exception
{
    internal PgBatchException(int failedIndex, PgResult[] completed, PgBatchRollback rollback,
        PgTransactionState state, Exception error, Exception? cleanupError)
        : base($"Batch failed at command index {failedIndex} or its transaction boundary.", error)
    {
        FailedIndex = failedIndex;
        CompletedResults = Array.AsReadOnly(completed);
        Rollback = rollback;
        TransactionState = state;
        CleanupError = cleanupError;
    }

    /// <summary>Zero-based failing command; equal to batch count on final commit/release failure.</summary>
    public int FailedIndex { get; }
    public IReadOnlyList<PgResult> CompletedResults { get; }
    public PgBatchRollback Rollback { get; }
    public PgTransactionState TransactionState { get; }
    public Exception? CleanupError { get; }
}
