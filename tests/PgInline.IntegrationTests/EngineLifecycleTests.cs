using Xunit;

namespace PgInline.IntegrationTests;

[Collection("Engine")]
public sealed class EngineLifecycleTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public async Task PreCancelledToken_QueryThrowsAndSessionRecovers()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Db.QueryAsync("SELECT 1", new PgCommandOptions(cancel.Token)));
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
    }

    [Fact]
    public void ExecuteNonQuery_ReportsAffectedRows()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int)");
        Assert.Equal(1, Db.ExecuteNonQuery($"INSERT INTO {table} VALUES (1)"));
        Assert.Equal(1, Db.ExecuteNonQuery($"UPDATE {table} SET id = 2"));
        Assert.Equal(0, Db.ExecuteNonQuery($"DELETE FROM {table} WHERE id = 99"));
    }

    [Fact]
    public async Task Reader_LargeStreamCountsAllRows()
    {
        long count = 0;
        long sum = 0;
        await using var reader = await Db.OpenReaderAsync(
            "SELECT i FROM generate_series(1,200000) i", TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            sum += reader.Get<int>(0);
            count++;
        }
        Assert.Equal(200_000, count);
        Assert.Equal(20_000_100_000L, sum);
    }

    [Fact]
    public void PreparedStatement_ParameterCountMismatchFailsAndSessionRecovers()
    {
        using var statement = Db.Prepare("SELECT $1::int", PgType.Int32);
        Assert.Throws<ArgumentException>(() => statement.Query());
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
    }

    [Fact]
    public async Task ScalarAsync_PreCancelledTokenThrows()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Db.ScalarAsync<int>("SELECT 1", new PgCommandOptions(cancel.Token)));
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
    }
}
