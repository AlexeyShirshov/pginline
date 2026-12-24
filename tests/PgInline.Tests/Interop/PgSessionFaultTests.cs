using System.Text;
using PgInline.Interop;
using Xunit;

namespace PgInline.Tests;

/// <summary>#88 S6-C1 managed fault/poison semantics over a fake transport
/// seam: a connection fault faults only its own PgSession (further ops
/// reject before transport, never on the default connection), other
/// sessions' managed state stays intact and usable; engine-level loss
/// (owner poisoned, mirroring the production engine Fail() latch)
/// fail-closes every session with no default fallback. Live child
/// crash injection stays CI-pending (no live claim here).</summary>
public sealed class PgSessionFaultTests
{
    /// <summary>Fake transport with per-handle fault injection: when a
    /// fault factory returns an exception for a handle, that transport
    /// operation throws it without recording an exchange.</summary>
    private sealed class FaultFakeTransport : ISessionTransport
    {
        public bool GateEnabled { get; set; } = true;
        public List<(ulong Handle, string Text)> Exchanges { get; } = [];
        public List<ulong> Allocations { get; } = [];
        public List<ulong> Releases { get; } = [];
        public List<(ulong Handle, ulong Id)> Cancels { get; } = [];
        private readonly Dictionary<ulong, PgTransactionState> _states = [];

        public Func<SessionHandle, Exception?>? ExchangeFault;
        public Func<SessionHandle, Exception?>? AllocateFault;
        public Func<SessionHandle, Exception?>? ReaderFault;
        public Func<SessionHandle, Exception?>? CopyFault;

        public void AllocateNative(SessionHandle handle)
        {
            if (AllocateFault?.Invoke(handle) is { } ex)
                throw ex;
            Allocations.Add(handle.Value);
        }

        public void ReleaseNative(SessionHandle handle) => Releases.Add(handle.Value);
        public void Cancel(SessionHandle handle, ulong requestId) => Cancels.Add((handle.Value, requestId));

        public Task<WireReply> ExchangeAsync(SessionHandle handle, byte[] packet, ReplyKind kind,
            PgCommandOptions options, Action<PgTransactionState> stateSink)
        {
            if (ExchangeFault?.Invoke(handle) is { } ex)
                throw ex;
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
            if (ReaderFault?.Invoke(handle) is { } ex)
                throw ex;
            var reader = new PgRowReader(owner, options.CancellationToken);
            reader.CompleteProducer(null);
            return Task.FromResult(reader);
        }

        public Task<PgCopyResult> CopyAsync(SessionHandle handle, bool import, string sql, Stream stream,
            PgCommandOptions options, IProgress<long>? progress, Action<PgTransactionState> stateSink)
        {
            if (CopyFault?.Invoke(handle) is { } ex)
                throw ex;
            return Task.FromResult(new PgCopyResult(0, 0, PgFormat.Text, 0, "COPY 0"));
        }
    }

    private static PgNativeException Native(int status, string message = "fake native failure")
        => new(status, message);

    [Fact]
    public async Task S6_C1_ConnectionFault_MarksOnlyOwnSession_OthersIntactAndUsable()
    {
        var pool = new SessionPool();
        var fake = new FaultFakeTransport();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        var txnA = await a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        var txnB = await b.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Active, a.TransactionState);
        Assert.Equal(PgTransactionState.Active, b.TransactionState);

        // Fault only A's connection (slot-scoped ENGINE_FAILED).
        fake.ExchangeFault = h => h.Value == a.Handle.Value ? Native(5, "connection closed") : null;
        int aExchangesAtFault = fake.Exchanges.Count(e => e.Handle == a.Handle.Value);

        var ex = await Assert.ThrowsAsync<PgNativeException>(
            () => a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken));
        Assert.Equal(5, ex.Status);

        // Only A is faulted; its transaction state is Unavailable.
        Assert.True(a.IsFaulted);
        Assert.Equal(PgTransactionState.Unavailable, a.TransactionState);
        Assert.True(txnA.IsCompleted);
        Assert.Equal(PgTransactionState.Unavailable, txnA.State);

        // B's managed state is intact and B remains fully usable.
        Assert.False(b.IsFaulted);
        Assert.Equal(PgTransactionState.Active, b.TransactionState);
        Assert.False(txnB.IsCompleted);
        _ = await b.QueryAsync("SELECT 2", TestContext.Current.CancellationToken);
        await txnB.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Idle, b.TransactionState);

        // Further operations on A reject before transport (no exchange,
        // no allocation, and certainly no default-handle traffic).
        fake.ExchangeFault = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.QueryAsync("SELECT 3", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(aExchangesAtFault, fake.Exchanges.Count(e => e.Handle == a.Handle.Value));
        Assert.All(fake.Exchanges, e => Assert.NotEqual(0UL, e.Handle));
        Assert.All(fake.Allocations, h => Assert.NotEqual(0UL, h));
    }

    [Fact]
    public async Task S6_C1_EnginePoison_AllSessionsFailClosed_NoDefaultFallback()
    {
        var pool = new SessionPool();
        var fake = new FaultFakeTransport();
        bool engineDown = false; // mirrors the production engine Fail() latch
        using var a = PgSession.Create(pool, fake, () => engineDown);
        using var b = PgSession.Create(pool, fake, () => engineDown);

        _ = await a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken);
        _ = await b.QueryAsync("SELECT 1", TestContext.Current.CancellationToken);
        Assert.False(a.IsFaulted);
        Assert.False(b.IsFaulted);
        int exchangesBeforePoison = fake.Exchanges.Count;

        // Engine-level loss: every session fail-closes, nothing reaches
        // the transport afterwards, and no default fallback occurs.
        engineDown = true;
        Assert.True(a.IsFaulted);
        Assert.True(b.IsFaulted);

        var q1 = await Assert.ThrowsAsync<InvalidOperationException>(
            () => a.QueryAsync("SELECT 2", TestContext.Current.CancellationToken));
        Assert.Contains("poisoned", q1.Message, StringComparison.Ordinal);
        var q2 = await Assert.ThrowsAsync<InvalidOperationException>(
            () => b.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("poisoned", q2.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => b.OpenReaderAsync("SELECT 2", TestContext.Current.CancellationToken));

        Assert.Equal(exchangesBeforePoison, fake.Exchanges.Count);
        Assert.All(fake.Exchanges, e => Assert.NotEqual(0UL, e.Handle));
        Assert.Empty(fake.Cancels);
    }

    [Fact]
    public void S6_C1_Classification_Table()
    {
        // Slot-scoped statuses fault only the owning session.
        Assert.True(PgSession.IsConnectionFault(Native(3)));
        Assert.True(PgSession.IsConnectionFault(Native(5)));
        Assert.True(PgSession.IsConnectionFault(Native(7)));
        Assert.True(PgSession.IsConnectionFault(new InvalidDataException("bad wire")));

        // Everything else does not: argument/state/startup statuses are
        // caller or engine level, SQL errors reached ReadyForQuery,
        // cancellation is the caller's own request.
        Assert.False(PgSession.IsConnectionFault(Native(1)));
        Assert.False(PgSession.IsConnectionFault(Native(2)));
        Assert.False(PgSession.IsConnectionFault(Native(4)));
        Assert.False(PgSession.IsConnectionFault(
            new PgSqlException(new Dictionary<char, string> { ['M'] = "boom", ['C'] = "42601" })));
        Assert.False(PgSession.IsConnectionFault(new OperationCanceledException()));
        Assert.False(PgSession.IsConnectionFault(new TimeoutException()));
        Assert.False(PgSession.IsConnectionFault(new InvalidOperationException("nope")));
    }

    [Fact]
    public async Task S6_C1_ReaderFault_MarksSession_OtherSessionUsable()
    {
        var pool = new SessionPool();
        var fake = new FaultFakeTransport();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        fake.ReaderFault = h => h.Value == a.Handle.Value ? Native(5, "stream connection closed") : null;
        await Assert.ThrowsAsync<PgNativeException>(
            () => a.OpenReaderAsync("SELECT 1", TestContext.Current.CancellationToken));
        Assert.True(a.IsFaulted);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken));

        // B never faulted and streams normally.
        Assert.False(b.IsFaulted);
        var readerB = await b.OpenReaderAsync("SELECT 1", TestContext.Current.CancellationToken);
        readerB.Cancel();
        await readerB.DisposeAsync();
    }

    [Fact]
    public async Task S6_C1_CopyFault_MarksSession_OtherSessionUsable()
    {
        var pool = new SessionPool();
        var fake = new FaultFakeTransport();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        fake.CopyFault = h => h.Value == a.Handle.Value ? Native(7, "response limit") : null;
        await Assert.ThrowsAsync<PgNativeException>(
            () => a.CopyFromAsync("COPY t FROM STDIN", new MemoryStream()));
        Assert.True(a.IsFaulted);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => a.CopyToAsync("COPY t TO STDOUT", new MemoryStream()));

        Assert.False(b.IsFaulted);
        _ = await b.CopyFromAsync("COPY t FROM STDIN", new MemoryStream());
        Assert.False(b.IsFaulted);
    }

    [Fact]
    public async Task S6_C1_AllocationFault_MarksSession_OtherSessionUsable()
    {
        var pool = new SessionPool();
        var fake = new FaultFakeTransport();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        // Postmaster exits before A's allocation completes: the
        // allocation failure faults A (its connection never existed)
        // and records no exchange for it.
        fake.AllocateFault = h => h.Value == a.Handle.Value ? Native(5, "postmaster exited") : null;
        await Assert.ThrowsAsync<PgNativeException>(
            () => a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken));
        Assert.True(a.IsFaulted);
        Assert.DoesNotContain(fake.Exchanges, e => e.Handle == a.Handle.Value);

        Assert.False(b.IsFaulted);
        _ = await b.QueryAsync("SELECT 1", TestContext.Current.CancellationToken);
        Assert.Equal([b.Handle.Value], fake.Allocations);
    }

    [Fact]
    public async Task S6_C1_DisposeAfterFault_ReleasesPoolAndNativeSlotOnce()
    {
        var pool = new SessionPool();
        var fake = new FaultFakeTransport();
        var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        _ = await a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken);
        fake.ExchangeFault = h => h.Value == a.Handle.Value ? Native(5) : null;
        await Assert.ThrowsAsync<PgNativeException>(
            () => a.QueryAsync("SELECT 2", TestContext.Current.CancellationToken));
        Assert.True(a.IsFaulted);

        // Cleanup after fault: native slot released exactly once, pool
        // slot freed, second dispose is a no-op, B untouched.
        a.Dispose();
        Assert.Equal([a.Handle.Value], fake.Releases);
        Assert.False(pool.IsAllocated(a.Handle));
        Assert.True(pool.IsAllocated(b.Handle));
        a.Dispose();
        Assert.Single(fake.Releases);

        _ = await b.QueryAsync("SELECT 1", TestContext.Current.CancellationToken);
        Assert.Equal(b.Handle.Value, fake.Exchanges[^1].Handle);
    }

    [Fact]
    public async Task S6_C1_TransactionDisposeAfterFault_NoThrow()
    {
        var pool = new SessionPool();
        var fake = new FaultFakeTransport();
        using var a = PgSession.Create(pool, fake);

        var txn = await a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        fake.ExchangeFault = _ => Native(5, "connection closed mid-transaction");
        await Assert.ThrowsAsync<PgNativeException>(
            () => a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken));
        Assert.True(a.IsFaulted);
        Assert.True(txn.IsCompleted);

        // Cleanup rollback over the dead connection is a no-op, not a
        // second failure escaping Dispose.
        txn.Dispose();
        await txn.DisposeAsync();
    }

    [Fact]
    public async Task S6_C1_CancelledOperation_DoesNotFaultSession()
    {
        var pool = new SessionPool();
        var fake = new FaultFakeTransport();
        using var a = PgSession.Create(pool, fake);

        fake.ExchangeFault = _ => new OperationCanceledException(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken));

        // Caller cancellation is not a connection fault: the session
        // stays usable once the fault factory is disarmed.
        Assert.False(a.IsFaulted);
        fake.ExchangeFault = null;
        _ = await a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken);
        Assert.False(a.IsFaulted);
        Assert.Equal(PgTransactionState.Idle, a.TransactionState);
    }

    // #101 (S1) managed-seam regression: a pre-submission native
    // rejection (status 1, INVALID_ARGUMENT — the status the gated
    // bridge uses for unknown/released handles and invalid requests
    // before any byte is sent) must not fault the originating
    // PgSession, must not change its transaction state, and must
    // leave it usable; an unrelated session is untouched. This seam
    // covers the independent-session side only: the default-session
    // side needs a live engine, and no live gated claim is made here
    // (no live route on the S1 host; runtime #101 criteria stay
    // unverified until a live run exists).
    [Fact]
    public async Task S1_PreSubmissionRejection_PreservesSessionTransactionAndUsability()
    {
        var pool = new SessionPool();
        var fake = new FaultFakeTransport();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        var txnA = await a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Active, a.TransactionState);

        fake.ExchangeFault = h => h.Value == a.Handle.Value
            ? Native(1, "Unknown or released spawn-child session handle; rejecting before sending")
            : null;
        var ex = await Assert.ThrowsAsync<PgNativeException>(
            () => a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken));
        Assert.Equal(1, ex.Status);

        // No fault latch, no transaction-state change, no abort/reset:
        // the rejection happened before submission, so the session and
        // its transaction are exactly as before.
        Assert.False(a.IsFaulted);
        Assert.Equal(PgTransactionState.Active, a.TransactionState);
        Assert.False(txnA.IsCompleted);

        // The unrelated session was never touched and stays usable.
        Assert.False(b.IsFaulted);
        _ = await b.QueryAsync("SELECT 2", TestContext.Current.CancellationToken);

        // The originating session continues on the same transaction
        // once the rejection is gone, and commits normally.
        fake.ExchangeFault = null;
        _ = await a.QueryAsync("SELECT 3", TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Active, a.TransactionState);
        await txnA.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Idle, a.TransactionState);
        Assert.False(a.IsFaulted);
    }

    [Fact]
    public async Task S1_ReaderCopyRejection_ReleasesReservation_SessionStaysUsable()
    {
        var pool = new SessionPool();
        var fake = new FaultFakeTransport();
        using var a = PgSession.Create(pool, fake);
        using var b = PgSession.Create(pool, fake);

        // Reader rejection before submission: the reservation taken by
        // OpenReaderPacketAsync must be released, so the same session
        // can reserve again; the session is not faulted.
        fake.ReaderFault = h => h.Value == a.Handle.Value
            ? Native(1, "Unknown or released spawn-child session handle; rejecting before sending")
            : null;
        var readerEx = await Assert.ThrowsAsync<PgNativeException>(
            () => a.OpenReaderAsync("SELECT 1", TestContext.Current.CancellationToken));
        Assert.Equal(1, readerEx.Status);
        Assert.False(a.IsFaulted);

        fake.ReaderFault = null;
        var reader = await a.OpenReaderAsync("SELECT 1", TestContext.Current.CancellationToken);
        reader.Cancel();
        await reader.DisposeAsync();
        Assert.False(a.IsFaulted);

        // COPY rejection before submission: same reservation release,
        // same non-faulting outcome, and the other session is usable
        // throughout.
        fake.CopyFault = h => h.Value == a.Handle.Value
            ? Native(1, "Unknown or released spawn-child session handle; rejecting before sending")
            : null;
        var copyEx = await Assert.ThrowsAsync<PgNativeException>(
            () => a.CopyFromAsync("COPY t FROM STDIN", new MemoryStream()));
        Assert.Equal(1, copyEx.Status);
        Assert.False(a.IsFaulted);

        _ = await b.CopyFromAsync("COPY t FROM STDIN", new MemoryStream());
        Assert.False(b.IsFaulted);

        fake.CopyFault = null;
        _ = await a.CopyFromAsync("COPY t FROM STDIN", new MemoryStream());
        Assert.False(a.IsFaulted);
        Assert.Equal(PgTransactionState.Idle, a.TransactionState);
    }
}
