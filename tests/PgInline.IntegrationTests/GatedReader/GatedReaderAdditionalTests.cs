using System.Text;
using Xunit;

namespace PgInline.IntegrationTests;

/// <summary>
/// Issue #99, step S4: additional gated scenario sources for the reader
/// aspects S2 did not cover — field-level chunk reading (I99-5), reader
/// termination outcomes (I99-6: early dispose, cancellation of an
/// already-started read, server SQL error on the reader path) and
/// reader-work isolation between the default session and an independent
/// <see cref="PgInline.PgSession"/> in one lifetime (I99-7). S2 scenarios
/// (<see cref="GatedReaderCoverageTests"/>) are not repeated here; their
/// successful-read and large-result assertions stay there unchanged.
///
/// This file is a coverage-source increment only. It does not by itself
/// prove any runtime outcome of I99-1..I99-9: only a live gated run
/// (I99-8) with child-backend attribution can do that, and that run is
/// deliberately not claimed here. Field-chunk scenarios are not proof
/// that the field is never materialized internally; they prove only
/// that the chunk API delivers several ordered portions reassembling
/// to the full expected field and reaches the field-end marker.
///
/// Deliberately absent (deferred gaps, not impossibility findings):
/// I99-2 first-row timing needs an independent signal that production
/// of the full answer had not finished when the first row was issued,
/// which the order of already-received rows cannot show; I99-4 bounded
/// memory/backpressure needs retained-data and slow-consumer producer
/// observations, which result size, pauses or managed-heap measures
/// alone cannot establish (child-backend accumulation is not excluded
/// by them). No such signals are established in the accepted base, so
/// no scenario here pretends to cover I99-2 or I99-4.
///
/// Attribution (S4-A, from the first candidate): every scenario's PASS
/// requires proven gated state of the SAME Db lifetime plus the
/// dispatch invariant applicable to its call. PgInline (default
/// surface) scenarios hold a same-Db PgSession probe across the reader
/// operation: its native allocation succeeds only inside a spawn-child
/// lifetime (native/src/postgres_bridge.c gated_alloc_engine rejects
/// allocation when spawn_lifetime is not set, and spawn_lifetime is set
/// only by a gated Open), and in such a lifetime native dispatch routes
/// default-handle streams to submit_gated_stream, never to the embedded
/// submit_stream. PgSession scenarios force the session's own native
/// allocation with a query before the reader and re-query the same
/// session object after it. The backend pid asserts are ancillary; the
/// binding is the successful allocation in this lifetime before/held
/// across/after the operation under test. An embedded Db whose gate was
/// set late therefore fails the probe/allocation before any reader runs
/// (or before any PASS assertion), mocks are absent, and a skip is
/// visibly not a pass: RequireGate names the scenario and states that
/// I99-5/I99-6/I99-7 are not satisfied by skipping. Env/PID alone are
/// never the binding.
/// </summary>
[Collection("Engine")]
public sealed class GatedReaderAdditionalTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    private const string GateVariable = "PGINLINE_SPAWN_CHILD_PROTOTYPE";
    private const int MaxTransportChunkSize = 64 * 1024;

    // Field-chunk scenarios: one field of 200,000 bytes (pattern repeats
    // 12,500 times), strictly larger than one 64 KiB transport chunk and
    // than several chunks together, so a correct delivery needs at least
    // four portions. The expected bytes are built here from the pattern
    // definition only; no ordinary getter (Get/GetText) is ever called
    // for this field in these scenarios, so slicing an already-fetched
    // value cannot reassemble-pass — the portions come from the chunk
    // API itself and are compared against this independent expectation.
    private const string FieldPattern = "0123456789abcdef";
    private const int FieldPatternRepeats = 12_500;
    private static readonly byte[] ExpectedFieldBytes =
        Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(FieldPattern, FieldPatternRepeats)));
    private const string FieldSql =
        "SELECT i AS n, repeat('0123456789abcdef', 12500) AS big " +
        "FROM generate_series(1, 2) AS i";

    private const string ErrorSql =
        "SELECT i AS n, CASE WHEN i < 3 THEN i ELSE 1 / 0 END AS v " +
        "FROM generate_series(1, 10) AS i";

    private static void RequireGate(string scenario)
    {
        var gate = Environment.GetEnvironmentVariable(GateVariable);
        if (!string.Equals(gate, "1", StringComparison.Ordinal))
        {
            Assert.Skip(
                $"I99 gated reader scenario '{scenario}' SKIPPED (not a pass for I99-5/I99-6/I99-7): " +
                $"{GateVariable}=1 is required for the gated Linux child transport; " +
                "embedded/managed reader tests elsewhere do not satisfy this gated scenario.");
        }

        Assert.Equal("1", gate);
    }

    // Same-Db gated-lifetime probe for PgInline scenarios (same mechanism
    // as the accepted S2 scenarios): the probe session is opened from the
    // SAME Db, its query forces native allocation before the reader, it is
    // held across the whole reader operation, and it answers again after.
    private static void AssertSameDbGatedLifetimeSync(PgSession probe, string when)
    {
        var probePid = probe.Query("SELECT pg_backend_pid()").Get<int>(0, 0);
        Assert.True(
            probePid > 0,
            $"same-Db gated-lifetime probe ({when}): probe session backend pid must be positive, got {probePid}");
    }

    private static async Task AssertSameDbGatedLifetimeAsync(
        PgSession probe, CancellationToken token, string when)
    {
        var probePid = (await probe.QueryAsync("SELECT pg_backend_pid()", token)).Get<int>(0, 0);
        Assert.True(
            probePid > 0,
            $"same-Db gated-lifetime probe ({when}): probe session backend pid must be positive, got {probePid}");
    }

    // Server-side started-state evidence for the cancel scenarios: an
    // independent session counts backends active in pg_stat_activity
    // executing the pg_sleep query. The evidence session's own backend
    // is excluded by pid; its probe text contains the same LIKE
    // pattern, so the pid exclusion is what keeps the count honest.
    // count(*) is int8 (OID 20); the cast keeps the probe on the Int32
    // readers used everywhere in this file.
    private const string ActiveSleeperCountSql =
        "SELECT count(*)::int FROM pg_stat_activity " +
        "WHERE pid <> pg_backend_pid() AND state = 'active' AND query LIKE '%pg_sleep(10)%'";

    private static async Task AssertSleepingBackendObservedAsync(
        Func<Task<int>> countActiveSleepers, Task openTask, CancellationToken token)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!deadline.IsCancellationRequested)
        {
            Assert.False(
                openTask.IsCompleted,
                "the reader open finished before the server-side sleep was observed; " +
                "cancellation-after-start was not exercised");
            if (await countActiveSleepers() > 0)
                return;
            await Task.Delay(50, token);
        }

        Assert.Fail(
            "no backend was observed active in pg_stat_activity executing pg_sleep " +
            "within 8s of OpenReaderAsync starting; the query was not provably submitted");
    }

    // Failure-path cleanup for the cancel scenarios: a failed server-side
    // observation must never leave a live streaming reader reserved on
    // the shared engine lifetime (later scenarios would cascade). The
    // open is cancelled and drained; its outcome is ignored because the
    // test is already failing with the real error.
    private static async Task DrainOpenAsync(
        Task<PgRowReader> openTask, CancellationToken token)
    {
        try
        {
            var reader = await openTask.WaitAsync(TimeSpan.FromSeconds(15), token);
            await reader.DisposeAsync();
        }
        catch
        {
            // The open already failed (the cancellation outcome) or timed
            // out draining; nothing further can be released here.
        }
    }

    private static async Task AssertOpenCancelledAsync(
        Task<PgRowReader> openTask, CancellationToken token)
    {
        PgRowReader? reader = null;
        Exception? error = null;
        try
        {
            reader = await openTask.WaitAsync(TimeSpan.FromSeconds(15), token);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        if (reader is not null)
        {
            await reader.DisposeAsync();
            Assert.Fail(
                "the reader open completed successfully although its token was cancelled " +
                "after the server-side sleep was observed");
        }

        Assert.True(
            error is OperationCanceledException ||
            (error is PgSqlException sqlError && sqlError.SqlState == "57014"),
            $"expected cancellation (OperationCanceledException or SQLSTATE 57014) from the cancelled reader open, " +
            $"got {error?.GetType().FullName}: {error?.Message}");
    }

    // PgSession-surface binding: a query on the session itself forces its
    // native allocation (which native code grants only in a gated spawn
    // lifetime); called before the reader and again on the same session
    // object after it, so neither an embedded lifetime nor a freshly
    // restarted session can satisfy the scenario.
    private static void AssertSessionBoundSync(PgSession session, string when)
    {
        var sessionPid = session.Query("SELECT pg_backend_pid()").Get<int>(0, 0);
        Assert.True(
            sessionPid > 0,
            $"session binding ({when}): session backend pid must be positive, got {sessionPid}");
    }

    private static async Task AssertSessionBoundAsync(PgSession session, CancellationToken token, string when)
    {
        var sessionPid = (await session.QueryAsync("SELECT pg_backend_pid()", token)).Get<int>(0, 0);
        Assert.True(
            sessionPid > 0,
            $"session binding ({when}): session backend pid must be positive, got {sessionPid}");
    }

    private static void AssertFieldPortions(List<byte[]> portions, byte[] reassembled)
    {
        var minimumPortions = (ExpectedFieldBytes.Length + MaxTransportChunkSize - 1) / MaxTransportChunkSize;
        Assert.True(
            portions.Count >= minimumPortions,
            $"field must arrive in at least {minimumPortions} portions of at most {MaxTransportChunkSize} bytes, got {portions.Count}");
        Assert.All(portions, portion => Assert.True(
            portion.Length is > 0 and <= MaxTransportChunkSize,
            $"portion length {portion.Length} must be in 1..{MaxTransportChunkSize}"));
        Assert.Equal(ExpectedFieldBytes.Length, reassembled.Length);
        Assert.Equal(ExpectedFieldBytes, reassembled);
        Assert.Equal(
            ExpectedFieldBytes.AsSpan(0, portions[0].Length).ToArray(), portions[0]);
        Assert.Equal(
            ExpectedFieldBytes.AsSpan(ExpectedFieldBytes.Length - portions[^1].Length).ToArray(), portions[^1]);
    }

    private static List<byte[]> ReadWholeFieldSync(PgRowReader reader, int ordinal)
    {
        var portions = new List<byte[]>();
        byte[]? chunk;
        while ((chunk = reader.ReadFieldChunk(ordinal)) is { Length: > 0 })
            portions.Add(chunk);
        // Loop exit must be the field-end marker (empty, non-null), never
        // a null portion (SQL NULL) and never an absent end: a truncated
        // field that simply stops cannot pass this assert.
        Assert.NotNull(chunk);
        Assert.Empty(chunk!);
        return portions;
    }

    private static async Task<List<byte[]>> ReadWholeFieldAsync(
        PgRowReader reader, int ordinal, CancellationToken token)
    {
        var portions = new List<byte[]>();
        byte[]? chunk;
        while ((chunk = await reader.ReadFieldChunkAsync(ordinal, token)) is { Length: > 0 })
            portions.Add(chunk);
        Assert.NotNull(chunk);
        Assert.Empty(chunk!);
        return portions;
    }

    private static byte[] ConcatPortions(List<byte[]> portions)
    {
        using var stream = new MemoryStream();
        foreach (var portion in portions)
            stream.Write(portion);
        return stream.ToArray();
    }

    private static async Task<List<int>> ReadAllIdsAsync(PgRowReader reader, CancellationToken token)
    {
        var ids = new List<int>();
        while (await reader.ReadAsync(token))
            ids.Add(reader.Get<int>(0));
        return ids;
    }

    private static List<int> ReadAllIdsSync(PgRowReader reader)
    {
        var ids = new List<int>();
        while (reader.Read())
            ids.Add(reader.Get<int>(0));
        return ids;
    }

    private static void AssertSequentialPrefix(List<int> seen, string phase)
    {
        for (var i = 0; i < seen.Count; ++i)
            Assert.Equal(i + 1, seen[i]);
        Assert.True(seen.Count <= 2, $"{phase}: at most the two pre-error rows may precede the server error, got {seen.Count}");
    }

    // ---- S4-F (I99-5): field portions over the gated path ----

    [Fact]
    public void PgInlineSyncReader_Gated_FieldChunksReassemble_I99_5()
    {
        RequireGate(nameof(PgInlineSyncReader_Gated_FieldChunksReassemble_I99_5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        using var gatedLifetimeProbe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(gatedLifetimeProbe, "before PgInline sync field-chunk reader");

        {
            using var reader = Db.OpenReader(FieldSql, new PgCommandOptions(timeout.Token));
            Assert.Equal(2, reader.FieldCount);
            Assert.Equal(1, reader.GetOrdinal("big"));

            // Row 1: field 1 read only through the chunk API.
            var rowOne = ReadWholeFieldSync(reader, 1);
            AssertFieldPortions(rowOne, ConcatPortions(rowOne));

            // Same ordinal after the end marker advances to row 2; its
            // portions must again reassemble to the full field, proving
            // no mixing of the previous row's remainder into this row.
            var rowTwo = ReadWholeFieldSync(reader, 1);
            AssertFieldPortions(rowTwo, ConcatPortions(rowTwo));

            Assert.Throws<InvalidOperationException>(() => reader.ReadFieldChunk(1));
            Assert.False(reader.Read());
            Assert.Equal("SELECT 2", reader.CommandTag);
        }

        AssertSameDbGatedLifetimeSync(gatedLifetimeProbe, "after PgInline sync field-chunk reader");
    }

    [Fact]
    public async Task PgInlineAsyncReader_Gated_FieldChunksReassemble_I99_5()
    {
        RequireGate(nameof(PgInlineAsyncReader_Gated_FieldChunksReassemble_I99_5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;

        await using var gatedLifetimeProbe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(gatedLifetimeProbe, token, "before PgInline async field-chunk reader");

        {
            await using var reader = await Db.OpenReaderAsync(FieldSql, token);
            Assert.Equal(2, reader.FieldCount);
            Assert.Equal(1, reader.GetOrdinal("big"));

            var rowOne = await ReadWholeFieldAsync(reader, 1, token);
            AssertFieldPortions(rowOne, ConcatPortions(rowOne));

            var rowTwo = await ReadWholeFieldAsync(reader, 1, token);
            AssertFieldPortions(rowTwo, ConcatPortions(rowTwo));

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => reader.ReadFieldChunkAsync(1, token));
            Assert.False(await reader.ReadAsync(token));
            Assert.Equal("SELECT 2", reader.CommandTag);
        }

        await AssertSameDbGatedLifetimeAsync(gatedLifetimeProbe, token, "after PgInline async field-chunk reader");
    }

    [Fact]
    public void PgSessionSyncReader_Gated_FieldChunksReassemble_I99_5()
    {
        RequireGate(nameof(PgSessionSyncReader_Gated_FieldChunksReassemble_I99_5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        using var session = Db.OpenSession();
        AssertSessionBoundSync(session, "before PgSession sync field-chunk reader");

        using (var reader = session.OpenReader(FieldSql, new PgCommandOptions(timeout.Token)))
        {
            Assert.Equal(2, reader.FieldCount);
            Assert.Equal(1, reader.GetOrdinal("big"));

            var rowOne = ReadWholeFieldSync(reader, 1);
            AssertFieldPortions(rowOne, ConcatPortions(rowOne));

            var rowTwo = ReadWholeFieldSync(reader, 1);
            AssertFieldPortions(rowTwo, ConcatPortions(rowTwo));

            Assert.Throws<InvalidOperationException>(() => reader.ReadFieldChunk(1));
            Assert.False(reader.Read());
            Assert.Equal("SELECT 2", reader.CommandTag);
        }

        AssertSessionBoundSync(session, "after PgSession sync field-chunk reader");
        Assert.Equal(1, session.Query("SELECT 1").Get<int>(0, 0));
    }

    [Fact]
    public async Task PgSessionAsyncReader_Gated_FieldChunksReassemble_I99_5()
    {
        RequireGate(nameof(PgSessionAsyncReader_Gated_FieldChunksReassemble_I99_5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;

        await using var session = Db.OpenSession();
        await AssertSessionBoundAsync(session, token, "before PgSession async field-chunk reader");

        {
            await using var reader = await session.OpenReaderAsync(FieldSql, token);
            Assert.Equal(2, reader.FieldCount);
            Assert.Equal(1, reader.GetOrdinal("big"));

            var rowOne = await ReadWholeFieldAsync(reader, 1, token);
            AssertFieldPortions(rowOne, ConcatPortions(rowOne));

            var rowTwo = await ReadWholeFieldAsync(reader, 1, token);
            AssertFieldPortions(rowTwo, ConcatPortions(rowTwo));

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => reader.ReadFieldChunkAsync(1, token));
            Assert.False(await reader.ReadAsync(token));
            Assert.Equal("SELECT 2", reader.CommandTag);
        }

        await AssertSessionBoundAsync(session, token, "after PgSession async field-chunk reader");
        Assert.Equal(1, (await session.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
    }

    // ---- S4-R (I99-6): disposal before exhaustion ----

    [Fact]
    public async Task PgInlineAsyncReader_Gated_EarlyDisposeKeepsSessionUsable_I99_6()
    {
        RequireGate(nameof(PgInlineAsyncReader_Gated_EarlyDisposeKeepsSessionUsable_I99_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;

        await using var gatedLifetimeProbe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(gatedLifetimeProbe, token, "before PgInline async early-dispose reader");

        {
            await using var reader = await Db.OpenReaderAsync(
                "SELECT i AS n FROM generate_series(1, 1000) AS i", token);
            for (var expected = 1; expected <= 3; ++expected)
            {
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(expected, reader.Get<int>(0));
            }

            // Dispose at row 3 of 1000: the reader is deliberately not
            // exhausted. Early disposal must drain and release the
            // reservation on this same Db/session, not restart anything.
            await reader.DisposeAsync();
        }

        await AssertSameDbGatedLifetimeAsync(gatedLifetimeProbe, token, "after PgInline async early-dispose reader");
        Assert.Equal(7, (await Db.QueryAsync("SELECT 7", token)).Get<int>(0, 0));
        Assert.Equal(PgTransactionState.Idle, Db.TransactionState);
    }

    [Fact]
    public void PgSessionSyncReader_Gated_EarlyDisposeKeepsSessionUsable_I99_6()
    {
        RequireGate(nameof(PgSessionSyncReader_Gated_EarlyDisposeKeepsSessionUsable_I99_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        using var session = Db.OpenSession();
        AssertSessionBoundSync(session, "before PgSession sync early-dispose reader");

        using (var reader = session.OpenReader(
                   "SELECT i AS n FROM generate_series(1, 1000) AS i", new PgCommandOptions(timeout.Token)))
        {
            Assert.True(reader.Read());
            Assert.Equal(1, reader.Get<int>(0));
            Assert.True(reader.Read());
            Assert.Equal(2, reader.Get<int>(0));
            reader.Dispose();
        }

        AssertSessionBoundSync(session, "after PgSession sync early-dispose reader");
        Assert.Equal(1, session.Query("SELECT 1").Get<int>(0, 0));
        Assert.Equal(PgTransactionState.Idle, session.TransactionState);

        // The reservation was released on the same session object: a new
        // reader on it works immediately (no hidden restart, no new Db).
        using var secondReader = session.OpenReader(
            "SELECT i AS n FROM generate_series(1, 3) AS i", new PgCommandOptions(timeout.Token));
        Assert.True(secondReader.Read());
        Assert.Equal(1, secondReader.Get<int>(0));
    }

    // ---- S4-R (I99-6): cancellation of an already-started read ----
    // On the gated child transport the whole response is buffered before
    // Initialize can return a reader (the #99 gap itself), so there is
    // no returned reader with an in-flight ReadAsync to cancel:
    // OpenReaderAsync stays in flight until the first result arrives.
    // The started state is therefore proven server-side instead of by
    // client timing: while OpenReaderAsync is pending, an independent
    // session must observe a backend active in pg_stat_activity
    // executing the pg_sleep query (the #98 snapshot pattern).
    // Cancelling the operation token only after that observation cannot
    // be a cancel-before-submit or a synthetic throw dressed as
    // cancellation; the surfaced failure must be the cancellation
    // outcome (OperationCanceledException or SQLSTATE 57014) and the
    // same session must then recover.

    [Fact]
    public async Task PgInlineAsyncReader_Gated_CancelStartedReadThenSessionRecovers_I99_6()
    {
        RequireGate(nameof(PgInlineAsyncReader_Gated_CancelStartedReadThenSessionRecovers_I99_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;

        await using var gatedLifetimeProbe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(gatedLifetimeProbe, token, "before PgInline async cancel-started reader");

        {
            using var operation = new CancellationTokenSource();
            var openTask = Db.OpenReaderAsync("SELECT pg_sleep(10)", operation.Token);
            try
            {
                await AssertSleepingBackendObservedAsync(
                    async () => (await gatedLifetimeProbe.QueryAsync(ActiveSleeperCountSql, token)).Get<int>(0, 0),
                    openTask, token);
                Assert.False(
                    openTask.IsCompleted,
                    "the reader open must still be in flight (started, server still sleeping) when it is cancelled");

                operation.Cancel();

                await AssertOpenCancelledAsync(openTask, token);
            }
            catch
            {
                operation.Cancel();
                await DrainOpenAsync(openTask, token);
                throw;
            }
        }

        await AssertSameDbGatedLifetimeAsync(gatedLifetimeProbe, token, "after PgInline async cancel-started reader");
        Assert.Equal(1, (await Db.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
        Assert.Equal(PgTransactionState.Idle, Db.TransactionState);
    }

    [Fact]
    public async Task PgSessionAsyncReader_Gated_CancelStartedReadThenSessionRecovers_I99_6()
    {
        RequireGate(nameof(PgSessionAsyncReader_Gated_CancelStartedReadThenSessionRecovers_I99_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;

        await using var session = Db.OpenSession();
        await AssertSessionBoundAsync(session, token, "before PgSession async cancel-started reader");

        // Evidence must come from an independent PgSession: a default-
        // session query queues on the FIFO dispatcher behind the stream
        // producer job and cannot observe the backend while it sleeps
        // (the #98 overlap pattern works session-to-session).
        await using var evidence = Db.OpenSession();

        {
            using var operation = new CancellationTokenSource();
            var openTask = session.OpenReaderAsync("SELECT pg_sleep(10)", operation.Token);
            try
            {
                await AssertSleepingBackendObservedAsync(
                    async () => (await evidence.QueryAsync(ActiveSleeperCountSql, token)).Get<int>(0, 0),
                    openTask, token);
                Assert.False(
                    openTask.IsCompleted,
                    "the reader open must still be in flight (started, server still sleeping) when it is cancelled");

                operation.Cancel();

                await AssertOpenCancelledAsync(openTask, token);
            }
            catch
            {
                operation.Cancel();
                await DrainOpenAsync(openTask, token);
                throw;
            }
        }

        await AssertSessionBoundAsync(session, token, "after PgSession async cancel-started reader");
        Assert.Equal(1, (await session.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
        Assert.Equal(PgTransactionState.Idle, session.TransactionState);
        Assert.Equal(42, (await Db.QueryAsync("SELECT 42", token)).Get<int>(0, 0));
    }

    // ---- S4-R (I99-6): server SQL error on the reader path ----
    // The error (division by zero, SQLSTATE 22012) is produced by the
    // server during execution/delivery of the reader query. Whether it
    // surfaces while opening the reader or at the third row, only the
    // sequential pre-error prefix (at most rows 1-2) may have been
    // delivered, the surfaced exception must be the server's
    // PgSqlException with its exact SQLSTATE (not cancellation, not a
    // synthetic exception), and the same session must then serve the
    // next operation in autocommit.

    [Fact]
    public void PgInlineSyncReader_Gated_ServerErrorOnReaderPathThenSessionRecovers_I99_6()
    {
        RequireGate(nameof(PgInlineSyncReader_Gated_ServerErrorOnReaderPathThenSessionRecovers_I99_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        using var gatedLifetimeProbe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(gatedLifetimeProbe, "before PgInline sync server-error reader");

        var seen = new List<int>();
        PgSqlException? error = null;
        try
        {
            using var reader = Db.OpenReader(ErrorSql, new PgCommandOptions(timeout.Token));
            while (reader.Read())
                seen.Add(reader.Get<int>(0));
            Assert.Fail("the reader query must surface the server division-by-zero error, not complete");
        }
        catch (PgSqlException ex)
        {
            error = ex;
        }

        Assert.NotNull(error);
        Assert.Equal("22012", error!.SqlState);
        AssertSequentialPrefix(seen, "PgInline sync server-error reader");

        AssertSameDbGatedLifetimeSync(gatedLifetimeProbe, "after PgInline sync server-error reader");
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
        Assert.Equal(PgTransactionState.Idle, Db.TransactionState);
    }

    [Fact]
    public async Task PgSessionAsyncReader_Gated_ServerErrorOnReaderPathThenSessionRecovers_I99_6()
    {
        RequireGate(nameof(PgSessionAsyncReader_Gated_ServerErrorOnReaderPathThenSessionRecovers_I99_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;

        await using var session = Db.OpenSession();
        await AssertSessionBoundAsync(session, token, "before PgSession async server-error reader");

        var seen = new List<int>();
        PgSqlException? error = null;
        try
        {
            await using var reader = await session.OpenReaderAsync(ErrorSql, token);
            while (await reader.ReadAsync(token))
                seen.Add(reader.Get<int>(0));
            Assert.Fail("the reader query must surface the server division-by-zero error, not complete");
        }
        catch (PgSqlException ex)
        {
            error = ex;
        }

        Assert.NotNull(error);
        Assert.Equal("22012", error!.SqlState);
        AssertSequentialPrefix(seen, "PgSession async server-error reader");

        await AssertSessionBoundAsync(session, token, "after PgSession async server-error reader");
        Assert.Equal(1, (await session.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
        Assert.Equal(PgTransactionState.Idle, session.TransactionState);
        Assert.Equal(42, (await Db.QueryAsync("SELECT 42", token)).Get<int>(0, 0));
    }

    // ---- S4-I (I99-7): reader-work isolation in one lifetime ----
    // One Db, one lifetime: the default session and one independent
    // PgSession each hold a transaction with a distinct uncommitted
    // marker (default: id 1, session: id 2; id 100 is committed). Reader
    // operations are consumed one at a time (streaming producers share
    // the engine dispatcher, so two simultaneously active readers are
    // not interleaved), but sessions, transactions and reader outcomes
    // interleave between them. Wrong-session routing would swap the
    // visible marker sets; error or disposal carryover would reset the
    // neighbour transaction or its managed state — the interleaved
    // Active/Idle and marker-set asserts after every step catch both.
    // The session doubles as the same-Db gated-lifetime probe for the
    // default-surface readers (allocated before, held across, queried
    // after each default reader), and its own allocation binds its
    // readers. Two engines are never used.

    [Fact]
    public async Task DefaultAndSessionReaders_Gated_IsolatedTransactionsOneLifetime_I99_7()
    {
        RequireGate(nameof(DefaultAndSessionReaders_Gated_IsolatedTransactionsOneLifetime_I99_7));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var table = Fixture.NewTable("s4iso");
        var idsSql = $"SELECT id FROM {table} ORDER BY id";

        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY)");
        Db.Execute($"INSERT INTO {table} VALUES (100)");

        await using var session = Db.OpenSession();
        await AssertSessionBoundAsync(session, token, "before isolated default+session reader work");

        await using var defaultTx = await Db.BeginTransactionAsync(
            PgIsolationLevel.RepeatableRead, cancellationToken: token);
        await defaultTx.ExecuteAsync($"INSERT INTO {table} VALUES (1)", new PgCommandOptions(token));
        var sessionTx = await session.BeginTransactionAsync(
            PgIsolationLevel.ReadCommitted, cancellationToken: token);
        await sessionTx.ExecuteAsync($"INSERT INTO {table} VALUES (2)", new PgCommandOptions(token));
        Assert.Equal(PgTransactionState.Active, Db.TransactionState);
        Assert.Equal(PgTransactionState.Active, session.TransactionState);

        // Default-session reader inside its transaction: sees committed
        // 100 plus its own marker 1, never the session's uncommitted 2.
        {
            await using var reader = await defaultTx.OpenReaderAsync(idsSql, new PgCommandOptions(token));
            Assert.Equal(new[] { 1, 100 }, await ReadAllIdsAsync(reader, token));
        }
        Assert.Equal(PgTransactionState.Active, Db.TransactionState);
        Assert.Equal(PgTransactionState.Active, session.TransactionState);
        await AssertSessionBoundAsync(session, token, "after default reader, session probe still answers");

        // Session reader inside its transaction: sees 100 plus its own
        // marker 2, never the default's uncommitted 1. Read one row,
        // then dispose early: the drain must preserve BOTH transactions.
        {
            await using var reader = await session.OpenReaderAsync(idsSql, token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(2, reader.Get<int>(0));
            await reader.DisposeAsync();
        }
        Assert.Equal(PgTransactionState.Active, Db.TransactionState);
        Assert.Equal(PgTransactionState.Active, session.TransactionState);
        Assert.Equal(2L, (await sessionTx.QueryAsync(
            $"SELECT count(*) FROM {table}", new PgCommandOptions(token))).Get<long>(0, 0));
        Assert.Equal(102L, (await sessionTx.QueryAsync(
            $"SELECT COALESCE(sum(id), 0) FROM {table}", new PgCommandOptions(token))).Get<long>(0, 0));

        // Server error on the session's reader path inside its
        // transaction: the session transaction aborts (Failed) and the
        // reader surfaces the exact server SQLSTATE, while the default
        // transaction stays Active with its marker intact (no error
        // carryover to the neighbour).
        var seen = new List<int>();
        PgSqlException? error = null;
        try
        {
            await using var reader = await session.OpenReaderAsync(ErrorSql, token);
            while (await reader.ReadAsync(token))
                seen.Add(reader.Get<int>(0));
            Assert.Fail("the session reader query must surface the server division-by-zero error");
        }
        catch (PgSqlException ex)
        {
            error = ex;
        }
        Assert.NotNull(error);
        Assert.Equal("22012", error!.SqlState);
        AssertSequentialPrefix(seen, "session error reader inside its transaction");
        Assert.Equal(PgTransactionState.Failed, session.TransactionState);
        Assert.Equal(PgTransactionState.Active, Db.TransactionState);

        // Rolling back the session transaction discards only marker 2;
        // the default transaction is still untouched.
        await sessionTx.RollbackAsync(token);
        Assert.Equal(PgTransactionState.Idle, session.TransactionState);
        Assert.Equal(PgTransactionState.Active, Db.TransactionState);
        Assert.Equal(1L, (await session.QueryAsync($"SELECT count(*) FROM {table}", token)).Get<long>(0, 0));

        // Default reader again (repeatable-read snapshot): still exactly
        // its own marker plus the committed row.
        {
            await using var reader = await defaultTx.OpenReaderAsync(idsSql, new PgCommandOptions(token));
            Assert.Equal(new[] { 1, 100 }, await ReadAllIdsAsync(reader, token));
        }
        await AssertSessionBoundAsync(session, token, "after second default reader, session probe still answers");

        await defaultTx.CommitAsync(token);
        Assert.Equal(PgTransactionState.Idle, Db.TransactionState);
        Assert.Equal(2L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
        Assert.Equal(101L, Db.Scalar<long>($"SELECT COALESCE(sum(id), 0) FROM {table}"));
        Assert.Equal(2L, (await session.QueryAsync($"SELECT count(*) FROM {table}", token)).Get<long>(0, 0));
    }

    [Fact]
    public void DefaultAndSessionReaders_Gated_SyncIsolationOneLifetime_I99_7()
    {
        RequireGate(nameof(DefaultAndSessionReaders_Gated_SyncIsolationOneLifetime_I99_7));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var options = new PgCommandOptions(timeout.Token);
        var table = Fixture.NewTable("s4iso");
        var idsSql = $"SELECT id FROM {table} ORDER BY id";

        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY)");
        Db.Execute($"INSERT INTO {table} VALUES (100)");

        using var session = Db.OpenSession();
        AssertSessionBoundSync(session, "before sync isolated default+session reader work");

        using var defaultTx = Db.BeginTransaction();
        defaultTx.Execute($"INSERT INTO {table} VALUES (1)");
        var sessionTx = session.BeginTransaction();
        sessionTx.Execute($"INSERT INTO {table} VALUES (2)");
        Assert.Equal(PgTransactionState.Active, Db.TransactionState);
        Assert.Equal(PgTransactionState.Active, session.TransactionState);

        // Session reader first: sees 100 + its own marker 2 only.
        using (var reader = session.OpenReader(idsSql, options))
            Assert.Equal(new[] { 2, 100 }, ReadAllIdsSync(reader));
        Assert.Equal(PgTransactionState.Active, Db.TransactionState);
        Assert.Equal(PgTransactionState.Active, session.TransactionState);

        // Default reader, disposed after its first row: sees its own
        // marker 1 first (ORDER BY id); early disposal must not reset
        // either transaction.
        using (var reader = defaultTx.OpenReader(idsSql, options))
        {
            Assert.True(reader.Read());
            Assert.Equal(1, reader.Get<int>(0));
            reader.Dispose();
        }
        Assert.Equal(PgTransactionState.Active, Db.TransactionState);
        Assert.Equal(PgTransactionState.Active, session.TransactionState);
        AssertSessionBoundSync(session, "after sync default reader, session probe still answers");

        // Committing the session transaction publishes only marker 2:
        // the session sees {2, 100} in autocommit, while the default
        // READ COMMITTED transaction's next statement sees all three
        // rows (its own 1 still uncommitted) and stays Active.
        sessionTx.Commit();
        Assert.Equal(PgTransactionState.Idle, session.TransactionState);
        Assert.Equal(PgTransactionState.Active, Db.TransactionState);
        Assert.Equal(2L, session.Query($"SELECT count(*) FROM {table}").Get<long>(0, 0));
        Assert.Equal(102L, session.Query($"SELECT COALESCE(sum(id), 0) FROM {table}").Get<long>(0, 0));
        Assert.Equal(3L, defaultTx.Query($"SELECT count(*) FROM {table}").Get<long>(0, 0));
        Assert.Equal(103L, defaultTx.Query($"SELECT COALESCE(sum(id), 0) FROM {table}").Get<long>(0, 0));

        defaultTx.Commit();
        Assert.Equal(PgTransactionState.Idle, Db.TransactionState);
        Assert.Equal(3L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
        Assert.Equal(3L, session.Query($"SELECT count(*) FROM {table}").Get<long>(0, 0));
    }
}
