namespace PgInline;

/// <summary>Handle for a transaction on the default shared session. All
/// commands on that session participate. For an independent transaction
/// use <see cref="PgSessionTransaction"/>. Do not mix raw
/// BEGIN/COMMIT/ROLLBACK with a managed transaction handle.</summary>
public sealed partial class PgTransaction : IDisposable, IAsyncDisposable
{
    private readonly PgInline _owner;

    internal PgTransaction(PgInline owner, PgIsolationLevel isolation, bool readOnly)
    {
        _owner = owner;
        IsolationLevel = isolation;
        ReadOnly = readOnly;
    }

    public PgIsolationLevel IsolationLevel { get; }
    public bool ReadOnly { get; }
    public bool IsCompleted => !_owner.OwnsTransaction(this);
    public PgTransactionState State => IsCompleted && _owner.TransactionState != PgTransactionState.Unavailable
        ? PgTransactionState.Idle : _owner.TransactionState;

    public PgResult Query(string sql, params PgParameter[] parameters) =>
        QueryAsync(sql, default, parameters).GetAwaiter().GetResult();
    public Task<PgResult> QueryAsync(string sql, PgCommandOptions options = default, params PgParameter[] parameters) =>
        _owner.TransactionQueryAsync(this, sql, options, parameters ?? throw new ArgumentNullException(nameof(parameters)));
    public long? Execute(string sql, params PgParameter[] parameters) => Query(sql, parameters).AffectedRows;
    public async Task<long?> ExecuteAsync(string sql, PgCommandOptions options = default, params PgParameter[] parameters) =>
        (await QueryAsync(sql, options, parameters).ConfigureAwait(false)).AffectedRows;

    public PgRowReader OpenReader(string sql, PgCommandOptions options = default, params PgParameter[] parameters) =>
        OpenReaderAsync(sql, options, parameters).GetAwaiter().GetResult();
    public Task<PgRowReader> OpenReaderAsync(string sql, PgCommandOptions options = default, params PgParameter[] parameters) =>
        // Binary result requests cannot use the simple-query protocol.
        _owner.StartReaderAsync(parameters.Length == 0 && options.ResultFormat == PgFormat.Text
            ? Interop.WireRequest.Simple(sql)
            : Interop.WireRequest.Query(sql, parameters, options.ResultFormat), options, this);

    public void Commit() => CommitAsync().GetAwaiter().GetResult();
    public Task CommitAsync(CancellationToken cancellationToken = default) =>
        _owner.TransactionCommandAsync(this, "COMMIT", commit: true, cleanup: false, cancellationToken);
    public void Rollback() => RollbackAsync().GetAwaiter().GetResult();
    public Task RollbackAsync(CancellationToken cancellationToken = default) =>
        _owner.TransactionCommandAsync(this, "ROLLBACK", commit: false, cleanup: false, cancellationToken);
    public void Savepoint(string name) => SavepointAsync(name).GetAwaiter().GetResult();
    public Task SavepointAsync(string name, CancellationToken cancellationToken = default) =>
        _owner.TransactionCommandAsync(this, "SAVEPOINT " + Identifier(name), false, false, cancellationToken);
    public void RollbackTo(string name) => RollbackToAsync(name).GetAwaiter().GetResult();
    public Task RollbackToAsync(string name, CancellationToken cancellationToken = default) =>
        _owner.TransactionCommandAsync(this, "ROLLBACK TO SAVEPOINT " + Identifier(name), false, false, cancellationToken);
    public void Release(string name) => ReleaseAsync(name).GetAwaiter().GetResult();
    public Task ReleaseAsync(string name, CancellationToken cancellationToken = default) =>
        _owner.TransactionCommandAsync(this, "RELEASE SAVEPOINT " + Identifier(name), false, false, cancellationToken);

    private static string Identifier(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains('\0') || new System.Text.UTF8Encoding(false, true).GetByteCount(name) > 63)
            throw new ArgumentException("Savepoint name must be a PostgreSQL identifier of at most 63 UTF-8 bytes.", nameof(name));
        return "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    public ValueTask DisposeAsync() =>
        new(_owner.TransactionCommandAsync(this, "ROLLBACK", commit: false, cleanup: true));
}
