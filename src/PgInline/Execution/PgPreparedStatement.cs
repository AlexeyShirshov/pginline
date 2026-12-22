namespace PgInline;

/// <summary>A named native PostgreSQL statement owned by the opening session.</summary>
public sealed class PgPreparedStatement : IDisposable, IAsyncDisposable
{
    private readonly PgInline _owner;
    private readonly string _name;
    private readonly uint[] _types;
    private readonly object _gate = new();
    private Task? _closeTask;

    internal PgPreparedStatement(PgInline owner, string name, uint[] types)
    {
        _owner = owner;
        _name = name;
        _types = types;
        ParameterTypeOids = Array.AsReadOnly(types);
    }

    public IReadOnlyList<uint> ParameterTypeOids { get; }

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
