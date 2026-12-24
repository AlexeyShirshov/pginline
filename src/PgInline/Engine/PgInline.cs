using System.Runtime.InteropServices;
using System.Text;
using PgInline.Interop;

namespace PgInline;

/// <summary>One embedded PostgreSQL session. Sync and async callers share a
/// FIFO dispatcher, which submits work to the single private native worker.</summary>
/// <remarks>Transactions begun here belong to the default session; use
/// <see cref="PgSession"/> (gated child transport) for independent
/// sessions. A streaming reader exclusively owns its session until
/// consumed or disposed.</remarks>
public sealed partial class PgInline : IDisposable, IAsyncDisposable, IReaderOwner, IPreparedStatementOwner
{
    private static readonly object s_openGate = new();
    // Process-wide engine lifetime state, guarded by s_openGate. A new
    // lifetime may start only from NeverStarted or CleanlyClosed; Poisoned
    // (failed startup or unclean close) fails closed for the process.
    private enum LifetimeState { NeverStarted, Active, CleanlyClosed, Poisoned }
    private static LifetimeState s_lifetimeState;
    private readonly object _gate = new();
    private readonly DispatchQueue _dispatch = new();
    private readonly CancellationTokenSource _copyShutdown = new();
    private Task? _closeTask;
    private volatile bool _failed; // dispatcher-owned; also read by gated exchange threads (#98 S2)
    private int _gatedExchangeCount; // guarded by _gate; gated exchanges in flight off the dispatcher
    private bool _closeClean; // dispatcher-owned; read after the close task completes
    private long _nextStatement;
    private ulong _nextRequest;
    private readonly SessionHandle _session = SessionHandle.Default;
    private readonly string _dataDirectory;
    private readonly string _runtimeDirectory;
    private readonly SessionPool _sessionPool = new(); // #88 S5: nonzero session allocation (bound 5 incl. default)
    private int _transactionState = (int)PgTransactionState.Idle;
    private PgTransaction? _transaction;
    private PgRowReader? _reader; // reserved under _gate, including queued starts
    private readonly PgBinaryTypeCatalogCache _binaryCatalog = new(); // per-lifetime, never static

    private PgInline(string dataDirectory, string runtimeDirectory)
    {
        _dataDirectory = dataDirectory;
        _runtimeDirectory = runtimeDirectory;
    }

    public PgTransactionState TransactionState => (PgTransactionState)Volatile.Read(ref _transactionState);

    public static unsafe PgInline Open(string dataDirectory, string? runtimeDirectory = null)
        => OpenCore(dataDirectory, runtimeDirectory, null);

    /// <summary>Opens the engine after managed staging of an explicit consumer extension set:
    /// every declared file is SHA-256-verified, copied into the resolved runtime layout
    /// (<c>lib/postgresql</c> for libraries, <c>share/postgresql/extension</c> for control/SQL),
    /// stale files staged by a previous consumer Open for the same directories are removed, and
    /// the managed <c>dynamic_library_path</c> line is written to <c>postgresql.conf</c> — all
    /// fail-closed before the native engine starts.</summary>
    /// <remarks><para>Trust warning: a consumer library (<c>.so</c>/<c>.dylib</c>/<c>.dll</c>) is
    /// native code running in this process if the engine accepts and loads it. Supply only trusted
    /// files with out-of-band verified hashes; PgInline does not sandbox them.</para>
    /// <para>On Linux the native engine accepts a shared library only when it is a reviewed
    /// bundled module or was staged by the active consumer set for this data directory (the
    /// tracking record in the data directory); unstaged loads are rejected before loading, and a
    /// consumer library must be linked against <c>libpginline.so</c> like the bundled modules.
    /// On macOS the Darwin loader applies the same staged-identity rule to a consumer
    /// <c>.dylib</c> (authored bounded provider export gate at ABI 9; live proof pending
    /// CI restaging/run, unstaged loads rejected, symbol lookup bound to the accepted
    /// module's handle); on Windows the Windows loader applies the same staged-identity
    /// rule to a consumer <c>.dll</c> (authored bounded provider export gate at ABI 9;
    /// live proof pending CI restaging/run, unstaged loads
    /// rejected, symbol lookup bound to the accepted module's handle). End-to-end live
    /// proof of the Linux, macOS and Windows acceptance runs in CI and is not asserted
    /// by staging itself. An
    /// empty set removes previously staged consumer files and the managed configuration
    /// line; the legacy Open without a set leaves managed staging untouched.</para></remarks>
    /// <param name="dataDirectory">Cluster data directory.</param>
    /// <param name="runtimeDirectory">Runtime directory override, or null for the packaged runtime.</param>
    /// <param name="extensions">Explicit consumer extension set for this Open.</param>
    public static unsafe PgInline Open(string dataDirectory, string? runtimeDirectory, PgConsumerExtensionSet extensions)
        => OpenCore(dataDirectory, runtimeDirectory,
            extensions ?? throw new ArgumentNullException(nameof(extensions)));

    private static unsafe PgInline OpenCore(string dataDirectory, string? runtimeDirectory, PgConsumerExtensionSet? extensions)
    {
        _ = RuntimePackage.CurrentRid; // reject unsupported OS/architecture before native startup

        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        if (dataDirectory.Contains('\0'))
            throw new ArgumentException("Data directory contains a NUL character.", nameof(dataDirectory));
        if (extensions is not null)
            PgConsumerExtensionValidation.ValidateSources(extensions);
        var dataPath = Path.GetFullPath(dataDirectory);

        lock (s_openGate)
        {
            if (s_lifetimeState == LifetimeState.Active)
                throw new InvalidOperationException("An engine lifetime is already active in this process. Dispose the active engine before opening another.");
            if (s_lifetimeState == LifetimeState.Poisoned)
                throw new InvalidOperationException("A previous engine lifetime in this process did not shut down cleanly and cannot be reused. Restart the host process to reopen.");

            if (NativeMethods.AbiVersion() != RuntimePackage.Abi || NativeMethods.BufferSize() != sizeof(NativeBuffer))
                throw new InvalidOperationException($"Incompatible PgInline native ABI; version {RuntimePackage.Abi} is required.");

            var runtimePath = RuntimePackage.Resolve(runtimeDirectory);
            if (OperatingSystem.IsLinux())
                ClusterBootstrap.EnsureInitialized(dataPath, runtimePath);
            else if (OperatingSystem.IsWindows())
                ClusterBootstrapWindows.EnsureInitialized(dataPath, runtimePath);
            else if (OperatingSystem.IsMacOS())
                ClusterBootstrapMacOS.EnsureInitialized(dataPath, runtimePath);
            else
                throw new PlatformNotSupportedException("This PgInline build does not support the current operating system.");
            // Consumer staging runs on every Open with a set, including an existing cluster that
            // bootstrap returned from early. A staging failure here still precedes native startup.
            if (extensions is not null)
                ConsumerExtensionStaging.Stage(extensions, runtimePath, dataPath);
            // Argument/preparation failures above do not consume the native
            // lifetime. Once native startup is attempted, a failure leaves
            // stale backend globals that cannot be reused: fail closed.
            s_lifetimeState = LifetimeState.Active;
            // PostgreSQL's native Windows path routines expect forward-slash
            // local-drive paths; the Win32 adapter converts to UTF-16.
            var session = SessionHandle.Default;
            session.ValidateSupported();
            int rc = NativeMethods.Open(session.Value,
                OperatingSystem.IsWindows() ? dataPath.Replace('\\', '/') : dataPath,
                OperatingSystem.IsWindows() ? runtimePath.Replace('\\', '/') : runtimePath,
                out var output);
            try
            {
                CheckStatus(rc, output, "Native PostgreSQL startup failed");
            }
            catch
            {
                s_lifetimeState = LifetimeState.Poisoned;
                throw;
            }
            finally
            {
                NativeMethods.Free(output.Data);
            }
            try { return new PgInline(dataPath, runtimePath); }
            catch
            {
                // The native engine started but this instance could not be
                // constructed. Close it deterministically; only a healthy
                // native close makes the process reusable.
                int closeRc = NativeMethods.Close(session.Value, out var close);
                NativeMethods.Free(close.Data);
                s_lifetimeState = closeRc == 0 ? LifetimeState.CleanlyClosed : LifetimeState.Poisoned;
                throw;
            }
        }
    }

    public void Execute(string sql) => _ = Query(sql);
    public void Execute(string sql, params PgParameter[] parameters) => _ = Query(sql, parameters);
    public PgResult Query(string sql) => QueryAsync(sql).GetAwaiter().GetResult();
    public PgResult Query(string sql, params PgParameter[] parameters) => QueryAsync(sql, parameters).GetAwaiter().GetResult();
    public PgResult Query(string sql, PgCommandOptions options, params PgParameter[] parameters) =>
        QueryAsync(sql, options, parameters).GetAwaiter().GetResult();

    public Task<PgResult> QueryAsync(string sql, CancellationToken cancellationToken = default) =>
        SubmitQuery(WireRequest.Simple(sql), new PgCommandOptions(cancellationToken));
    public Task<PgResult> QueryAsync(string sql, params PgParameter[] parameters) =>
        QueryAsync(sql, default(PgCommandOptions), parameters);
    public Task<PgResult> QueryAsync(string sql, PgCommandOptions options, params PgParameter[] parameters) =>
        SubmitQuery(WireRequest.Query(sql, parameters, options.ResultFormat), options);

    public async Task ExecuteAsync(string sql, CancellationToken cancellationToken = default) =>
        _ = await QueryAsync(sql, cancellationToken).ConfigureAwait(false);
    public async Task ExecuteAsync(string sql, PgCommandOptions options, params PgParameter[] parameters) =>
        _ = await QueryAsync(sql, options, parameters).ConfigureAwait(false);

    public long? ExecuteNonQuery(string sql, params PgParameter[] parameters) => Query(sql, parameters).AffectedRows;
    public T Scalar<T>(string sql, params PgParameter[] parameters) => Query(sql, parameters).Get<T>(0, 0);
    public async Task<long?> ExecuteNonQueryAsync(string sql, PgCommandOptions options = default, params PgParameter[] parameters) =>
        (await QueryAsync(sql, options, parameters).ConfigureAwait(false)).AffectedRows;
    public async Task<T> ScalarAsync<T>(string sql, PgCommandOptions options = default, params PgParameter[] parameters) =>
        (await QueryAsync(sql, options, parameters).ConfigureAwait(false)).Get<T>(0, 0);

    private Task<PgResult> SubmitQuery(byte[] packet, PgCommandOptions options, PgTransaction? transaction = null)
    {
        options.Validate();
        var enqueued = Enqueue(() =>
        {
            EnsureUsable();
            if (transaction is not null) EnsureTransaction(transaction);
            return Exchange(packet, ReplyKind.Query, options).Result;
        }, options.CancellationToken);
        return AttachBinaryCatalogAfterAsync(enqueued, options.CancellationToken);
    }

    private async Task<PgResult> AttachBinaryCatalogAfterAsync(Task<PgResult> enqueued, CancellationToken cancellationToken)
    {
        var result = await enqueued.ConfigureAwait(false);
        await AttachBinaryCatalogAsync(result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public PgPreparedStatement Prepare(string sql, params PgType[] parameterTypes) =>
        PrepareAsync(sql, default, parameterTypes).GetAwaiter().GetResult();

    public Task<PgPreparedStatement> PrepareAsync(string sql, CancellationToken cancellationToken = default, params PgType[] parameterTypes)
    {
        ArgumentNullException.ThrowIfNull(parameterTypes);
        return PrepareWithOidsAsync(sql, cancellationToken, Array.ConvertAll(parameterTypes, static t => (uint)t));
    }

    public PgPreparedStatement PrepareWithOids(string sql, params uint[] parameterTypeOids) =>
        PrepareWithOidsAsync(sql, default, parameterTypeOids).GetAwaiter().GetResult();

    public Task<PgPreparedStatement> PrepareWithOidsAsync(string sql, CancellationToken cancellationToken = default, params uint[] parameterTypeOids)
    {
        ArgumentNullException.ThrowIfNull(parameterTypeOids);
        var types = (uint[])parameterTypeOids.Clone();
        return Enqueue(() =>
        {
            EnsureUsable();
            string name = "pginline_" + checked(++_nextStatement).ToString(System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                var reply = Exchange(WireRequest.Prepare(name, sql, types), ReplyKind.Prepare,
                    new PgCommandOptions(cancellationToken));
                return new PgPreparedStatement(this, name, reply.ParameterOids!);
            }
            catch (Exception ex) when (ex is PgSqlException or OperationCanceledException or TimeoutException)
            {
                if (!_failed) _ = Exchange(WireRequest.Close(name), ReplyKind.Close);
                throw;
            }
        }, cancellationToken);
    }

    internal Task<PgResult> ExecutePreparedAsync(string name, uint[] types, PgParameter[] parameters, PgCommandOptions options) =>
        SubmitQuery(PreparedPacket(name, types, parameters, options.ResultFormat), options);

    internal static byte[] PreparedPacket(string name, uint[] types, PgParameter[] parameters, PgFormat resultFormat = PgFormat.Text)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (types.Length != parameters.Length)
            throw new ArgumentException("Incorrect prepared parameter count.", nameof(parameters));
        for (int i = 0; i < parameters.Length; ++i)
        {
            ArgumentNullException.ThrowIfNull(parameters[i]);
            if (parameters[i].TypeOid != 0 && parameters[i].TypeOid != types[i])
                throw new ArgumentException($"Parameter {i + 1} expects PostgreSQL OID {types[i]}.", nameof(parameters));
        }
        return WireRequest.Bind(name, parameters, resultFormat);
    }

    internal Task ClosePreparedAsync(string name)
    {
        lock (_gate)
        {
            if (_closeTask is not null) return Task.CompletedTask;
            EnsureNoReader();
            return _dispatch.Enqueue(() =>
            {
                if (!_failed) _ = Exchange(WireRequest.Close(name), ReplyKind.Close);
                return true;
            });
        }
    }

    public PgTransaction BeginTransaction(PgIsolationLevel isolation = PgIsolationLevel.ReadCommitted, bool readOnly = false) =>
        BeginTransactionAsync(isolation, readOnly).GetAwaiter().GetResult();

    public Task<PgTransaction> BeginTransactionAsync(PgIsolationLevel isolation = PgIsolationLevel.ReadCommitted,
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
        return Enqueue(() =>
        {
            EnsureUsable();
            if (TransactionState != PgTransactionState.Idle)
                throw new InvalidOperationException("The default session already has a transaction.");
            // Transaction boundary commands accept queued cancellation only.
            _ = Exchange(WireRequest.Simple("BEGIN ISOLATION LEVEL " + level + (readOnly ? " READ ONLY" : " READ WRITE")), ReplyKind.Query);
            if (TransactionState != PgTransactionState.Active)
                throw new InvalidOperationException("PostgreSQL did not begin a transaction.");
            var transaction = new PgTransaction(this, isolation, readOnly);
            Volatile.Write(ref _transaction, transaction);
            return transaction;
        }, cancellationToken);
    }

    internal bool OwnsTransaction(PgTransaction transaction) => ReferenceEquals(Volatile.Read(ref _transaction), transaction);
    internal Task<PgResult> TransactionQueryAsync(PgTransaction transaction, string sql, PgCommandOptions options, PgParameter[] parameters) =>
        // The simple-query protocol cannot request a result format, so a binary
        // request always takes the extended path even without parameters.
        SubmitQuery(parameters.Length == 0 && options.ResultFormat == PgFormat.Text
            ? WireRequest.Simple(sql)
            : WireRequest.Query(sql, parameters, options.ResultFormat), options, transaction);

    internal Task TransactionCommandAsync(PgTransaction transaction, string sql, bool commit, bool cleanup,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (cleanup && (_closeTask is not null || !OwnsTransaction(transaction))) return Task.CompletedTask;
            ObjectDisposedException.ThrowIf(_closeTask is not null, this);
            EnsureNoReader();
            return _dispatch.Enqueue(() =>
            {
                if (cleanup && (!OwnsTransaction(transaction) || _failed)) return true;
                EnsureUsable();
                EnsureTransaction(transaction);
                if (commit && TransactionState == PgTransactionState.Failed)
                    throw new InvalidOperationException("Transaction is aborted; roll back before committing.");
                var result = Exchange(WireRequest.Simple(sql), ReplyKind.Query).Result;
                if (commit && (result.CommandTag != "COMMIT" || TransactionState != PgTransactionState.Idle))
                    throw new InvalidOperationException("PostgreSQL did not commit the transaction.");
                return true;
            }, cancellationToken);
        }
    }

    private void EnsureTransaction(PgTransaction transaction)
    {
        if (!OwnsTransaction(transaction))
            throw new InvalidOperationException("This transaction is no longer active.");
    }

    private void SetState(PgTransactionState state)
    {
        Volatile.Write(ref _transactionState, (int)state);
        if (state is PgTransactionState.Idle or PgTransactionState.Unavailable)
            Volatile.Write(ref _transaction, null);
    }

    private void Fail()
    {
        _failed = true;
        SetState(PgTransactionState.Unavailable);
    }

    // #88 S6-C1: a nonzero (gated PgSession) connection fault is scoped
    // to that session's slot. Slot-scoped native statuses (3 OOM, 5
    // engine/connection failed on this slot, 7 response limit) already
    // poison only the native slot (gated_poison_slot in the bridge), so
    // they must not trip the engine latch here; the session layer marks
    // the owning PgSession faulted instead. Engine-scoped statuses
    // (2 not-usable, 4 startup, ...) keep the engine Fail() so every
    // session fail-closes. The default handle keeps the pre-S6 Fail()
    // semantics byte-identically (it is the engine object itself).
    private void FailForFault(SessionHandle handle, int rc)
    {
        if (handle.IsDefault || rc is not (3 or 5 or 7))
            Fail();
    }

    private Task<T> Enqueue<T>(Func<T> action, CancellationToken token = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closeTask is not null, this);
            EnsureNoReader();
            return _dispatch.Enqueue(action, token);
        }
    }

    private void EnsureNoReader()
    {
        if (_dispatch.IsDispatcherThread)
            throw new InvalidOperationException("A COPY source, destination or callback must not reenter its PgInline session.");
        if (_reader is not null)
            throw new InvalidOperationException("Consume or dispose the active streaming reader before issuing another command.");
    }

    private void EnsureUsable()
    {
        if (_failed)
            throw new InvalidOperationException("PostgreSQL engine is poisoned. Restart the host process.");
    }

    // #98 S2: gated PgSession buffered exchanges leave the FIFO
    // dispatcher (per-session serialization lives in the session
    // transport) and run on caller-threadpool work directly against
    // the native gated connections. Registration is atomic with the
    // closing check under _gate, so engine close (CloseCore, on the
    // dispatcher) drains exactly the exchanges that entered before
    // close started and rejects every later one; the default session
    // keeps the FIFO path unchanged.
    internal void EnterGatedExchange()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closeTask is not null, this);
            EnsureUsable();
            _gatedExchangeCount++;
        }
    }

    internal void ExitGatedExchange()
    {
        lock (_gate)
        {
            if (--_gatedExchangeCount == 0)
                Monitor.PulseAll(_gate);
        }
    }

    private unsafe WireReply Exchange(byte[] packet, ReplyKind kind, PgCommandOptions options = default, bool batchMember = false)
        => Exchange(packet, kind, options, batchMember, _session, stateSink: null);

    // #88 S5: handle-parameterized exchange. The default path passes
    // _session with a null sink and keeps byte-identical semantics
    // (SetState on this engine). A nonzero handle is reachable only
    // from the session transport after pool+gate validation in the
    // session layer; its ReadyForQuery state goes to the sink (the
    // owning session), never into this engine's default state.
    private unsafe WireReply Exchange(byte[] packet, ReplyKind kind, PgCommandOptions options, bool batchMember,
        SessionHandle handle, Action<PgTransactionState>? stateSink)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        // Interlocked: gated exchanges may allocate request IDs off
        // the dispatcher thread (#98 S2); IDs stay unique/monotonic.
        ulong requestId = options.CancellationToken.CanBeCanceled || options.Timeout.HasValue
            ? (ulong)Interlocked.Increment(ref _nextRequest) : 0;
        if (handle.IsDefault)
            handle.ValidateSupported();
        else
            SessionHandle.ValidateChildTransportGate();
        using var control = new CommandControl(requestId, options, null, handle,
            sessionPrevalidated: !handle.IsDefault);
        fixed (byte* input = packet)
        {
            NativeBuffer output;
            int rc = batchMember
                ? NativeMethods.ExchangeBatch(handle.Value, input, (nuint)packet.Length, requestId, out output)
                : NativeMethods.ExchangeControlled(handle.Value, input, (nuint)packet.Length, requestId, out output);
            try
            {
                if (rc != 0 && rc != 1) FailForFault(handle, rc);
                CheckStatus(rc, output, "Native PostgreSQL request failed");
                WireReply reply;
                try
                {
                    reply = WireResult.Parse(new ReadOnlySpan<byte>(output.Data, checked((int)output.Length)), kind, options.ResultFormat);
                }
                catch (InvalidDataException) { if (handle.IsDefault) Fail(); throw; }
                catch (NotSupportedException)
                {
                    // The native boundary is valid even if the buffered API
                    // cannot materialize the result shape (e.g. multiple sets).
                    var bytes = new ReadOnlySpan<byte>(output.Data, checked((int)output.Length));
                    if (bytes.Length >= 6) ApplyState((PgTransactionState)bytes[^1], stateSink);
                    throw;
                }
                ApplyState(reply.State, stateSink);
                if (reply.Error is { } error) throw control.Translate(error);
                return reply;
            }
            finally { NativeMethods.Free(output.Data); }
        }
    }

    private void ApplyState(PgTransactionState state, Action<PgTransactionState>? stateSink)
    {
        if (stateSink is null)
            SetState(state);
        else
            stateSink(state);
    }

    public PgRowReader OpenReader(string sql) => OpenReaderAsync(sql).GetAwaiter().GetResult();
    public PgRowReader OpenReader(string sql, PgCommandOptions options, params PgParameter[] parameters) =>
        OpenReaderAsync(sql, options, parameters).GetAwaiter().GetResult();
    public Task<PgRowReader> OpenReaderAsync(string sql, CancellationToken cancellationToken = default) =>
        StartReaderAsync(WireRequest.Simple(sql), new PgCommandOptions(cancellationToken));
    public Task<PgRowReader> OpenReaderAsync(string sql, PgCommandOptions options, params PgParameter[] parameters) =>
        StartReaderAsync(WireRequest.Query(sql, parameters, options.ResultFormat), options);

    internal Task<PgRowReader> StartReaderAsync(byte[] packet, PgCommandOptions options, PgTransaction? transaction = null)
    {
        options.Validate();
        options.CancellationToken.ThrowIfCancellationRequested();
        PgRowReader reader;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closeTask is not null, this);
            EnsureNoReader();
            reader = new PgRowReader(this, options.CancellationToken, options.ResultFormat, BinaryCatalog);
            _reader = reader;
            // Do not skip the producer job on queued cancellation: it must
            // always complete the reader and release its reservation on failure.
            _ = _dispatch.Enqueue(() =>
            {
                RunStream(reader, packet, options, transaction);
                return true;
            });
        }
        return reader.InitializeAsync();
    }

    private unsafe void RunStream(PgRowReader reader, byte[] packet, PgCommandOptions options, PgTransaction? transaction)
        => RunStream(reader, packet, options, transaction, _session, stateSink: null);

    // #88 S5: session-reader variant. Default behavior unchanged when
    // handle is the default session; a nonzero handle (already
    // pool+gate validated by the session layer) routes the stream and
    // its cancel strictly by that handle and reports ReadyForQuery
    // state to the session sink, never to the default state.
    private unsafe void RunStream(PgRowReader reader, byte[] packet, PgCommandOptions options, PgTransaction? transaction,
        SessionHandle handle, Action<PgTransactionState>? stateSink)
    {
        Exception? failure = null;
        try
        {
            EnsureUsable();
            if (transaction is not null) EnsureTransaction(transaction);
            reader.Token.ThrowIfCancellationRequested();
            // Capture the ID once (#98 S2): gated exchanges allocating
            // IDs concurrently must not split control from the call.
            ulong requestId = (ulong)Interlocked.Increment(ref _nextRequest);
            var control = new CommandControl(requestId,
                options with { CancellationToken = reader.Token }, reader.StopOutput, handle,
                sessionPrevalidated: !handle.IsDefault);
            try
            {
                var gh = GCHandle.Alloc(reader);
                try
                {
                    fixed (byte* input = packet)
                    {
                        if (handle.IsDefault)
                            handle.ValidateSupported();
                        else
                            SessionHandle.ValidateChildTransportGate();
                        int rc = NativeMethods.ExchangeStream(handle.Value, input, (nuint)packet.Length, requestId,
                            &PgRowReader.Receive, GCHandle.ToIntPtr(gh), out byte ready, out var output);
                        try
                        {
                            if (rc != 0 && rc != 1) FailForFault(handle, rc);
                            CheckStatus(rc, output, "Native PostgreSQL streaming request failed");
                            ApplyState((PgTransactionState)ready, stateSink);
                        }
                        finally { NativeMethods.Free(output.Data); }
                    }
                }
                finally { gh.Free(); }
            }
            finally { control.Dispose(); }
            failure = control.CancellationError();
        }
        catch (Exception ex) { failure = ex; }
        finally { reader.CompleteProducer(failure); }
    }

    internal void ReleaseReader(PgRowReader reader)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_reader, reader)) _reader = null;
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync()
    {
        if (_dispatch.IsDispatcherThread)
            throw new InvalidOperationException("A COPY callback must not dispose its PgInline session.");
        lock (_gate)
        {
            if (_closeTask is null)
            {
                // A suspended consumer must not leave the producer blocked.
                var reader = _reader;
                reader?.Abort();
                _copyShutdown.Cancel();
                Task close = _dispatch.Enqueue(() => { CloseCore(); return true; });
                _dispatch.Complete();
                _closeTask = CloseAndReleaseReaderAsync(close, reader);
            }
            return new ValueTask(_closeTask);
        }
    }

    private async Task CloseAndReleaseReaderAsync(Task close, PgRowReader? reader)
    {
        try { await close.ConfigureAwait(false); }
        finally
        {
            try
            {
                if (reader is not null) await reader.DisposeAsync().ConfigureAwait(false);
            }
            finally { ReleaseLifetime(); }
        }
    }

    // Runs exactly once, when this instance's close task settles. The
    // process becomes reusable only after a healthy native close of an
    // engine that was never poisoned; every other outcome fails closed.
    private void ReleaseLifetime()
    {
        lock (s_openGate)
        {
            if (s_lifetimeState == LifetimeState.Active)
                s_lifetimeState = _closeClean ? LifetimeState.CleanlyClosed : LifetimeState.Poisoned;
        }
    }

    private unsafe void CloseCore()
    {
        // #98 S2: gated exchanges run off-dispatcher; drain them
        // before the native close touches the pooled connections.
        // EnterGatedExchange rejects new entrants once _closeTask is
        // set, so the count only decreases from here.
        lock (_gate)
        {
            while (_gatedExchangeCount > 0)
                Monitor.Wait(_gate);
        }
        SetState(PgTransactionState.Unavailable);
        _session.ValidateSupported();
        int rc = NativeMethods.Close(_session.Value, out var output);
        _closeClean = rc == 0 && !_failed;
        try { CheckStatus(rc, output, "Native PostgreSQL shutdown failed"); }
        finally { NativeMethods.Free(output.Data); _copyShutdown.Dispose(); }
    }

    internal static unsafe void CheckStatus(int status, NativeBuffer output, string fallback)
    {
        if (status == 0)
            return;
        string diagnostic = output.Data == null || output.Length == 0
            ? fallback
            : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(output.Data, checked((int)output.Length)));
        throw new PgNativeException(status, $"{diagnostic} (native status {status}).");
    }
}
