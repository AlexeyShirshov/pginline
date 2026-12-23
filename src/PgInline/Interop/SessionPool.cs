namespace PgInline.Interop;

/// <summary>Internal allocation model for independent sessions (#88 S4).
/// Pure state-map, no socket and no engine call: the native bridge pool
/// map in postgres_bridge.c is the live registry for the gated
/// spawn-child prototype, and this model mirrors its allocation
/// semantics so S5 can wire construction to it unchanged. Handles are
/// monotonic and never reused, so a released handle can never become
/// valid again by accident. The default session is not allocated here:
/// it occupies one usable slot for the whole gated lifetime and is
/// released only by lifetime close.</summary>
internal sealed class SessionPool
{
    /// <summary>Child postmaster capacity (spawn argument in the bridge).</summary>
    internal const int MaxConnections = 8;

    /// <summary>PostgreSQL default superuser_reserved_connections: slots
    /// that stay reserved inside max_connections (pinned guc_tables.c).</summary>
    internal const int ReservedConnections = 3;

    /// <summary>Usable simultaneous session connections, default session
    /// included: 8 - 3 = 5. Exhaustion beyond this is an explicit reject,
    /// never growth and never reuse of another session's connection.</summary>
    internal const int UsableBound = MaxConnections - ReservedConnections;

    private readonly object _gate = new();
    private readonly HashSet<ulong> _allocated = [];
    private ulong _nextHandle = 1;

    internal int AllocatedCount
    {
        get
        {
            lock (_gate)
                return _allocated.Count;
        }
    }

    internal SessionHandle Allocate()
    {
        lock (_gate)
        {
            // The default session's slot is always taken, so this pool
            // may hand out at most UsableBound - 1 nonzero handles.
            if (_allocated.Count >= UsableBound - 1)
                throw new InvalidOperationException(
                    "Session pool exhausted: usable bound is 5 connections (max_connections=8 minus 3 reserved superuser connections), default session included.");
            if (_nextHandle == 0)
                throw new InvalidOperationException("Session handle space exhausted.");
            ulong value = _nextHandle;
            _nextHandle = value == ulong.MaxValue ? 0 : value + 1;
            _allocated.Add(value);
            return SessionHandle.FromRawValue(value);
        }
    }

    internal void Release(SessionHandle handle)
    {
        if (handle.IsDefault)
            throw new ArgumentException(
                "The default session is released by lifetime close, not by the pool.",
                nameof(handle));
        lock (_gate)
        {
            if (!_allocated.Remove(handle.Value))
                throw new InvalidOperationException(
                    "Unknown or already released session handle.");
        }
    }

    internal bool IsAllocated(SessionHandle handle)
    {
        if (handle.IsDefault)
            return false;
        lock (_gate)
            return _allocated.Contains(handle.Value);
    }

    internal void ValidateAllocated(SessionHandle handle)
    {
        if (handle.IsDefault)
            throw new ArgumentException(
                "The default session is not a pooled nonzero session.",
                nameof(handle));
        if (!IsAllocated(handle))
            throw new InvalidOperationException(
                "Unknown or released session handle.");
    }
}
