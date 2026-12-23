using Xunit;

namespace PgInline.IntegrationTests;

/// <summary>
/// CI-PENDING (S5-C7): authored live scenarios for independent
/// sessions. NOT run locally in S5 (compile-only via solution build);
/// they require the gated child transport
/// (<c>PGINLINE_SPAWN_CHILD_PROTOTYPE=1</c>) plus a staged native
/// payload and belong to the S6 CI run. Without the gate each test
/// reports itself skipped with this reason instead of pretending.
/// No live behaviour is claimed by S5 from these tests.
/// </summary>
[Collection("Engine")]
public sealed class PgSessionIntegrationTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    private static void RequireGate()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("PGINLINE_SPAWN_CHILD_PROTOTYPE"),
                "1", StringComparison.Ordinal))
        {
            Assert.Skip("CI-pending S5: independent-session live scenarios require PGINLINE_SPAWN_CHILD_PROTOTYPE=1 (S6 CI run).");
        }
    }

    private async Task<long> CountAsync(PgSession session, string table)
        => (await session.QueryAsync($"SELECT count(*) FROM {table}", TestContext.Current.CancellationToken))
            .Get<long>(0, 0);

    [Fact]
    public async Task InterleavedTransactions_UncommittedInvisibleToOtherSession()
    {
        RequireGate();
        var table = Fixture.NewTable("sess");
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY)");

        await using var a = Db.OpenSession();
        await using var b = Db.OpenSession();

        var txA = await a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await txA.ExecuteAsync($"INSERT INTO {table} VALUES (1)",
            new PgCommandOptions(TestContext.Current.CancellationToken));

        // B must not see A's uncommitted row.
        Assert.Equal(0L, await CountAsync(b, table));
        Assert.Equal(PgTransactionState.Active, a.TransactionState);
        Assert.Equal(PgTransactionState.Idle, b.TransactionState);

        var txB = await b.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await txB.ExecuteAsync($"INSERT INTO {table} VALUES (2)",
            new PgCommandOptions(TestContext.Current.CancellationToken));
        await txB.CommitAsync(TestContext.Current.CancellationToken);

        // B sees its own committed row, still not A's uncommitted row;
        // committing B does not change A's managed transaction state.
        Assert.Equal(1L, await CountAsync(b, table));
        Assert.Equal(PgTransactionState.Active, a.TransactionState);
        Assert.Equal(PgTransactionState.Idle, b.TransactionState);

        await txA.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PgTransactionState.Idle, a.TransactionState);
        Assert.Equal(2L, await CountAsync(b, table));
        Assert.Equal(2L, await CountAsync(a, table));
    }

    [Fact]
    public async Task InterleavedTransactions_RollbackDiscardsOnlyOwnInsert()
    {
        RequireGate();
        var table = Fixture.NewTable("sess");
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY)");

        await using var a = Db.OpenSession();
        await using var b = Db.OpenSession();

        var txA = await a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await txA.ExecuteAsync($"INSERT INTO {table} VALUES (1)",
            new PgCommandOptions(TestContext.Current.CancellationToken));
        await txA.RollbackAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PgTransactionState.Idle, a.TransactionState);
        Assert.Equal(0L, await CountAsync(a, table));
        Assert.Equal(0L, await CountAsync(b, table));
        Assert.Equal(0L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
    }

    [Fact]
    public async Task DisposeOneSession_LeavesEngineAndOtherSessionUsable()
    {
        RequireGate();
        var table = Fixture.NewTable("sess");
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY)");
        Db.Execute($"INSERT INTO {table} VALUES (1)");

        var a = Db.OpenSession();
        await using var b = Db.OpenSession();

        var txA = await a.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await txA.ExecuteAsync($"INSERT INTO {table} VALUES (2)",
            new PgCommandOptions(TestContext.Current.CancellationToken));

        // Disposing A (mid-transaction) must not close the engine or B;
        // A's uncommitted row disappears with its connection.
        await a.DisposeAsync();

        Assert.Equal(1L, await CountAsync(b, table));
        Assert.Equal(1L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));

        var txB = await b.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await txB.ExecuteAsync($"INSERT INTO {table} VALUES (3)",
            new PgCommandOptions(TestContext.Current.CancellationToken));
        await txB.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2L, await CountAsync(b, table));
    }

    [Fact]
    public async Task CancelSessionQuery_OnlyOwnSessionAffected()
    {
        RequireGate();
        await using var a = Db.OpenSession();
        await using var b = Db.OpenSession();

        using var cts = new CancellationTokenSource();
        var sleep = a.QueryAsync("SELECT pg_sleep(30)", cts.Token);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        cts.Cancel();

        Exception? error = null;
        try
        {
            await sleep;
        }
        catch (Exception ex)
        {
            error = ex;
        }

        Assert.NotNull(error);
        Assert.True(
            error is OperationCanceledException or PgSqlException or TimeoutException,
            $"cancelled sleep must surface as cancellation, got {error!.GetType().Name}: {error.Message}");

        // The other session and the cancelled session itself stay usable.
        Assert.Equal(1, (await b.QueryAsync("SELECT 1", TestContext.Current.CancellationToken)).Get<int>(0, 0));
        Assert.Equal(1, (await a.QueryAsync("SELECT 1", TestContext.Current.CancellationToken)).Get<int>(0, 0));
    }
}
