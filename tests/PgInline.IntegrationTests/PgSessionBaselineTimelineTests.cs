using System.Diagnostics;
using Xunit;

namespace PgInline.IntegrationTests;

/// <summary>
/// Issue #98 (S1 observer, extended in S2): gated two-session timeline
/// and cross-session concurrency on the gated Linux child transport.
/// S2 asserts the candidate behavior: B completes while A is still
/// executing, per-session submission order holds under cross-session
/// load, a lock waiter proceeds when the owner commits, cancelling A
/// leaves B (and A) usable, and both sessions recover after an error.
/// Every scenario is robust on loaded CI: the long-running side sleeps
/// seconds while the short side is submitted after a delay far above
/// scheduling jitter, and all waits carry generous timeouts.
/// </summary>
[Collection("Engine")]
public sealed class PgSessionBaselineTimelineTests(EngineFixture fixture, ITestOutputHelper output)
    : EngineTestBase(fixture)
{
    private static void RequireGate()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("PGINLINE_SPAWN_CHILD_PROTOTYPE"),
                "1", StringComparison.Ordinal))
        {
            Assert.Skip("Issue98 gated concurrency scenarios require PGINLINE_SPAWN_CHILD_PROTOTYPE=1.");
        }
    }

    [Fact]
    public async Task TwoSessions_TimelineObservation()
    {
        RequireGate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var sw = Stopwatch.StartNew();
        var lines = new List<string>();
        var gate = new object();

        void Stamp(string label)
        {
            string line;
            lock (gate)
            {
                line = $"ISSUE98-BASELINE-TIMELINE {sw.ElapsedMilliseconds}ms {DateTimeOffset.UtcNow:O} {label}";
                lines.Add(line);
            }

            output.WriteLine(line);
            Console.WriteLine(line);
        }

        await using var a = Db.OpenSession();
        await using var b = Db.OpenSession();

        var pidA = (await a.QueryAsync("SELECT pg_backend_pid()", token)).Get<int>(0, 0);
        Stamp($"A_BACKEND_PID {pidA}");
        var pidB = (await b.QueryAsync("SELECT pg_backend_pid()", token)).Get<int>(0, 0);
        Stamp($"B_BACKEND_PID {pidB}");

        var aTask = a.QueryAsync("SELECT pg_sleep(5)", token);
        Stamp($"A_SUBMITTED inflight={!aTask.IsCompleted}");
        _ = aTask.ContinueWith(_ => Stamp("A_COMPLETED"), TaskContinuationOptions.ExecuteSynchronously);

        await Task.Delay(500, token);
        var aCompletedBeforeB = aTask.IsCompleted;
        Stamp($"BEFORE_B_SUBMIT a_completed={aCompletedBeforeB}");

        var bTask = b.QueryAsync("SELECT 1", token);
        Stamp($"B_SUBMITTED b_inflight={!bTask.IsCompleted} a_completed={aTask.IsCompleted}");
        _ = bTask.ContinueWith(_ => Stamp("B_COMPLETED"), TaskContinuationOptions.ExecuteSynchronously);

        var aResult = await aTask;
        var bResult = await bTask;
        var bValue = bResult.Get<int>(0, 0);
        Stamp($"A_RESULT_PRESENT {!ReferenceEquals(aResult, null)}");
        Stamp($"B_RESULT {bValue}");
        Stamp("BASELINE_TIMELINE_DONE");

        var timelinePath = Environment.GetEnvironmentVariable("ISSUE98_BASELINE_TIMELINE_FILE");
        if (string.IsNullOrWhiteSpace(timelinePath))
            timelinePath = Path.Combine(AppContext.BaseDirectory, "baseline-timeline.txt");
        try
        {
            File.WriteAllLines(timelinePath, lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort evidence export: never fail the observation on IO.
        }

        Assert.True(pidA > 0);
        Assert.True(pidB > 0);
        Assert.NotEqual(pidA, pidB);
        Assert.NotNull(aResult);
        Assert.Equal(1, bValue);

        // S2 candidate behavior: B was submitted and completed while
        // A (a 5s backend sleep) was still executing.
        Assert.False(aCompletedBeforeB, $"A completed before B was submitted; timeline: {string.Join(" | ", lines)}");
        var bCompletedAt = lines.FindIndex(l => l.Contains("B_COMPLETED", StringComparison.Ordinal));
        var aCompletedAt = lines.FindIndex(l => l.Contains("A_COMPLETED", StringComparison.Ordinal));
        Assert.True(bCompletedAt >= 0 && aCompletedAt >= 0 && bCompletedAt < aCompletedAt,
            $"B must complete before A; timeline: {string.Join(" | ", lines)}");
    }

    [Fact]
    public async Task PerSessionOrder_HoldsUnderCrossSessionLoad()
    {
        RequireGate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var table = Fixture.NewTable("seq98");
        Db.Execute($"CREATE TABLE {table} (id serial PRIMARY KEY, v int NOT NULL)");

        await using var a = Db.OpenSession();
        await using var b = Db.OpenSession();

        // Cross-session load in flight while B submits its sequence.
        var aTask = a.QueryAsync("SELECT pg_sleep(3)", token);
        await Task.Delay(300, token);

        // Submitted back-to-back without awaiting: submission order
        // on this session must be preserved end-to-end.
        var t1 = b.QueryAsync($"INSERT INTO {table} (v) VALUES (1)", token);
        var t2 = b.QueryAsync($"INSERT INTO {table} (v) VALUES (2)", token);
        var t3 = b.QueryAsync($"INSERT INTO {table} (v) VALUES (3)", token);
        await Task.WhenAll(t1, t2, t3);
        _ = await aTask;

        var ordered = (await b.QueryAsync(
            $"SELECT string_agg(v::text, ',' ORDER BY id) FROM {table}", token)).Rows[0][0];
        Assert.Equal("1,2,3", ordered);
    }

    [Fact]
    public async Task LockWaiter_ProceedsWhenOwnerCommits()
    {
        RequireGate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var table = Fixture.NewTable("lock98");
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY, v int NOT NULL)");
        Db.Execute($"INSERT INTO {table} VALUES (1, 0)");

        await using var a = Db.OpenSession();
        await using var b = Db.OpenSession();

        var txA = await a.BeginTransactionAsync(cancellationToken: token);
        await txA.ExecuteAsync($"UPDATE {table} SET v = 1 WHERE id = 1", new PgCommandOptions(token));

        // B's autocommit UPDATE blocks on A's row lock.
        var bTask = b.QueryAsync($"UPDATE {table} SET v = 2 WHERE id = 1", token);
        await Task.Delay(500, token);
        var bWaitedOnLock = !bTask.IsCompleted;

        // Owner releases the lock; the waiter in the other session
        // must then proceed and apply its own update.
        await txA.CommitAsync(token);
        _ = await bTask;

        Assert.True(bWaitedOnLock, "B completed while A still held the row lock; lock semantics not exercised");
        Assert.Equal(2, Db.Scalar<int>($"SELECT v FROM {table} WHERE id = 1"));
        Assert.Equal(1, (await b.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
    }

    [Fact]
    public async Task CancelOneSessionQuery_OtherSessionUnaffectedAndUsable()
    {
        RequireGate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var a = Db.OpenSession();
        await using var b = Db.OpenSession();

        using var ctsA = new CancellationTokenSource();
        var aTask = a.QueryAsync("SELECT pg_sleep(30)", ctsA.Token);
        await Task.Delay(500, timeout.Token);

        // B completes a short query while A's long query is in flight.
        var bValue = (await b.QueryAsync("SELECT 1", token)).Get<int>(0, 0);
        var aStillRunning = !aTask.IsCompleted;

        ctsA.Cancel();
        Exception? error = null;
        try
        {
            _ = await aTask;
        }
        catch (Exception ex)
        {
            error = ex;
        }

        Assert.Equal(1, bValue);
        Assert.True(aStillRunning, "A finished before B ran; cancellation isolation not exercised concurrently");
        Assert.NotNull(error);
        Assert.True(
            error is OperationCanceledException or PgSqlException or TimeoutException,
            $"cancelled sleep must surface as cancellation, got {error!.GetType().Name}: {error.Message}");

        // Both sessions stay usable after the targeted cancel.
        Assert.Equal(1, (await b.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
        Assert.Equal(1, (await a.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
    }

    [Fact]
    public async Task ErrorOnOneSession_OtherAndOwnSessionRecover()
    {
        RequireGate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var a = Db.OpenSession();
        await using var b = Db.OpenSession();

        await Assert.ThrowsAnyAsync<PgSqlException>(
            () => a.QueryAsync("SELECT bogus_column FROM pginline_missing_table_98", token));

        // Neither the faulting session nor its sibling is poisoned by
        // a plain SQL error (which arrives with ReadyForQuery).
        Assert.Equal(1, (await a.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
        Assert.Equal(1, (await b.QueryAsync("SELECT 1", token)).Get<int>(0, 0));
        Assert.Equal(PgTransactionState.Idle, a.TransactionState);
        Assert.Equal(PgTransactionState.Idle, b.TransactionState);
    }
}
