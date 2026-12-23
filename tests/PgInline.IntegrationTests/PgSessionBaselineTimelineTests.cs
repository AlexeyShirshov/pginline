using System.Diagnostics;
using Xunit;

namespace PgInline.IntegrationTests;

/// <summary>
/// Issue #98 S1-baseline OBSERVATION: gated two-session timeline on the
/// unchanged product base. Records whether B completes while A is still
/// executing; deliberately asserts no completion order.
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
            Assert.Skip("Issue98 baseline timeline requires PGINLINE_SPAWN_CHILD_PROTOTYPE=1.");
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
        Stamp($"BEFORE_B_SUBMIT a_completed={aTask.IsCompleted}");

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
    }
}
