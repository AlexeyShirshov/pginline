namespace PgInline;

/// <summary>A named native PostgreSQL statement owned by the opening session.</summary>
/// <remarks>The statement is bound to the session that prepared it
/// (the default engine session, or one <see cref="PgSession"/>).
/// Executing it through a different session object is an explicit
/// reject, never a silent execution on a foreign or default backend
/// (#88 S5-C4 affinity choice: reject, not execute-in-other).</remarks>
public sealed class PgPreparedStatement : IDisposable, IAsyncDisposable
{
    private readonly IPreparedStatementOwner _owner;
    private readonly string _name;
    private readonly uint[] _types;
    private readonly object _gate = new();
    private Task? _closeTask;

    internal PgPreparedStatement(IPreparedStatementOwner owner, string name, uint[] types)
    {
        _owner = owner;
        _name = name;
        _types = types;
        ParameterTypeOids = Array.AsReadOnly(types);
    }

    public IReadOnlyList<uint> ParameterTypeOids { get; }

    /// <summary>Creating owner object (engine or session) for affinity
    /// checks; internal identity, never a routing fallback.</summary>
    internal object OwnerObject => _owner;

    internal string StatementName => _name;

    internal uint[] StatementTypes => _types;

    public PgResult Query(params PgParameter[] parameters) => QueryAsync(default, parameters).GetAwaiter().GetResult();
    public Task<PgResult> QueryAsync(PgCommandOptions options = default, params PgParameter[] parameters)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closeTask is not null, this);
            return _owner.ExecutePreparedAsync(_name, _types, parameters, options);
        }
    }
    public long? Execute(params PgParameter[] parameters) => Query(parameters).AffectedRows;
    public T Scalar<T>(params PgParameter[] parameters) => Query(parameters).Get<T>(0, 0);
    public async Task<long?> ExecuteAsync(PgCommandOptions options = default, params PgParameter[] parameters) =>
        (await QueryAsync(options, parameters).ConfigureAwait(false)).AffectedRows;
    public async Task<T> ScalarAsync<T>(PgCommandOptions options = default, params PgParameter[] parameters) =>
        (await QueryAsync(options, parameters).ConfigureAwait(false)).Get<T>(0, 0);

    public PgRowReader OpenReader(params PgParameter[] parameters) => OpenReaderAsync(default, parameters).GetAwaiter().GetResult();
    public Task<PgRowReader> OpenReaderAsync(PgCommandOptions options = default, params PgParameter[] parameters)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closeTask is not null, this);
            return _owner.StartReaderAsync(PgInline.PreparedPacket(_name, _types, parameters, options.ResultFormat), options);
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _closeTask ??= _owner.ClosePreparedAsync(_name);
            return new ValueTask(_closeTask);
        }
    }
}
