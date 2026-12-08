namespace PgInline;

/// <summary>A named native PostgreSQL statement owned by the opening session.
/// PostgreSQL owns parsing, planning and dependency invalidation. Rebind values
/// without reparsing; dispose to release the server-side statement.</summary>
public sealed class PgPreparedStatement : IDisposable
{
    private readonly PgInline _owner;
    private readonly string _name;
    private readonly uint[] _types;
    private readonly object _gate = new();
    private bool _disposed;

    internal PgPreparedStatement(PgInline owner, string name, uint[] types)
    {
        _owner = owner;
        _name = name;
        _types = types;
        ParameterTypeOids = Array.AsReadOnly(types);
    }

    public IReadOnlyList<uint> ParameterTypeOids { get; }

    public PgResult Query(params PgParameter[] parameters)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _owner.ExecutePrepared(_name, _types, parameters);
        }
    }

    public long? Execute(params PgParameter[] parameters) => Query(parameters).AffectedRows;
    public T Scalar<T>(params PgParameter[] parameters) => Query(parameters).Get<T>(0, 0);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _owner.ClosePrepared(_name);
        }
    }
}
