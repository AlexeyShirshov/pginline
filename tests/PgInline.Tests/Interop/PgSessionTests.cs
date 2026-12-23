using System.Text;
using PgInline.Interop;
using Xunit;

namespace PgInline.Tests;

/// <summary>#88 S5 managed session surface over a fake transport seam:
/// obtain/lifecycle, per-session transaction attribution, prepared
/// affinity (explicit reject), reader/COPY reservations, cancel
/// routing, gate-off no-fake rejection and pool wiring — all without
/// a live socket or engine (live scenarios are CI-pending authored
/// integration tests).</summary>
public sealed class PgSessionTests
{
    /// <summary>Fake transport: per-handle ReadyForQuery state machine
    /// over the raw wire bytes (BEGIN/COMMIT/ROLLBACK substrings),
    /// recording every allocation/release/exchange/cancel by handle.</summary>
    private sealed class FakeTransport : ISessionTransport
    {
        public bool GateEnabled { get; set; } = true;
        public List<(ulong Handle, string Text)> Exchanges { get; } = [];
        public List<ulong> Allocations { get; } = [];
        public List<ulong> Releases { get; } = [];
        public List<(ulong Handle, ulong Id)> Cancels { get; } = [];
        private readonly Dictionary<ulong, PgTransactionState> _states = [];

        public Func<SessionHandle, bool, string, Stream, PgCommandOptions, IProgress<long>?, Action<PgTransactionState>, Task<PgCopyResult>>? CopyFactory;

        public void AllocateNative(SessionHandle handle) => Allocations.Add(handle.Value);
        public void ReleaseNative(SessionHandle handle) => Releases.Add(handle.Value);
        public void Cancel(SessionHandle handle, ulong requestId) => Cancels.Add((handle.Value, requestId));

        public Task<WireReply> ExchangeAsync(SessionHandle handle, byte[] packet, ReplyKind kind,
            PgCommandOptions options, Action<PgTransactionState> stateSink)
        {
            string text = Encoding.UTF8.GetString(packet);
            Exchanges.Add((handle.Value, text));
            var current = _states.GetValueOrDefault(handle.Value, PgTransactionState.Idle);
            string tag = "";
            if (text.Contains("BEGIN", StringComparison.Ordinal)) { current = PgTransactionState.Active; tag = "BEGIN"; }
            else if (text.Contains("COMMIT", StringComparison.Ordinal)) { current = PgTransactionState.Idle; tag = "COMMIT"; }
            else if (text.Contains("ROLLBACK", StringComparison.Ordinal)) { current = PgTransactionState.Idle; tag = "ROLLBACK"; }
            _states[handle.Value] = current;
            stateSink(current);
            uint[]? oids = kind == ReplyKind.Prepare ? [25] : null;
            var result = new PgResult(["?column?"], []) { CommandTag = tag };
            return Task.FromResult(new WireReply(result, oids, current, null));
        }

        public Task<PgRowReader> OpenReaderAsync(SessionHandle handle, byte[] packet, PgCommandOptions options,
            IReaderOwner owner, Action<PgTransactionState> stateSink)
        {
            var reader = new PgRowReader(owner, options.CancellationToken);
            reader.CompleteProducer(null);
            return Task.FromResult(reader);
        }

        public Task<PgCopyResult> CopyAsync(SessionHandle handle, bool import, string sql, Stream stream,
            PgCommandOptions options, IProgress<long>? progress, Action<PgTransactionState> stateSink)
        {
            if (CopyFactory is not null)
                return CopyFactory(handle, import, sql, stream, options, progress, stateSink);
            return Task.FromResult(new PgCopyResult(0, 0, PgFormat.Text, 0, "COPY 0"));
        }
    }

    private static (SessionPool Pool, FakeTransport Fake) NewWorld()
        => (new SessionPool(), new FakeTransport());

    // ---- S5-C2 obtain/lifecycle -------------------------------------------

    [Fact]
    public void S5_C2_ObtainMultipleSessions_DistinctPooledHandles()
    {
        var (pool, fake) = NewWorld();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        Assert.False(a.Handle.IsDefault);
        Assert.False(b.Handle.IsDefault);
        Assert.NotEqual(a.Handle, b.Handle);
        Assert.True(pool.IsAllocated(a.Handle));
        Assert.True(pool.IsAllocated(b.Handle));
        Assert.Equal(2, pool.AllocatedCount);
        // Lazy native allocation: nothing allocated before first gated use.
        Assert.Empty(fake.Allocations);
    }

    [Fact]
    public void S5_C2_CreateOnClosedOrPoisonedOwner_Rejected()
    {
        var (pool, fake) = NewWorld();

        Assert.Throws<InvalidOperationException>(
            () => PgSession.Create(pool, fake, () => true));
        Assert.Equal(0, pool.AllocatedCount);
    }

    [Fact]
    public async Task S5_C2_DisposeOneSession_LeavesEngineAndOtherSessionManaged()
    {
        var (pool, fake) = NewWorld();
        var a = PgSession.Create(pool, fake);
        var b = PgSession.Create(pool, fake);
        _ = await a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken);
        _ = await b.QueryAsync("SELECT 1", TestContext.Current.CancellationToken);

        a.Dispose();

        // Only A's native slot freed; pool slot released; B untouched.
        Assert.Equal([a.Handle.Value], fake.Releases);
        Assert.False(pool.IsAllocated(a.Handle));
        Assert.True(pool.IsAllocated(b.Handle));
        _ = await b.QueryAsync("SELECT 2", TestContext.Current.CancellationToken);
        Assert.Equal(b.Handle.Value, fake.Exchanges[^1].Handle);

        // Idempotent dispose: no second native free, no pool double-release.
        a.Dispose();
        Assert.Single(fake.Releases);
        b.Dispose();
    }

    [Fact]
    public async Task S5_C2_UseAfterDispose_FailsClosed()
    {
        var (pool, fake) = NewWorld();
        var a = PgSession.Create(pool, fake);
        a.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(fake.Exchanges);
    }

    // ---- S5-C3 per-session txn + pool wiring ------------------------------

    [Fact]
    public async Task S5_C3_BeginTwiceOnSameSession_RejectedBeforeNative()
    {
        var (pool, fake) = NewWorld();
        using var a = PgSession.Create(pool, fake);

        var txn = await a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Active, a.TransactionState);
        int exchangesAfterBegin = fake.Exchanges.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() => a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(exchangesAfterBegin, fake.Exchanges.Count);

        await txn.RollbackAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Idle, a.TransactionState);
    }

    [Fact]
    public async Task S5_C3_CommitOneSession_LeavesOtherTransactionState()
    {
        var (pool, fake) = NewWorld();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        var txnA = await a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        var txnB = await b.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await txnA.CommitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PgTransactionState.Idle, a.TransactionState);
        Assert.True(txnA.IsCompleted);
        Assert.Equal(PgTransactionState.Active, b.TransactionState);
        Assert.False(txnB.IsCompleted);

        await txnB.RollbackAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Idle, b.TransactionState);
        Assert.True(txnB.IsCompleted);
    }

    [Fact]
    public async Task S5_C3_ReadyForQueryAttribution_PerSession()
    {
        var (pool, fake) = NewWorld();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        var txnA = await a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        _ = await b.QueryAsync("SELECT 1", TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Active, a.TransactionState);
        Assert.Equal(PgTransactionState.Idle, b.TransactionState);

        var txnB = await b.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await txnA.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Idle, a.TransactionState);
        Assert.Equal(PgTransactionState.Active, b.TransactionState);
        Assert.Equal(PgTransactionState.Active, txnB.State);

        await txnB.RollbackAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void S5_C3_SessionPoolExhaustion_ExplicitReject()
    {
        var (pool, fake) = NewWorld();
        var sessions = new List<PgSession>();
        // Usable bound 5 incl. default slot (reserve=3 receipt) -> 4 nonzero.
        for (int i = 0; i < SessionPool.UsableBound - 1; i++)
            sessions.Add(PgSession.Create(pool, fake));

        Assert.Throws<InvalidOperationException>(
            () => PgSession.Create(pool, fake));
        Assert.Equal(SessionPool.UsableBound - 1, pool.AllocatedCount);

        foreach (var s in sessions)
            s.Dispose();
        Assert.Equal(0, pool.AllocatedCount);
    }

    [Fact]
    public async Task S5_C3_UnknownOrFreedHandle_RejectedBeforeTransport()
    {
        var (pool, fake) = NewWorld();
        var a = PgSession.Create(pool, fake);
        pool.Release(a.Handle); // simulate externally freed slot

        await Assert.ThrowsAsync<InvalidOperationException>(() => a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(fake.Exchanges);
        Assert.Empty(fake.Allocations);
    }

    // ---- S5-C4 affinity + reservations ------------------------------------

    [Fact]
    public async Task S5_C4_PreparedCrossSession_ExplicitReject()
    {
        var (pool, fake) = NewWorld();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        var stmt = await a.PrepareAsync("SELECT $1", TestContext.Current.CancellationToken, PgType.Text);
        Assert.Equal([25u], stmt.ParameterTypeOids);

        // Own execution routes to A only.
        _ = stmt.Query(PgParameter.FromText(PgType.Text, "x"));
        Assert.Equal(a.Handle.Value, fake.Exchanges[^1].Handle);
        Assert.Contains("pginline_session_", fake.Exchanges[^1].Text, StringComparison.Ordinal);

        // Foreign execution through B: explicit reject, B never exchanges.
        int bExchanges = fake.Exchanges.Count(e => e.Handle == b.Handle.Value);
        Assert.Throws<InvalidOperationException>(
            () => b.Query(stmt, PgParameter.FromText(PgType.Text, "x")));
        Assert.Equal(bExchanges, fake.Exchanges.Count(e => e.Handle == b.Handle.Value));

        // Own-session entry point executes on A.
        _ = a.Query(stmt, PgParameter.FromText(PgType.Text, "y"));
        Assert.Equal(a.Handle.Value, fake.Exchanges[^1].Handle);

        await stmt.DisposeAsync();
        Assert.Equal(a.Handle.Value, fake.Exchanges[^1].Handle); // Close on A
    }

    [Fact]
    public async Task S5_C4_ReaderReservation_ConflictsOwnSessionOnly()
    {
        var (pool, fake) = NewWorld();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        var readerA = await a.OpenReaderAsync("SELECT 1", TestContext.Current.CancellationToken);

        // Second reservation on the SAME session rejects managed-side.
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.OpenReaderAsync("SELECT 2", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => a.CopyFromAsync("COPY t FROM STDIN", new MemoryStream()));

        // Foreign session is not blocked by A's reservation.
        var readerB = await b.OpenReaderAsync("SELECT 3", TestContext.Current.CancellationToken);

        // Releasing A's reader frees only A's reservation.
        readerA.Cancel();
        await readerA.DisposeAsync();
        var readerA2 = await a.OpenReaderAsync("SELECT 4", TestContext.Current.CancellationToken);
        readerA2.Cancel();
        await readerA2.DisposeAsync();

        readerB.Cancel();
        await readerB.DisposeAsync();
    }

    [Fact]
    public async Task S5_C4_CopyReservation_BlocksOwnReaderNotForeignSession()
    {
        var (pool, fake) = NewWorld();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        var gate = new TaskCompletionSource<PgCopyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.CopyFactory = (_, _, _, _, _, _, _) => gate.Task;

        var copyTask = a.CopyFromAsync("COPY t FROM STDIN", new MemoryStream());

        await Assert.ThrowsAsync<InvalidOperationException>(() => a.OpenReaderAsync("SELECT 1", TestContext.Current.CancellationToken));
        var readerB = await b.OpenReaderAsync("SELECT 1", TestContext.Current.CancellationToken); // foreign free

        gate.SetResult(new PgCopyResult(0, 0, PgFormat.Text, 0, "COPY 0"));
        _ = await copyTask;

        // A is free again after the copy completes.
        var readerA = await a.OpenReaderAsync("SELECT 2", TestContext.Current.CancellationToken);
        readerA.Cancel();
        await readerA.DisposeAsync();
        readerB.Cancel();
        await readerB.DisposeAsync();
    }

    [Fact]
    public void S5_C4_CancelRoutesOnlyOwnSession()
    {
        var pool = new SessionPool();
        var handleA = pool.Allocate();
        var handleB = pool.Allocate();
        var gotA = new List<(ulong, ulong)>();
        var gotB = new List<(ulong, ulong)>();

        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();
        using var controlA = new CommandControl(41, new PgCommandOptions(ctsA.Token), null,
            handleA, sessionPrevalidated: true, cancelSink: (h, id) => gotA.Add((h, id)));
        using var controlB = new CommandControl(42, new PgCommandOptions(ctsB.Token), null,
            handleB, sessionPrevalidated: true, cancelSink: (h, id) => gotB.Add((h, id)));

        // The non-prevalidated construction still rejects nonzero handles
        // before any registration (baseline guard preserved).
        Assert.Throws<NotSupportedException>(() => new CommandControl(43, default, session: handleA));

        ctsA.Cancel();
        Assert.Equal([(handleA.Value, 41UL)], gotA);
        Assert.Empty(gotB);

        ctsB.Cancel();
        Assert.Equal([(handleB.Value, 42UL)], gotB);
        Assert.Single(gotA);
    }

    // ---- S5-C5 no-fake gated routing ---------------------------------------

    [Fact]
    public async Task S5_C5_GateOffBeginAndQuery_RejectedBeforeTransport()
    {
        var (pool, fake) = NewWorld();
        fake.GateEnabled = false;
        using var a = PgSession.Create(pool, fake);

        await Assert.ThrowsAsync<InvalidOperationException>(() => a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.OpenReaderAsync("SELECT 1", TestContext.Current.CancellationToken));

        // No native allocation, no exchange, no cancel: crucially no
        // silent default-session fallback happened at the seam either.
        Assert.Empty(fake.Allocations);
        Assert.Empty(fake.Exchanges);
        Assert.Empty(fake.Releases);
        Assert.Equal(PgTransactionState.Idle, a.TransactionState);
    }

    [Fact]
    public async Task S5_C5_GateOnBegin_AllocatesNativeForOwnHandleOnly()
    {
        var (pool, fake) = NewWorld();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        var txn = await a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([a.Handle.Value], fake.Allocations);
        Assert.All(fake.Exchanges, e => Assert.Equal(a.Handle.Value, e.Handle));
        // B never began: its managed state stays Idle (no attribution leak).
        Assert.Equal(PgTransactionState.Idle, b.TransactionState);

        await txn.RollbackAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task S5_C5_TransportError_SurfacesNeverDefault()
    {
        var (pool, fake) = NewWorld();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        // Once A is disposed its transport must see no traffic; a failing
        // operation on A surfaces as its own error, B stays usable.
        a.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken));
        _ = await b.QueryAsync("SELECT 1", TestContext.Current.CancellationToken);
        Assert.All(fake.Exchanges, e => Assert.Equal(b.Handle.Value, e.Handle));
    }

    // ---- S5-C6 preservation -------------------------------------------------

    private static bool HasPublicMethod(
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)] Type type,
        string name)
        => type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static)
            .Any(m => m.Name == name);

    [Fact]
    public void S5_C6_LegacyPublicSurfacePreservedAndAdditionsAreSealed()
    {
        // Baseline legacy members still exist by name (additive-only change).
        // Overloads make Type.GetMethod(name) ambiguous, hence Any-lookup.
        Assert.True(HasPublicMethod(typeof(PgInline), "Open"));
        Assert.True(HasPublicMethod(typeof(PgInline), "Query"));
        Assert.True(HasPublicMethod(typeof(PgInline), "Prepare"));
        Assert.True(HasPublicMethod(typeof(PgInline), "BeginTransaction"));
        Assert.True(HasPublicMethod(typeof(PgInline), "OpenReader"));
        Assert.True(HasPublicMethod(typeof(PgInline), "CopyFrom"));
        Assert.NotNull(typeof(PgInline).GetProperty("TransactionState"));
        Assert.True(HasPublicMethod(typeof(PgTransaction), "Commit"));
        Assert.True(HasPublicMethod(typeof(PgTransaction), "Rollback"));
        Assert.True(HasPublicMethod(typeof(PgPreparedStatement), "Query"));
        Assert.True(HasPublicMethod(typeof(PgRowReader), "Read"));
        Assert.True(HasPublicMethod(typeof(PgRowReader), "Cancel"));

        // S5 additions are new sealed public types; the internal pool
        // and handle types stay non-public (existing S4 assertions hold).
        Assert.True(HasPublicMethod(typeof(PgInline), "OpenSession"));
        Assert.True(typeof(PgSession).IsPublic);
        Assert.True(typeof(PgSession).IsSealed);
        Assert.True(typeof(PgSessionTransaction).IsPublic);
        Assert.True(typeof(PgSessionTransaction).IsSealed);
        Assert.True(HasPublicMethod(typeof(PgSession), "BeginTransactionAsync"));
        Assert.True(HasPublicMethod(typeof(PgSessionTransaction), "CommitAsync"));
        Assert.True(HasPublicMethod(typeof(PgSessionTransaction), "RollbackAsync"));
        Assert.False(typeof(SessionPool).IsPublic);
        Assert.False(typeof(ISessionTransport).IsPublic);
    }
}
