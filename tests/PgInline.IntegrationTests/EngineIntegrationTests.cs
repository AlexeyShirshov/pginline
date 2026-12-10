using Xunit;

namespace PgInline.IntegrationTests;

[Collection("Engine")]
public sealed class CrudTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public void CreateInsertSelect_RoundTripsTypedValues()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY, label text, amount numeric)");
        var inserted = Db.Query(
            $"INSERT INTO {table} VALUES ($1, $2, $3)",
            PgParameter.Int32(42), PgParameter.Text("hello"), PgParameter.Numeric(12.345m));
        Assert.Equal(1, inserted.AffectedRows);

        var row = Db.Query($"SELECT id, label, amount FROM {table} WHERE id = $1", PgParameter.Int32(42));
        Assert.Single(row.Rows);
        Assert.Equal(42, row.Get<int>(0, 0));
        Assert.Equal("hello", row.Get<string>(0, 1));
        Assert.Equal(12.345m, row.Get<decimal>(0, 2));
        Assert.Equal(42, Db.Scalar<int>($"SELECT id FROM {table}"));
    }

    [Fact]
    public void UpdateAndDelete_ReportAffectedRows()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY, label text)");
        Db.Execute($"INSERT INTO {table} VALUES (1, 'a'), (2, 'b')");

        var updated = Db.Query($"UPDATE {table} SET label = $1 WHERE id = 2", PgParameter.Text("bb"));
        Assert.Equal(1, updated.AffectedRows);
        Assert.Equal("bb", Db.Scalar<string>($"SELECT label FROM {table} WHERE id = 2"));

        var deleted = Db.Query($"DELETE FROM {table} WHERE id = 1");
        Assert.Equal(1, deleted.AffectedRows);
        Assert.Equal(1L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
    }

    [Fact]
    public void NullVersusEmptyTextAndScalarTypes()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int, label text, flag bool, big bigint)");
        Db.Execute($"INSERT INTO {table} VALUES (1, NULL, NULL, NULL), (2, '', true, 9007199254740993)");

        var rows = Db.Query($"SELECT label, flag, big FROM {table} ORDER BY id");
        Assert.True(rows.Rows.Count == 2);
        Assert.True(rows.IsNull(0, 0));
        Assert.True(rows.IsNull(0, 1));
        Assert.True(rows.IsNull(0, 2));
        Assert.False(rows.IsNull(1, 0));
        Assert.Equal("", rows.Get<string>(1, 0));
        Assert.True(rows.Get<bool>(1, 1));
        Assert.Equal(9007199254740993L, rows.Get<long>(1, 2));
    }
}

[Collection("Engine")]
public sealed class TransactionTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public async Task CommitMakesInsertVisible()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int)");
        await using var tx = await Db.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await tx.ExecuteAsync($"INSERT INTO {table} VALUES (1)", new PgCommandOptions(TestContext.Current.CancellationToken));
        await tx.CommitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
        Assert.Equal(PgTransactionState.Idle, Db.TransactionState);
    }

    [Fact]
    public async Task RollbackDiscardsInsert()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int)");
        await using (var tx = await Db.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken))
        {
            await tx.ExecuteAsync($"INSERT INTO {table} VALUES (1)", new PgCommandOptions(TestContext.Current.CancellationToken));
            await tx.RollbackAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(0L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
    }

    [Fact]
    public async Task SavepointRollbackKeepsOuterInsert()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int)");
        await using var tx = await Db.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await tx.ExecuteAsync($"INSERT INTO {table} VALUES (1)", new PgCommandOptions(TestContext.Current.CancellationToken));
        await tx.SavepointAsync("before_second", TestContext.Current.CancellationToken);
        await tx.ExecuteAsync($"INSERT INTO {table} VALUES (2)", new PgCommandOptions(TestContext.Current.CancellationToken));
        await tx.RollbackToAsync("before_second", TestContext.Current.CancellationToken);
        await tx.CommitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
    }
}

[Collection("Engine")]
public sealed class PreparedStatementTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public void PreparedStatement_ReusedWithDifferentParameters()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY, label text)");
        Db.Execute($"INSERT INTO {table} VALUES (1, 'one'), (2, 'two')");

        using var statement = Db.Prepare($"SELECT label FROM {table} WHERE id = $1", PgType.Int32);
        Assert.Equal("one", statement.Query(PgParameter.Int32(1)).Get<string>(0, 0));
        Assert.Equal("two", statement.Query(PgParameter.Int32(2)).Get<string>(0, 0));
        Assert.Equal("two", statement.Scalar<string>(PgParameter.Int32(2)));
    }
}

[Collection("Engine")]
public sealed class BatchTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public void AtomicBatch_AllResultsInOrder()
    {
        var table = Fixture.NewTable();
        var batch = Db.ExecuteBatch(new PgBatchCommand[]
        {
            new($"CREATE TABLE {table} (id int PRIMARY KEY, label text)"),
            new($"INSERT INTO {table} VALUES (1, $1)", PgParameter.Text("posterior")),
            new($"SELECT label FROM {table} WHERE id = 1"),
        });

        Assert.True(batch.Results.Count == 3);
        Assert.Equal(1, batch.Results[1].AffectedRows);
        Assert.Equal("posterior", batch.Results[2].Get<string>(0, 0));
        Assert.Equal(PgTransactionState.Idle, Db.TransactionState);
    }

    [Fact]
    public void AtomicBatch_ErrorRollsBackEverything()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY)");

        var error = Assert.Throws<PgBatchException>(() => Db.ExecuteBatch(new PgBatchCommand[]
        {
            new($"INSERT INTO {table} VALUES (1)"),
            new($"INSERT INTO {table} VALUES (1)"),
        }));

        Assert.Equal(1, error.FailedIndex);
        Assert.Equal(PgBatchRollback.RolledBack, error.Rollback);
        Assert.Equal(0L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
    }
}

[Collection("Engine")]
public sealed class ErrorRecoveryTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public void SyntaxError_ExposesSqlStateAndSessionRecovers()
    {
        var error = Assert.Throws<PgSqlException>(() => Db.Execute("SELEC 1"));
        Assert.Equal("42601", error.SqlState);
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
    }

    [Fact]
    public void UniqueViolation_ExposesSqlStateAndSessionRecovers()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY)");
        Db.Execute($"INSERT INTO {table} VALUES (1)");

        var error = Assert.Throws<PgSqlException>(() => Db.Execute($"INSERT INTO {table} VALUES (1)"));
        Assert.Equal("23505", error.SqlState);
        Assert.Equal(1L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
    }
}

[Collection("Engine")]
public sealed class AsyncTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public async Task AsyncScalarAndReaderStreaming()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int)");
        await Db.ExecuteAsync($"INSERT INTO {table} VALUES (1), (2), (3)", TestContext.Current.CancellationToken);

        Assert.Equal(3L, await Db.ScalarAsync<long>($"SELECT count(*) FROM {table}", new PgCommandOptions(TestContext.Current.CancellationToken)));

        var labels = new List<int>();
        await using var reader = await Db.OpenReaderAsync($"SELECT id FROM {table} ORDER BY id", TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            labels.Add(reader.Get<int>(0));

        Assert.Equal(new[] { 1, 2, 3 }, labels);
    }
}
