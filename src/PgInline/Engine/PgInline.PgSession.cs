using PgInline.Interop;

namespace PgInline;

/// <summary>Release target for a streaming reader: the engine (default
/// session) or one independent session. Releasing a reader frees only
/// its owner's reservation.</summary>
internal interface IReaderOwner
{
    void ReleaseReader(PgRowReader reader);
}

/// <summary>Prepared-statement execution target: the engine (default
/// session) or one independent session. A statement executes only on
/// the owner that prepared it.</summary>
internal interface IPreparedStatementOwner
{
    Task<PgResult> ExecutePreparedAsync(string name, uint[] types, PgParameter[] parameters, PgCommandOptions options);
    Task<PgRowReader> StartReaderAsync(byte[] packet, PgCommandOptions options);
    Task ClosePreparedAsync(string name);
}

/// <summary>Transport seam under <see cref="PgSession"/> (#88 S5).
/// Production buffered traffic runs per-session (see
/// <see cref="PgInline.SessionTransport"/>, #98 S2) against the gated
/// native child-transport pool (S4) while streaming/COPY producer
/// jobs keep the engine's FIFO dispatcher; unit tests substitute a
/// fake (internal only, never public surface) so session admission,
/// transaction-state attribution and reservations are proved at the
/// managed level without a live socket or engine.</summary>
internal interface ISessionTransport
{
    bool GateEnabled { get; }
    void AllocateNative(SessionHandle handle);
    void ReleaseNative(SessionHandle handle);
    /// <summary>Exchange one packet on <paramref name="handle"/>. The
    /// production implementation reports ReadyForQuery state through
    /// <paramref name="stateSink"/> and throws translated SQL errors;
    /// a seam implementation may instead return a reply whose
    /// <see cref="WireReply.Error"/> the session surfaces as-is.</summary>
    Task<WireReply> ExchangeAsync(SessionHandle handle, byte[] packet, ReplyKind kind, PgCommandOptions options, Action<PgTransactionState> stateSink);
    Task<PgRowReader> OpenReaderAsync(SessionHandle handle, byte[] packet, PgCommandOptions options, IReaderOwner owner, Action<PgTransactionState> stateSink);
    Task<PgCopyResult> CopyAsync(SessionHandle handle, bool import, string sql, Stream stream, PgCommandOptions options, IProgress<long>? progress, Action<PgTransactionState> stateSink);
    void Cancel(SessionHandle handle, ulong requestId);
}

public sealed partial class PgInline
{
    /// <summary>Obtain an independent session on this active engine
    /// (#88 S5, additive). The session gets its own pooled handle
    /// (usable bound 5 connections including the default session) and
    /// its own managed transaction state; disposing it never closes
    /// the engine or another session.</summary>
    /// <remarks>Native allocation happens lazily on the first gated
    /// operation. Without the child transport gate
    /// (`PGINLINE_SPAWN_CHILD_PROTOTYPE=1`) every native-bound session
    /// operation is rejected before any native call; nothing silently
    /// falls back to the default session.</remarks>
    /// <exception cref="InvalidOperationException">The engine is poisoned, or the session pool is exhausted.</exception>
    /// <exception cref="ObjectDisposedException">This engine is closed.</exception>
    public PgSession OpenSession()
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_closeTask is not null, this);
        if (_failed)
            throw new InvalidOperationException("PostgreSQL engine is poisoned. Restart the host process.");
        return PgSession.Create(_sessionPool, new SessionTransport(this),
            () => _failed);
    }

    void IReaderOwner.ReleaseReader(PgRowReader reader) => ReleaseReader(reader);

    Task<PgResult> IPreparedStatementOwner.ExecutePreparedAsync(string name, uint[] types, PgParameter[] parameters, PgCommandOptions options)
        => ExecutePreparedAsync(name, types, parameters, options);

    Task<PgRowReader> IPreparedStatementOwner.StartReaderAsync(byte[] packet, PgCommandOptions options)
        => StartReaderAsync(packet, options);

    Task IPreparedStatementOwner.ClosePreparedAsync(string name) => ClosePreparedAsync(name);

    /// <summary>Production session transport (#98 S2): buffered
    /// exchanges are serialized per session by this transport's own
    /// gate (one transport instance per <see cref="PgSession"/>), so
    /// commands on one session keep submission order while different
    /// gated sessions execute concurrently against their own native
    /// connections. The default session is untouched and keeps the
    /// engine FIFO dispatcher. Streaming/COPY producer jobs still run
    /// on that dispatcher, as before.</summary>
    private sealed class SessionTransport : ISessionTransport
    {
        private readonly PgInline _owner;
        private readonly SemaphoreSlim _exchangeGate = new(1, 1);

        internal SessionTransport(PgInline owner) => _owner = owner;

        public bool GateEnabled => SessionHandle.SpawnChildPrototypeEnabled;

        public unsafe void AllocateNative(SessionHandle handle)
        {
            int rc = NativeMethods.Open(handle.Value,
                OperatingSystem.IsWindows() ? _owner._dataDirectory.Replace('\\', '/') : _owner._dataDirectory,
                OperatingSystem.IsWindows() ? _owner._runtimeDirectory.Replace('\\', '/') : _owner._runtimeDirectory,
                out var output);
            try { CheckStatus(rc, output, "Native session allocation failed"); }
            finally { NativeMethods.Free(output.Data); }
        }

        public unsafe void ReleaseNative(SessionHandle handle)
        {
            int rc = NativeMethods.Close(handle.Value, out var output);
            try { CheckStatus(rc, output, "Native session release failed"); }
            finally { NativeMethods.Free(output.Data); }
        }

        public async Task<WireReply> ExchangeAsync(SessionHandle handle, byte[] packet, ReplyKind kind,
            PgCommandOptions options, Action<PgTransactionState> stateSink)
        {
            // Per-session FIFO (#98 S2): waiters queue here in
            // submission order; cancellation while queued completes
            // without executing (the old dispatcher semantics), and
            // cancellation while running goes through Exchange's
            // CommandControl to this session's own native cancel.
            // The blocking native call itself runs on a threadpool
            // thread, never on the async caller's thread.
            _owner.EnterGatedExchange();
            try
            {
                await _exchangeGate.WaitAsync(options.CancellationToken).ConfigureAwait(false);
                try
                {
                    return await Task.Run(() =>
                    {
                        _owner.EnsureUsable();
                        return _owner.Exchange(packet, kind, options, batchMember: false, handle, stateSink);
                    }, options.CancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _exchangeGate.Release();
                }
            }
            finally
            {
                _owner.ExitGatedExchange();
            }
        }

        public Task<PgRowReader> OpenReaderAsync(SessionHandle handle, byte[] packet, PgCommandOptions options,
            IReaderOwner owner, Action<PgTransactionState> stateSink)
        {
            options.Validate();
            options.CancellationToken.ThrowIfCancellationRequested();
            var reader = new PgRowReader(owner, options.CancellationToken, options.ResultFormat, _owner.BinaryCatalog);
            _ = _owner._dispatch.Enqueue(() =>
            {
                _owner.RunStream(reader, packet, options, transaction: null, handle, stateSink);
                return true;
            });
            return reader.InitializeAsync();
        }

        public Task<PgCopyResult> CopyAsync(SessionHandle handle, bool import, string sql, Stream stream,
            PgCommandOptions options, IProgress<long>? progress, Action<PgTransactionState> stateSink)
        {
            byte[] packet = WireRequest.Simple(sql);
            return _owner._dispatch.Enqueue(() =>
            {
                using var transfer = new CopyTransfer(import,
                    import ? (memory, token) => stream.ReadAsync(memory, token).AsTask().GetAwaiter().GetResult() : null,
                    import ? null : stream, progress);
                return _owner.RunCopy(packet, transfer, import, types: null, options, transaction: null, handle, stateSink);
            }, options.CancellationToken);
        }

        public void Cancel(SessionHandle handle, ulong requestId) => NativeMethods.Cancel(handle.Value, requestId);
    }
}

/// <summary>An independent session on an active <see cref="PgInline"/>
/// engine (#88 S5). Each session carries its own pooled handle and its
/// own managed transaction state on top of the gated child transport:
/// beginning/committing/rolling back here never changes another
/// session's managed state, and a streaming reader or COPY reserves
/// only this session. Buffered execution is serialized per session
/// (submission order on this session's own connection) and runs
/// concurrently across sessions (#98 S2); streaming/COPY producer
/// jobs still run on the engine's FIFO dispatcher.</summary>
/// <remarks>Without the child transport gate
/// (`PGINLINE_SPAWN_CHILD_PROTOTYPE=1`) every native-bound operation
/// is rejected explicitly before any native call; there is no silent
/// fallback to the default session, and a transport error is an error,
/// never a default-session transaction. Disposing this session frees
/// only its own pooled connection.</remarks>
public sealed class PgSession : IDisposable, IAsyncDisposable, IReaderOwner, IPreparedStatementOwner
{
    private readonly SessionHandle _handle;
    private readonly SessionPool _pool;
    private readonly ISessionTransport _transport;
    private readonly Func<bool>? _ownerUnavailable;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _gate = new();
    private int _transactionState = (int)PgTransactionState.Idle;
    private PgSessionTransaction? _transaction;
    private PgRowReader? _readerReserved;
    private bool _streamReserved;
    private bool _disposed;
    private bool _nativeAllocated;
    private int _faulted; // #88 S6-C1: this session's connection faulted
    private long _nextStatement;

    internal PgSession(SessionHandle handle, SessionPool pool, ISessionTransport transport,
        Func<bool>? ownerUnavailable = null)
    {
        _handle = handle;
        _pool = pool;
        _transport = transport;
        _ownerUnavailable = ownerUnavailable;
    }

    /// <summary>Shared obtain path for the production
    /// <see cref="PgInline.OpenSession"/> and the internal managed
    /// seam: reject when the owner reports closed/poisoned, then take
    /// one pooled handle (exhaustion is an explicit reject).</summary>
    internal static PgSession Create(SessionPool pool, ISessionTransport transport,
        Func<bool>? ownerUnavailable = null)
    {
        if (ownerUnavailable?.Invoke() == true)
            throw new InvalidOperationException(
                "The PgInline engine is closed or poisoned; a new session cannot be created.");
        return new PgSession(pool.Allocate(), pool, transport, ownerUnavailable);
    }

    internal SessionHandle Handle => _handle;

    /// <summary>This session's own transaction state, attributed only
    /// from this session's ReadyForQuery replies.</summary>
    public PgTransactionState TransactionState => (PgTransactionState)Volatile.Read(ref _transactionState);

    /// <summary>True when this session can no longer be used because its
    /// connection faulted (transport/child connection lost; only this
    /// session is marked) or because the owning engine is poisoned or
    /// closed (every session fail-closes together). Further operations
    /// on a faulted session are rejected before any transport call and
    /// never fall back to the default session; disposing it still
    /// releases its pooled slot.</summary>
    public bool IsFaulted => Volatile.Read(ref _faulted) != 0 || _ownerUnavailable?.Invoke() == true;

    /// <summary>Connection-fault classification (#88 S6-C1): slot-scoped
    /// native statuses (3 OOM, 5 connection/engine failed on this slot,
    /// 7 response limit) and malformed wire bytes fault only this
    /// session's connection. Engine-scoped statuses (1/2/4), SQL errors
    /// (PgSqlException, which arrive with a ReadyForQuery) and caller
    /// cancellation do not fault the session.</summary>
    internal static bool IsConnectionFault(Exception ex) =>
        ex is PgNativeException { Status: 3 or 5 or 7 } || ex is InvalidDataException;

    private void MarkFaulted()
    {
        Volatile.Write(ref _faulted, 1);
        SetState(PgTransactionState.Unavailable);
    }

    internal bool OwnsTransaction(PgSessionTransaction transaction)
        => ReferenceEquals(Volatile.Read(ref _transaction), transaction);

    private void SetState(PgTransactionState state)
    {
        Volatile.Write(ref _transactionState, (int)state);
        if (state is PgTransactionState.Idle or PgTransactionState.Unavailable)
            Volatile.Write(ref _transaction, null);
    }

    private void EnsureUsable()
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, this);
        if (Volatile.Read(ref _faulted) != 0)
            throw new InvalidOperationException(
                "This session's connection is faulted; further operations on this session are rejected and never fall back to the default session. Other sessions are unaffected.");
        if (_ownerUnavailable?.Invoke() == true)
            throw new InvalidOperationException(
                "The PgInline engine is closed or poisoned; this session can no longer be used.");
    }

    private void EnsureGateAndAllocated()
    {
        EnsureUsable();
        _pool.ValidateAllocated(_handle);
        if (!_transport.GateEnabled)
            SessionHandle.ValidateChildTransportGate();
    }

    private void EnsureNativeAllocated()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(PgSession));
            if (_nativeAllocated)
                return;
            try { _transport.AllocateNative(_handle); }
            catch (Exception ex) when (IsConnectionFault(ex)) { MarkFaulted(); throw; }
            _nativeAllocated = true;
        }
    }

    private void EnsureNoStreamReserved()
    {
        lock (_gate)
        {
            if (_streamReserved)
                throw new InvalidOperationException(
                    "Consume or dispose the active streaming reader/COPY on this session before issuing another command. Other sessions are unaffected.");
        }
    }

    private async Task<WireReply> ExchangeTrackedAsync(byte[] packet, ReplyKind kind, PgCommandOptions options)
    {
        EnsureGateAndAllocated();
        EnsureNoStreamReserved();
        EnsureNativeAllocated();
        WireReply reply;
        try
        {
            reply = await _transport.ExchangeAsync(_handle, packet, kind, options, SetState)
                .ConfigureAwait(false);
        }
        // #88 S6-C1: a connection fault faults only this session. The
        // original exception propagates unchanged; other sessions'
        // managed state is untouched and no default fallback occurs.
        catch (Exception ex) when (IsConnectionFault(ex)) { MarkFaulted(); throw; }
        SetState(reply.State);
        if (reply.Error is { } error)
            throw error;
        return reply;
    }

    private async Task<PgResult> QueryTrackedAsync(byte[] packet, PgCommandOptions options)
        => (await ExchangeTrackedAsync(packet, ReplyKind.Query, options).ConfigureAwait(false)).Result;

    public PgResult Query(string sql) => QueryAsync(sql).GetAwaiter().GetResult();
    public PgResult Query(string sql, params PgParameter[] parameters) => QueryAsync(sql, default(PgCommandOptions), parameters).GetAwaiter().GetResult();
    public PgResult Query(string sql, PgCommandOptions options, params PgParameter[] parameters) =>
        QueryAsync(sql, options, parameters).GetAwaiter().GetResult();

    public Task<PgResult> QueryAsync(string sql, CancellationToken cancellationToken = default) =>
        QueryTrackedAsync(WireRequest.Simple(sql), new PgCommandOptions(cancellationToken));

    public Task<PgResult> QueryAsync(string sql, PgCommandOptions options, params PgParameter[] parameters) =>
        QueryTrackedAsync(WireRequest.Query(sql, parameters ?? throw new ArgumentNullException(nameof(parameters))), options);

    public void Execute(string sql) => _ = Query(sql);
    public void Execute(string sql, params PgParameter[] parameters) => _ = Query(sql, parameters);
    public async Task ExecuteAsync(string sql, CancellationToken cancellationToken = default) =>
        _ = await QueryAsync(sql, cancellationToken).ConfigureAwait(false);
    public async Task ExecuteAsync(string sql, PgCommandOptions options, params PgParameter[] parameters) =>
        _ = await QueryAsync(sql, options, parameters).ConfigureAwait(false);

    /// <summary>Execute a statement prepared by <b>this</b> session.
    /// Cross-session affinity choice (#88 S5-C4): <b>explicit reject</b>
    /// — a statement owned by another session (or by the default
    /// engine session) is never silently executed here or on the
    /// default backend.</summary>
    /// <exception cref="InvalidOperationException">The statement belongs to a different session.</exception>
    public PgResult Query(PgPreparedStatement statement, params PgParameter[] parameters) =>
        QueryAsync(statement, default, parameters).GetAwaiter().GetResult();

    /// <inheritdoc cref="Query(PgPreparedStatement, PgParameter[])"/>
    public Task<PgResult> QueryAsync(PgPreparedStatement statement, PgCommandOptions options = default, params PgParameter[] parameters)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(parameters);
        if (!ReferenceEquals(statement.OwnerObject, this))
            throw new InvalidOperationException(
                "The prepared statement belongs to a different session; executing it on this session is rejected instead of silently running on a foreign or default backend.");
        return QueryTrackedAsync(PgInline.PreparedPacket(statement.StatementName, statement.StatementTypes, parameters), options);
    }

    /// <summary>Execute a statement prepared by <b>this</b> session;
    /// foreign statements are rejected (see <see cref="Query(PgPreparedStatement, PgParameter[])"/>).</summary>
    public long? Execute(PgPreparedStatement statement, params PgParameter[] parameters) =>
        Query(statement, parameters).AffectedRows;

    /// <inheritdoc cref="Execute(PgPreparedStatement, PgParameter[])"/>
    public async Task<long?> ExecuteAsync(PgPreparedStatement statement, PgCommandOptions options = default, params PgParameter[] parameters) =>
        (await QueryAsync(statement, options, parameters).ConfigureAwait(false)).AffectedRows;

    /// <summary>Prepare a named statement on this session's backend.
    /// The returned statement is bound to this session: executing it
    /// through another session object is rejected (see
    /// <see cref="Query(PgPreparedStatement, PgParameter[])"/>).</summary>
    public PgPreparedStatement Prepare(string sql, params PgType[] parameterTypes) =>
        PrepareAsync(sql, default, parameterTypes).GetAwaiter().GetResult();

    /// <inheritdoc cref="Prepare(string, PgType[])"/>
    public Task<PgPreparedStatement> PrepareAsync(string sql, CancellationToken cancellationToken = default, params PgType[] parameterTypes)
    {
        ArgumentNullException.ThrowIfNull(parameterTypes);
        return PrepareCoreAsync(sql, cancellationToken, Array.ConvertAll(parameterTypes, static t => (uint)t));
    }

    private async Task<PgPreparedStatement> PrepareCoreAsync(string sql, CancellationToken cancellationToken, uint[] types)
    {
        EnsureGateAndAllocated();
        string name;
        lock (_gate)
            name = "pginline_session_" + _handle.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "_" + checked(++_nextStatement).ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            var reply = await ExchangeTrackedAsync(WireRequest.Prepare(name, sql, types),
                ReplyKind.Prepare, new PgCommandOptions(cancellationToken)).ConfigureAwait(false);
            return new PgPreparedStatement(this, name, reply.ParameterOids!);
        }
        catch (Exception ex) when (ex is PgSqlException or OperationCanceledException or TimeoutException)
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    try { _ = ExchangeTrackedAsync(WireRequest.Close(name), ReplyKind.Close, default).GetAwaiter().GetResult(); }
                    catch (Exception) { /* preserve the actual prepare error */ }
                }
            }
            throw;
        }
    }

    public PgRowReader OpenReader(string sql) => OpenReaderAsync(sql).GetAwaiter().GetResult();
    public PgRowReader OpenReader(string sql, PgCommandOptions options, params PgParameter[] parameters) =>
        OpenReaderAsync(sql, options, parameters).GetAwaiter().GetResult();

    /// <summary>Open a streaming reader on this session. The reader
    /// reserves only this session until consumed or disposed; a
    /// second reservation on the same session is rejected, other
    /// sessions stay usable and their buffered commands run
    /// concurrently (#98 S2); the streaming producer itself still
    /// runs on the FIFO dispatcher.</summary>
    public Task<PgRowReader> OpenReaderAsync(string sql, CancellationToken cancellationToken = default) =>
        OpenReaderPacketAsync(WireRequest.Simple(sql), new PgCommandOptions(cancellationToken));

    /// <inheritdoc cref="OpenReaderAsync(string, CancellationToken)"/>
    public Task<PgRowReader> OpenReaderAsync(string sql, PgCommandOptions options, params PgParameter[] parameters) =>
        OpenReaderPacketAsync(WireRequest.Query(sql, parameters ?? throw new ArgumentNullException(nameof(parameters))), options);

    internal async Task<PgRowReader> OpenReaderPacketAsync(byte[] packet, PgCommandOptions options)
    {
        options.Validate();
        EnsureGateAndAllocated();
        lock (_gate)
        {
            if (_streamReserved)
                throw new InvalidOperationException(
                    "This session already has an active streaming reader/COPY reservation; consume or dispose it first. Other sessions are unaffected.");
            _streamReserved = true;
        }
        try
        {
            EnsureNativeAllocated();
            var reader = await _transport.OpenReaderAsync(_handle, packet, options, this, SetState)
                .ConfigureAwait(false);
            lock (_gate)
                _readerReserved = reader;
            return reader;
        }
        catch (Exception ex)
        {
            lock (_gate)
                _streamReserved = false;
            if (IsConnectionFault(ex))
                MarkFaulted();
            throw;
        }
    }

    /// <summary>COPY FROM on this session. Reserves only this session
    /// for the transfer (conflicts inside this session are rejected;
    /// other sessions are not blocked at the managed level). Binary
    /// COPY remains a default-session operation in S5.</summary>
    public PgCopyResult CopyFrom(string sql, Stream source, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyFromAsync(sql, source, options, progress).GetAwaiter().GetResult();

    /// <inheritdoc cref="CopyFrom(string, Stream, PgCommandOptions, IProgress{long})"/>
    public Task<PgCopyResult> CopyFromAsync(string sql, Stream source, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyCoreAsync(import: true, sql, source, options, progress);

    /// <summary>COPY TO on this session; see <see cref="CopyFrom(string, Stream, PgCommandOptions, IProgress{long})"/>
    /// for reservation semantics.</summary>
    public PgCopyResult CopyTo(string sql, Stream destination, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyToAsync(sql, destination, options, progress).GetAwaiter().GetResult();

    /// <inheritdoc cref="CopyTo(string, Stream, PgCommandOptions, IProgress{long})"/>
    public Task<PgCopyResult> CopyToAsync(string sql, Stream destination, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyCoreAsync(import: false, sql, destination, options, progress);

    private async Task<PgCopyResult> CopyCoreAsync(bool import, string sql, Stream stream,
        PgCommandOptions options, IProgress<long>? progress)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (import && !stream.CanRead)
            throw new ArgumentException("COPY source must be readable.", nameof(stream));
        if (!import && !stream.CanWrite)
            throw new ArgumentException("COPY destination must be writable.", nameof(stream));
        options.Validate();
        EnsureGateAndAllocated();
        lock (_gate)
        {
            if (_streamReserved)
                throw new InvalidOperationException(
                    "This session already has an active streaming reader/COPY reservation; consume or dispose it first. Other sessions are unaffected.");
            _streamReserved = true;
        }
        try
        {
            EnsureNativeAllocated();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken, _lifetimeCts.Token);
            return await _transport.CopyAsync(_handle, import, sql, stream,
                options with { CancellationToken = linked.Token }, progress, SetState).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionFault(ex)) { MarkFaulted(); throw; }
        finally
        {
            lock (_gate)
                _streamReserved = false;
        }
    }

    public PgSessionTransaction BeginTransaction(PgIsolationLevel isolation = PgIsolationLevel.ReadCommitted, bool readOnly = false) =>
        BeginTransactionAsync(isolation, readOnly).GetAwaiter().GetResult();

    /// <summary>Begin a transaction on this session only. A second
    /// Begin on the same session is rejected; other sessions' managed
    /// state is untouched. Without the child transport gate this is
    /// rejected before any native call (never on the default session).</summary>
    public async Task<PgSessionTransaction> BeginTransactionAsync(
        PgIsolationLevel isolation = PgIsolationLevel.ReadCommitted,
        bool readOnly = false, CancellationToken cancellationToken = default)
    {
        string level = isolation switch
        {
            PgIsolationLevel.ReadUncommitted => "READ UNCOMMITTED",
            PgIsolationLevel.ReadCommitted => "READ COMMITTED",
            PgIsolationLevel.RepeatableRead => "REPEATABLE READ",
            PgIsolationLevel.Serializable => "SERIALIZABLE",
            _ => throw new ArgumentOutOfRangeException(nameof(isolation))
        };
        EnsureGateAndAllocated();
        EnsureNoStreamReserved();
        var transaction = new PgSessionTransaction(this, isolation, readOnly);
        lock (_gate)
        {
            if (_transaction is not null || TransactionState != PgTransactionState.Idle)
                throw new InvalidOperationException("This session already has a transaction.");
            _transaction = transaction;
        }
        try
        {
            _ = await ExchangeTrackedAsync(
                WireRequest.Simple("BEGIN ISOLATION LEVEL " + level + (readOnly ? " READ ONLY" : " READ WRITE")),
                ReplyKind.Query, new PgCommandOptions(cancellationToken)).ConfigureAwait(false);
            if (TransactionState != PgTransactionState.Active)
                throw new InvalidOperationException("PostgreSQL did not begin a transaction on this session.");
            return transaction;
        }
        catch
        {
            lock (_gate)
            {
                if (ReferenceEquals(_transaction, transaction))
                    _transaction = null;
            }
            throw;
        }
    }

    internal Task<PgResult> TransactionQueryAsync(PgSessionTransaction transaction, byte[] packet, PgCommandOptions options)
    {
        if (!OwnsTransaction(transaction))
            throw new InvalidOperationException("This session transaction is no longer active.");
        return QueryTrackedAsync(packet, options);
    }

    internal async Task TransactionCommandAsync(PgSessionTransaction transaction, string sql, bool commit,
        bool cleanup, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (cleanup && (_disposed || Volatile.Read(ref _faulted) != 0 || !OwnsTransaction(transaction)))
                return;
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_streamReserved)
            {
                // Cleanup (transaction dispose) must not fail the caller
                // over a reservation it does not own; the session
                // dispose path still frees the connection, which rolls
                // the backend transaction back. Explicit commands
                // reject, mirroring the engine's EnsureNoReader.
                if (cleanup)
                    return;
                throw new InvalidOperationException(
                    "Consume or dispose the active streaming reader/COPY on this session before issuing another command.");
            }
        }
        if (!OwnsTransaction(transaction))
        {
            if (cleanup)
                return;
            throw new InvalidOperationException("This session transaction is no longer active.");
        }
        WireReply reply;
        try
        {
            reply = await ExchangeTrackedAsync(WireRequest.Simple(sql), ReplyKind.Query,
                new PgCommandOptions(cancellationToken)).ConfigureAwait(false);
        }
        // Cleanup rollback over a just-faulted connection is a no-op:
        // the backend transaction died with the connection (#88 S6-C1).
        catch (Exception ex) when (cleanup && IsConnectionFault(ex)) { return; }
        if (commit && (reply.Result.CommandTag != "COMMIT" || TransactionState != PgTransactionState.Idle))
            throw new InvalidOperationException("PostgreSQL did not commit the transaction on this session.");
    }

    void IReaderOwner.ReleaseReader(PgRowReader reader)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_readerReserved, reader))
            {
                _readerReserved = null;
                _streamReserved = false;
            }
        }
    }

    Task<PgResult> IPreparedStatementOwner.ExecutePreparedAsync(string name, uint[] types, PgParameter[] parameters, PgCommandOptions options)
        => QueryTrackedAsync(PgInline.PreparedPacket(name, types, parameters), options);

    Task<PgRowReader> IPreparedStatementOwner.StartReaderAsync(byte[] packet, PgCommandOptions options)
        => OpenReaderPacketAsync(packet, options);

    async Task IPreparedStatementOwner.ClosePreparedAsync(string name)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            // A faulted connection took its prepared statements with
            // it; closing one is a no-op, never a transport call (#88 S6-C1).
            if (Volatile.Read(ref _faulted) != 0)
                return;
            if (_streamReserved)
                throw new InvalidOperationException(
                    "Consume or dispose the active streaming reader/COPY on this session before closing a prepared statement.");
        }
        _ = await ExchangeTrackedAsync(WireRequest.Close(name), ReplyKind.Close, default).ConfigureAwait(false);
    }

    /// <summary>Dispose this session only: abort its reader, cancel
    /// its COPY I/O, free its pooled connection and release its pool
    /// slot. The engine and every other session stay active.
    /// Idempotent; further use fails closed.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <inheritdoc cref="Dispose"/>
    public ValueTask DisposeAsync()
    {
        PgRowReader? reader;
        lock (_gate)
        {
            if (_disposed)
                return default;
            _disposed = true;
            reader = _readerReserved;
        }
        reader?.Abort();
        _lifetimeCts.Cancel();
        try
        {
            if (_nativeAllocated)
                _transport.ReleaseNative(_handle);
        }
        finally
        {
            // The lifetime CTS is intentionally not disposed here: a
            // COPY linked to its token may still be in flight on the
            // dispatcher, and disposing the source under it would turn
            // token checks into ObjectDisposedException. It holds no
            // timer; the GC reclaims it with the session.
            _pool.Release(_handle);
        }
        return default;
    }
}

/// <summary>Handle for a transaction on one <see cref="PgSession"/>
/// (#88 S5). Commit/rollback affect only the owning session's managed
/// state and backend connection; disposing rolls back on a cleanup
/// basis. Do not mix raw BEGIN/COMMIT/ROLLBACK with this handle.</summary>
public sealed class PgSessionTransaction : IDisposable, IAsyncDisposable
{
    private readonly PgSession _session;

    internal PgSessionTransaction(PgSession session, PgIsolationLevel isolation, bool readOnly)
    {
        _session = session;
        IsolationLevel = isolation;
        ReadOnly = readOnly;
    }

    public PgIsolationLevel IsolationLevel { get; }
    public bool ReadOnly { get; }
    public bool IsCompleted => !_session.OwnsTransaction(this);
    public PgTransactionState State => IsCompleted && _session.TransactionState != PgTransactionState.Unavailable
        ? PgTransactionState.Idle : _session.TransactionState;

    public PgResult Query(string sql, params PgParameter[] parameters) =>
        QueryAsync(sql, default, parameters).GetAwaiter().GetResult();

    public Task<PgResult> QueryAsync(string sql, PgCommandOptions options = default, params PgParameter[] parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        byte[] packet = parameters.Length == 0
            ? WireRequest.Simple(sql)
            : WireRequest.Query(sql, parameters);
        return _session.TransactionQueryAsync(this, packet, options);
    }

    public long? Execute(string sql, params PgParameter[] parameters) => Query(sql, parameters).AffectedRows;

    public async Task<long?> ExecuteAsync(string sql, PgCommandOptions options = default, params PgParameter[] parameters) =>
        (await QueryAsync(sql, options, parameters).ConfigureAwait(false)).AffectedRows;

    public void Commit() => CommitAsync().GetAwaiter().GetResult();

    /// <summary>Commit this session's transaction only; other
    /// sessions' transactions and managed state are untouched.</summary>
    public Task CommitAsync(CancellationToken cancellationToken = default) =>
        _session.TransactionCommandAsync(this, "COMMIT", commit: true, cleanup: false, cancellationToken);

    public void Rollback() => RollbackAsync().GetAwaiter().GetResult();

    /// <summary>Roll back this session's transaction only.</summary>
    public Task RollbackAsync(CancellationToken cancellationToken = default) =>
        _session.TransactionCommandAsync(this, "ROLLBACK", commit: false, cleanup: false, cancellationToken);

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Roll back if this handle still owns the session
    /// transaction; a completed/no-op cleanup never throws over a
    /// disposed session (its connection release rolls back).</summary>
    public ValueTask DisposeAsync() =>
        new(_session.TransactionCommandAsync(this, "ROLLBACK", commit: false, cleanup: true));
}
