using System.Text;
using Xunit;

namespace PgInline.IntegrationTests;

/// <summary>
/// Issue #99, step S2-COV: source coverage for streaming readers over the
/// gated Linux child transport (<c>PGINLINE_SPAWN_CHILD_PROTOTYPE=1</c>),
/// on the real <see cref="PgInline.PgInline"/> default surface and on a real
/// independently opened <see cref="PgInline.PgSession"/>, in both sync and
/// async reader modes (the I99-1 source scenarios), including full delivery
/// of one single result strictly above 16 MiB in each of the four
/// surface/mode combinations (the I99-3 source scenarios).
///
/// This file is a coverage-source increment only. It does not by itself
/// prove any runtime outcome of I99-1..I99-9: only a live gated run
/// (I99-8) with child-backend attribution can do that, and that run is
/// deliberately not claimed here.
///
/// Gate handling follows the existing gated tests on this codebase
/// (<see cref="PgSessionBaselineTimelineTests"/>): when the child-prototype
/// gate is not exactly "1", <see cref="RequireGate"/> reports the test as
/// skipped with a reason naming the I99 scenario. A skip is visibly NOT a
/// pass: the test name still carries its gated surface/mode, the skip
/// reason states that I99-1/I99-3 are not satisfied by skipping, and no
/// embedded or managed reader test elsewhere can be counted for these
/// scenarios. When the gate is "1", <see cref="RequireGate"/> asserts the
/// gate value in-scenario before any reader runs, and the PgSession
/// scenarios additionally require a live backend pid from the opened
/// session itself. There are no mock transports in this file: every
/// scenario drives the real engine through the real reader APIs of the
/// surface named in its test name, so an embedded fallback, a mock, a
/// truncated result, or a skip cannot be mistaken for the gated success
/// these scenarios assert on a gated run. Truncation at the old 16 MiB
/// aggregate boundary would fail the exact row-count, exact payload-byte
/// and exact payload-content assertions in the over-16-MiB scenarios.
///
/// Corrective n=2/3 (key S2-COV-backend-discrimination): the env-only
/// gate check above cannot by itself bind a default-surface reader to
/// the child backend, because the fixture lifetime is opened before any
/// test runs and an embedded lifetime opened before the gate was set
/// would still pass it. Each PgInline scenario therefore also requires a
/// same-Db gated-lifetime probe: a PgSession opened from the same Db
/// must allocate natively and answer before the reader runs, stay open
/// across the whole reader operation, and answer again afterwards (see
/// AssertSameDbGatedLifetimeSync/Async). Native session allocation for a
/// nonzero handle succeeds only inside a spawn-child lifetime, and in
/// such a lifetime the native dispatch routes default-handle streams to
/// the gated stream path, never to the embedded one — so a passing
/// PgInline scenario cannot have been served embedded, while an
/// embedded lifetime fails the probe before the reader opens.
///
/// Deliberately absent here (still unverified, live-only aspects):
/// incremental first-row timing (I99-2), bounded memory/backpressure
/// (I99-4), gated field-level chunk reading (I99-5), gated early
/// dispose/cancel/error recovery of readers (I99-6), gated reader session
/// isolation under interruption (I99-7), the live run itself (I99-8) and
/// child-backend attribution (I99-9).
/// </summary>
[Collection("Engine")]
public sealed class GatedReaderCoverageTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    private const string GateVariable = "PGINLINE_SPAWN_CHILD_PROTOTYPE";
    private const long SixteenMiB = 16_777_216;

    private const string SmallSql =
        "SELECT i AS n, ('v' || i::text) AS label, (i * 10) AS scaled " +
        "FROM generate_series(1, 50) AS i";

    // One result, one reader operation: 20,000 rows x 1,024 payload bytes
    // = 20,480,000 payload bytes, strictly above 16,777,216 on the payload
    // field alone (the integer field is not counted towards the total).
    private const int LargeRowCount = 20_000;
    private const int LargePayloadBytesPerRow = 1024;
    private const long LargeExpectedPayloadBytes =
        (long)LargeRowCount * LargePayloadBytesPerRow;
    private const string LargeSql =
        "SELECT i AS n, repeat('0123456789abcdef', 64) AS payload " +
        "FROM generate_series(1, 20000) AS i";

    private static readonly string LargeExpectedPayload =
        string.Concat(Enumerable.Repeat("0123456789abcdef", 64));

    private static void RequireGate(string scenario)
    {
        var gate = Environment.GetEnvironmentVariable(GateVariable);
        if (!string.Equals(gate, "1", StringComparison.Ordinal))
        {
            Assert.Skip(
                $"I99 gated reader scenario '{scenario}' SKIPPED (not a pass for I99-1/I99-3): " +
                $"{GateVariable}=1 is required for the gated Linux child transport; " +
                "embedded/managed reader tests elsewhere do not satisfy this gated scenario.");
        }

        // Reached only on a gated run: the gate asserted here is the same
        // gate the product checks before any session native call.
        Assert.Equal("1", gate);
    }

    // Same-Db gated-lifetime probe for the PgInline (default-surface)
    // scenarios. The probe session must be opened from the SAME Db whose
    // reader is under test (callers pass Db.OpenSession()) and held open
    // across the reader operation. Executing a query on it forces its
    // lazy native allocation: managed code rejects nonzero-handle
    // operations before any native call when the gate env is off, and
    // native code allocates a nonzero session handle only inside an
    // active spawn-child lifetime (it rejects the allocation outright
    // when the lifetime is not gated). The allocation therefore
    // succeeds only if THIS Db's lifetime was opened gated — a lifetime
    // opened embedded (gate off at Engine.Open) fails here even if the
    // env var was set to "1" afterwards. While such a gated lifetime is
    // active, native dispatch sends every stream, including
    // default-handle PgInline readers, through the gated stream path
    // and never the embedded one. The pid assert is ancillary (any live
    // backend has a pid); the binding is the successful allocation +
    // query on this session in this lifetime, before and after the
    // reader under test.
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

    private void AssertSmallReaderShape(PgRowReader reader)
    {
        Assert.Equal(3, reader.FieldCount);
        Assert.Equal(0, reader.GetOrdinal("n"));
        Assert.Equal(1, reader.GetOrdinal("label"));
        Assert.Equal(2, reader.GetOrdinal("scaled"));
    }

    private void AssertLargeReaderShape(PgRowReader reader)
    {
        Assert.Equal(2, reader.FieldCount);
        Assert.Equal(0, reader.GetOrdinal("n"));
        Assert.Equal(1, reader.GetOrdinal("payload"));
    }

    private static void AssertSmallTotals(int count, long sumN, long sumScaled, PgRowReader reader)
    {
        Assert.Equal(50, count);
        Assert.Equal(1275, sumN);
        Assert.Equal(12750, sumScaled);
        Assert.Equal("SELECT 50", reader.CommandTag);
    }

    private static void AssertLargeTotals(
        int count, long sumN, long totalPayloadBytes, PgRowReader reader)
    {
        Assert.Equal(LargeRowCount, count);
        Assert.Equal(200_010_000L, sumN);
        Assert.Equal(LargeExpectedPayloadBytes, totalPayloadBytes);
        Assert.True(
            totalPayloadBytes > SixteenMiB,
            $"single-result payload {totalPayloadBytes} bytes must strictly exceed {SixteenMiB}");
        Assert.Equal("SELECT 20000", reader.CommandTag);
    }

    [Fact]
    public void PgInlineSyncReader_Gated_DeliversCorrectRows_I99_1()
    {
        RequireGate(nameof(PgInlineSyncReader_Gated_DeliversCorrectRows_I99_1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        // Held across the reader below: proves (before and after) that
        // THIS Db's lifetime is gated, so the dispatch invariant routes
        // this Db.OpenReader to the child backend, never embedded.
        using var gatedLifetimeProbe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(gatedLifetimeProbe, "before PgInline sync reader");

        {
            using var reader = Db.OpenReader(SmallSql, new PgCommandOptions(timeout.Token));
            AssertSmallReaderShape(reader);

            var count = 0;
            long sumN = 0;
            long sumScaled = 0;
            while (reader.Read())
            {
                ++count;
                var n = reader.Get<int>(0);
                Assert.Equal(count, n);
                Assert.Equal($"v{n}", reader.Get<string>(1));
                Assert.Equal(n * 10, reader.Get<int>(2));
                sumN += n;
                sumScaled += n * 10;
            }

            AssertSmallTotals(count, sumN, sumScaled, reader);
            Assert.False(reader.NextResult());
        }

        AssertSameDbGatedLifetimeSync(gatedLifetimeProbe, "after PgInline sync reader");
    }

    [Fact]
    public async Task PgInlineAsyncReader_Gated_DeliversCorrectRows_I99_1()
    {
        RequireGate(nameof(PgInlineAsyncReader_Gated_DeliversCorrectRows_I99_1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;

        await using var gatedLifetimeProbe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(gatedLifetimeProbe, token, "before PgInline async reader");

        {
            await using var reader = await Db.OpenReaderAsync(SmallSql, token);
            AssertSmallReaderShape(reader);

            var count = 0;
            long sumN = 0;
            long sumScaled = 0;
            while (await reader.ReadAsync(token))
            {
                ++count;
                var n = reader.Get<int>(0);
                Assert.Equal(count, n);
                Assert.Equal($"v{n}", reader.Get<string>(1));
                Assert.Equal(n * 10, reader.Get<int>(2));
                sumN += n;
                sumScaled += n * 10;
            }

            AssertSmallTotals(count, sumN, sumScaled, reader);
            Assert.False(await reader.NextResultAsync(token));
        }

        await AssertSameDbGatedLifetimeAsync(gatedLifetimeProbe, token, "after PgInline async reader");
    }

    [Fact]
    public void PgSessionSyncReader_Gated_DeliversCorrectRows_I99_1()
    {
        RequireGate(nameof(PgSessionSyncReader_Gated_DeliversCorrectRows_I99_1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        // A real independent session, actually opened and used before the
        // reader: without the gate the product rejects session operations
        // before any native call instead of falling back, and this pid
        // assertion pins the session's own backend on a gated run.
        using var session = Db.OpenSession();
        var sessionPid = session.Query("SELECT pg_backend_pid()").Get<int>(0, 0);
        Assert.True(sessionPid > 0, $"independent session backend pid must be positive, got {sessionPid}");

        using var reader = session.OpenReader(SmallSql, new PgCommandOptions(timeout.Token));
        AssertSmallReaderShape(reader);

        var count = 0;
        long sumN = 0;
        long sumScaled = 0;
        while (reader.Read())
        {
            ++count;
            var n = reader.Get<int>(0);
            Assert.Equal(count, n);
            Assert.Equal($"v{n}", reader.Get<string>(1));
            Assert.Equal(n * 10, reader.Get<int>(2));
            sumN += n;
            sumScaled += n * 10;
        }

        AssertSmallTotals(count, sumN, sumScaled, reader);
        Assert.False(reader.NextResult());

        // The session that owned the reader stays usable afterwards.
        Assert.Equal(1, session.Query("SELECT 1").Get<int>(0, 0));
    }

    [Fact]
    public async Task PgSessionAsyncReader_Gated_DeliversCorrectRows_I99_1()
    {
        RequireGate(nameof(PgSessionAsyncReader_Gated_DeliversCorrectRows_I99_1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;

        await using var session = Db.OpenSession();
        var sessionPid = (await session.QueryAsync("SELECT pg_backend_pid()", token)).Get<int>(0, 0);
        Assert.True(sessionPid > 0, $"independent session backend pid must be positive, got {sessionPid}");

        await using var reader = await session.OpenReaderAsync(SmallSql, token);
        AssertSmallReaderShape(reader);

        var count = 0;
        long sumN = 0;
        long sumScaled = 0;
        while (await reader.ReadAsync(token))
        {
            ++count;
            var n = reader.Get<int>(0);
            Assert.Equal(count, n);
            Assert.Equal($"v{n}", reader.Get<string>(1));
            Assert.Equal(n * 10, reader.Get<int>(2));
            sumN += n;
            sumScaled += n * 10;
        }

        AssertSmallTotals(count, sumN, sumScaled, reader);
        Assert.False(await reader.NextResultAsync(token));

        Assert.Equal(1, (await session.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
    }

    [Fact]
    public void PgInlineSyncReader_Gated_DeliversSingleResultOver16MiB_I99_3()
    {
        RequireGate(nameof(PgInlineSyncReader_Gated_DeliversSingleResultOver16MiB_I99_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        using var gatedLifetimeProbe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(gatedLifetimeProbe, "before PgInline sync large reader");

        {
            using var reader = Db.OpenReader(LargeSql, new PgCommandOptions(timeout.Token));
            AssertLargeReaderShape(reader);

            var count = 0;
            long sumN = 0;
            long totalPayloadBytes = 0;
            while (reader.Read())
            {
                ++count;
                var n = reader.Get<int>(0);
                var payload = reader.Get<string>(1);
                Assert.Equal(count, n);
                Assert.Equal(LargeExpectedPayload, payload);
                sumN += n;
                totalPayloadBytes += Encoding.UTF8.GetByteCount(payload);
            }

            AssertLargeTotals(count, sumN, totalPayloadBytes, reader);
            Assert.False(reader.NextResult());
        }

        AssertSameDbGatedLifetimeSync(gatedLifetimeProbe, "after PgInline sync large reader");
    }

    [Fact]
    public async Task PgInlineAsyncReader_Gated_DeliversSingleResultOver16MiB_I99_3()
    {
        RequireGate(nameof(PgInlineAsyncReader_Gated_DeliversSingleResultOver16MiB_I99_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;

        await using var gatedLifetimeProbe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(gatedLifetimeProbe, token, "before PgInline async large reader");

        {
            await using var reader = await Db.OpenReaderAsync(LargeSql, token);
            AssertLargeReaderShape(reader);

            var count = 0;
            long sumN = 0;
            long totalPayloadBytes = 0;
            while (await reader.ReadAsync(token))
            {
                ++count;
                var n = reader.Get<int>(0);
                var payload = reader.Get<string>(1);
                Assert.Equal(count, n);
                Assert.Equal(LargeExpectedPayload, payload);
                sumN += n;
                totalPayloadBytes += Encoding.UTF8.GetByteCount(payload);
            }

            AssertLargeTotals(count, sumN, totalPayloadBytes, reader);
            Assert.False(await reader.NextResultAsync(token));
        }

        await AssertSameDbGatedLifetimeAsync(gatedLifetimeProbe, token, "after PgInline async large reader");
    }

    [Fact]
    public void PgSessionSyncReader_Gated_DeliversSingleResultOver16MiB_I99_3()
    {
        RequireGate(nameof(PgSessionSyncReader_Gated_DeliversSingleResultOver16MiB_I99_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        using var session = Db.OpenSession();
        var sessionPid = session.Query("SELECT pg_backend_pid()").Get<int>(0, 0);
        Assert.True(sessionPid > 0, $"independent session backend pid must be positive, got {sessionPid}");

        using var reader = session.OpenReader(LargeSql, new PgCommandOptions(timeout.Token));
        AssertLargeReaderShape(reader);

        var count = 0;
        long sumN = 0;
        long totalPayloadBytes = 0;
        while (reader.Read())
        {
            ++count;
            var n = reader.Get<int>(0);
            var payload = reader.Get<string>(1);
            Assert.Equal(count, n);
            Assert.Equal(LargeExpectedPayload, payload);
            sumN += n;
            totalPayloadBytes += Encoding.UTF8.GetByteCount(payload);
        }

        AssertLargeTotals(count, sumN, totalPayloadBytes, reader);
        Assert.False(reader.NextResult());

        Assert.Equal(1, session.Query("SELECT 1").Get<int>(0, 0));
    }

    [Fact]
    public async Task PgSessionAsyncReader_Gated_DeliversSingleResultOver16MiB_I99_3()
    {
        RequireGate(nameof(PgSessionAsyncReader_Gated_DeliversSingleResultOver16MiB_I99_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;

        await using var session = Db.OpenSession();
        var sessionPid = (await session.QueryAsync("SELECT pg_backend_pid()", token)).Get<int>(0, 0);
        Assert.True(sessionPid > 0, $"independent session backend pid must be positive, got {sessionPid}");

        await using var reader = await session.OpenReaderAsync(LargeSql, token);
        AssertLargeReaderShape(reader);

        var count = 0;
        long sumN = 0;
        long totalPayloadBytes = 0;
        while (await reader.ReadAsync(token))
        {
            ++count;
            var n = reader.Get<int>(0);
            var payload = reader.Get<string>(1);
            Assert.Equal(count, n);
            Assert.Equal(LargeExpectedPayload, payload);
            sumN += n;
            totalPayloadBytes += Encoding.UTF8.GetByteCount(payload);
        }

        AssertLargeTotals(count, sumN, totalPayloadBytes, reader);
        Assert.False(await reader.NextResultAsync(token));

        Assert.Equal(1, (await session.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
    }
}
