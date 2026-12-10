using System.Text;
using System.Text.Json;
using Xunit;

namespace PgInline.IntegrationTests;

[Collection("Engine")]
public sealed class ScalarRoundTripTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public void AllScalarTypes_RoundTripThroughEngine()
    {
        var table = Fixture.NewTable();
        Db.Execute($"""
            CREATE TABLE {table} (
                f_bool bool, f_int2 int2, f_int4 int4, f_int8 int8, f_float4 float4,
                f_float8 float8, f_numeric numeric, f_text text, f_varchar varchar,
                f_char char(10), f_uuid uuid, f_bytea bytea, f_date date, f_time time,
                f_timestamp timestamp, f_timestamptz timestamptz, f_interval interval,
                f_timetz timetz, f_tid tid, f_json json, f_jsonb jsonb)
            """);
        var guid = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        using var json = JsonDocument.Parse("{\"a\":1}");
        Db.Execute(
            $"""INSERT INTO {table} VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20,$21)""",
            PgParameter.Boolean(true),
            PgParameter.Int16(-7),
            PgParameter.Int32(42),
            PgParameter.Int64(9_007_199_254_740_993L),
            PgParameter.Float32(1.25f),
            PgParameter.Float64(-0.125),
            PgParameter.Numeric(12345.6789m),
            PgParameter.Text("hello"),
            PgParameter.FromText(PgType.Varchar, "vc"),
            PgParameter.FromText(PgType.Char, "ch"),
            PgParameter.Uuid(guid),
            PgParameter.Bytea([0, 255, 92]),
            PgParameter.Date(new DateOnly(2024, 2, 29)),
            PgParameter.Time(new TimeOnly(3, 4, 5)),
            PgParameter.Timestamp(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Unspecified)),
            PgParameter.TimestampTz(new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(2))),
            PgParameter.Interval(new PgInterval(2, 3, 4_000_005)),
            PgParameter.TimeTz(new PgTimeTz(new TimeOnly(3, 4, 5), TimeSpan.FromHours(-5))),
            PgParameter.Tid(new PgTid(3, 7)),
            PgParameter.Json(json.RootElement),
            PgParameter.Jsonb(json.RootElement));

        var row = Db.Query($"SELECT * FROM {table}");
        Assert.Single(row.Rows);
        Assert.True(row.Get<bool>(0, 0));
        Assert.Equal((short)-7, row.Get<short>(0, 1));
        Assert.Equal(42, row.Get<int>(0, 2));
        Assert.Equal(9_007_199_254_740_993L, row.Get<long>(0, 3));
        Assert.Equal(1.25f, row.Get<float>(0, 4));
        Assert.Equal(-0.125, row.Get<double>(0, 5));
        Assert.Equal(12345.6789m, row.Get<decimal>(0, 6));
        Assert.Equal("hello", row.Get<string>(0, 7));
        Assert.Equal("vc", row.Get<string>(0, 8));
        Assert.Equal("ch", row.Get<string>(0, 9).TrimEnd());
        Assert.Equal(guid, row.Get<Guid>(0, 10));
        Assert.Equal(new byte[] { 0, 255, 92 }, row.Get<byte[]>(0, 11));
        Assert.Equal(new DateOnly(2024, 2, 29), row.Get<DateOnly>(0, 12));
        Assert.Equal(new TimeOnly(3, 4, 5), row.Get<TimeOnly>(0, 13));
        Assert.Equal(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Unspecified), row.Get<DateTime>(0, 14));
        Assert.Equal(new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)), row.Get<DateTimeOffset>(0, 15));
        Assert.Equal(new PgInterval(2, 3, 4_000_005), row.Get<PgInterval>(0, 16));
        Assert.Equal(new PgTimeTz(new TimeOnly(3, 4, 5), TimeSpan.FromHours(-5)), row.Get<PgTimeTz>(0, 17));
        Assert.Equal(new PgTid(3, 7), row.Get<PgTid>(0, 18));
        Assert.Equal(1, row.Get<JsonElement>(0, 19).GetProperty("a").GetInt32());
        Assert.Equal(1, row.Get<JsonElement>(0, 20).GetProperty("a").GetInt32());
    }

    [Fact]
    public void NullScalars_ReadBackAsSqlNull()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (i int, t text, u uuid, d date)");
        Db.Execute($"INSERT INTO {table} VALUES ($1, $2, $3, $4)",
            PgParameter.Int32(null), PgParameter.Text(null), PgParameter.Uuid(null), PgParameter.Date(null));
        var row = Db.Query($"SELECT * FROM {table}");
        Assert.True(row.IsNull(0, 0) && row.IsNull(0, 1) && row.IsNull(0, 2) && row.IsNull(0, 3));
    }
}

[Collection("Engine")]
public sealed class CopyTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public async Task BinaryCopyInOut_RoundTripsRows()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int, label text, amount numeric)");
        var types = new uint[] { (uint)PgType.Int32, (uint)PgType.Text, (uint)PgType.Numeric };
        PgParameter[][] rows =
        [
            [PgParameter.Int32(1), PgParameter.Text("one"), PgParameter.Numeric(1.5m)],
            [PgParameter.Int32(2), PgParameter.Null(PgType.Text), PgParameter.Null(PgType.Numeric)],
        ];
        var result = await Db.CopyBinaryAsync(
            $"COPY {table} FROM STDIN (FORMAT binary)", types, rows,
            new PgCommandOptions(TestContext.Current.CancellationToken));
        Assert.Equal(2, result.Rows);
        Assert.Equal(PgFormat.Binary, result.Format);
        Assert.Equal(3, result.ColumnCount);

        using var raw = new MemoryStream();
        var output = await Db.CopyToAsync(
            $"COPY (SELECT * FROM {table} ORDER BY id) TO STDOUT (FORMAT binary)", raw,
            new PgCommandOptions(TestContext.Current.CancellationToken));
        Assert.Equal(2, output.Rows);

        var clone = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {clone} (id int, label text, amount numeric)");
        raw.Position = 0;
        var input = await Db.CopyFromAsync(
            $"COPY {clone} FROM STDIN (FORMAT binary)", raw,
            new PgCommandOptions(TestContext.Current.CancellationToken));
        Assert.Equal(2, input.Rows);
        Assert.Equal(2L, Db.Scalar<long>($"SELECT count(*) FROM {clone}"));
        Assert.Equal("one", Db.Scalar<string>($"SELECT label FROM {clone} WHERE id = 1"));
    }

    [Fact]
    public async Task BinaryCopy_WrongFormatIsRejectedWithoutPartialCommit()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int)");
        var error = await Assert.ThrowsAsync<PgSqlException>(() => Db.CopyBinaryAsync(
            $"COPY {table} FROM STDIN (FORMAT csv)", [(uint)PgType.Int32],
            new PgParameter[][] { [PgParameter.Int32(1)] },
            new PgCommandOptions(TestContext.Current.CancellationToken)));
        Assert.Equal("42804", error.SqlState);
        Assert.Equal(0L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
    }

    [Fact]
    public async Task TextAndCsvCopy_RoundTrip()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int, label text)");
        using (var text = new MemoryStream(Encoding.UTF8.GetBytes("1\thello\n2\t\\N\n")))
        {
            var result = await Db.CopyFromAsync(
                $"COPY {table} FROM STDIN (FORMAT text)", text,
                new PgCommandOptions(TestContext.Current.CancellationToken));
            Assert.Equal(2, result.Rows);
            Assert.Equal(PgFormat.Text, result.Format);
        }
        Assert.True(Db.Query($"SELECT label FROM {table} WHERE id = 2").IsNull(0, 0));

        var csvTable = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {csvTable} (id int, label text)");
        using (var csv = new MemoryStream(Encoding.UTF8.GetBytes("id,label\n1,\"a,b\"\n2,\\N\n")))
        {
            var imported = await Db.CopyFromAsync(
                $"COPY {csvTable} FROM STDIN (FORMAT csv, HEADER MATCH, NULL '\\N')", csv,
                new PgCommandOptions(TestContext.Current.CancellationToken));
            Assert.Equal(2, imported.Rows);
        }
        using var exported = new MemoryStream();
        await Db.CopyToAsync(
            $"COPY (SELECT * FROM {csvTable} ORDER BY id) TO STDOUT (FORMAT csv, HEADER true, NULL '\\N')", exported,
            new PgCommandOptions(TestContext.Current.CancellationToken));
        var exportedText = Encoding.UTF8.GetString(exported.ToArray());
        Assert.StartsWith("id,label\n", exportedText, StringComparison.Ordinal);
        Assert.Contains("\"a,b\"", exportedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyTo_CancellationStopsTransferAndSessionRecovers()
    {
        using var cancel = new CancellationTokenSource();
        var operation = Db.CopyToAsync(
            "COPY (SELECT i, pg_sleep(0.01) FROM generate_series(1,10000) i) TO STDOUT",
            Stream.Null, new PgCommandOptions(cancel.Token));
        cancel.CancelAfter(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken));
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
    }
}

[Collection("Engine")]
public sealed class ReaderTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public async Task Reader_StreamsManyRowsInOrder()
    {
        var values = new List<int>();
        await using var reader = await Db.OpenReaderAsync(
            "SELECT i FROM generate_series(1,100) i", TestContext.Current.CancellationToken);
        Assert.Equal(1, reader.FieldCount);
        Assert.Equal(0, reader.GetOrdinal("i"));
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            values.Add(reader.Get<int>(0));
        Assert.Equal(100, values.Count);
        Assert.Equal(5050, values.Sum());
    }

    [Fact]
    public async Task Reader_EarlyDisposeLeavesSessionUsable()
    {
        await using (var reader = await Db.OpenReaderAsync(
                         "SELECT i FROM generate_series(1,1000) i", TestContext.Current.CancellationToken))
        {
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(1, reader.Get<int>(0));
        }
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
    }

    [Fact]
    public async Task Reader_GetOrdinalMissingAndGetTypeMismatchThrow()
    {
        await using var reader = await Db.OpenReaderAsync(
            "SELECT 'text' AS label, NULL::int AS n", TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Throws<IndexOutOfRangeException>(() => reader.GetOrdinal("missing"));
        Assert.True(reader.IsNull(1));
        Assert.Throws<InvalidOperationException>(() => reader.Get<int>(1));
        Assert.Throws<InvalidCastException>(() => reader.Get<int>(0));
        Assert.Equal("text", reader.Get<string>(0));
    }

    [Fact]
    public async Task Reader_EmptyResultReadReturnsFalse()
    {
        await using var reader = await Db.OpenReaderAsync(
            "SELECT 1 WHERE false", TestContext.Current.CancellationToken);
        Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Reader_CancelledReadThrows()
    {
        await using var reader = await Db.OpenReaderAsync(
            "SELECT pg_sleep(0.02) FROM generate_series(1,10000)", TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        reader.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadAsync(TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken));
    }
}

[Collection("Engine")]
public sealed class CatalogTypeTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public void GetTypeInfo_DiscoversBaseAndArrayAndRejectsMissing()
    {
        var intType = Db.GetTypeInfo("integer");
        Assert.Equal(PgTypeKind.Base, intType.Kind);
        var arrayType = Db.GetTypeInfo("pg_catalog.int4[]");
        Assert.Equal(PgTypeKind.Array, arrayType.Kind);
        Assert.Equal((uint)PgType.Int32, arrayType.ElementOid);
        Assert.Equal(intType.ArrayOid, arrayType.Oid);
        Assert.Equal(arrayType.Name, Db.GetTypeInfo(arrayType.Oid).Name);
        Assert.Throws<KeyNotFoundException>(() => Db.GetTypeInfo($"pg_temp.missing_{Guid.NewGuid():N}"));
    }

    [Fact]
    public void EnumType_DiscoveryCodecAndArrayRoundTrip()
    {
        var typeName = $"pg_temp.{Fixture.NewTable("mood")}";
        Db.Execute($"CREATE TYPE {typeName} AS ENUM ('calm', 'wild')");
        var moodType = Db.GetTypeInfo(typeName);
        Assert.Equal(PgTypeKind.Enum, moodType.Kind);
        Assert.Equal(new[] { "calm", "wild" }, Db.GetEnumLabels(moodType));

        var codec = PgCodecs.EnumLabel(moodType);
        Assert.Equal("wild", Db.Query("SELECT $1", codec.Bind("wild")).Get<string>(0, 0, codec));

        var arrayCodec = PgCodecs.Array(Db.GetTypeInfo(moodType.ArrayOid), codec);
        var roundTripped = Db.Query("SELECT $1", arrayCodec.Bind(PgArray<string>.Vector("calm", PgValue<string>.Null)))
            .Get(0, 0, arrayCodec);
        Assert.Equal("calm", roundTripped.GetValue(1).Value);
        Assert.False(roundTripped.GetValue(2).HasValue);
    }

    [Fact]
    public void DomainType_DiscoveryCodecAndCheckViolation()
    {
        var typeName = $"pg_temp.{Fixture.NewTable("positive")}";
        Db.Execute($"CREATE DOMAIN {typeName} AS int CHECK (VALUE > 0)");
        var domainType = Db.GetTypeInfo(typeName);
        Assert.Equal(PgTypeKind.Domain, domainType.Kind);
        Assert.Equal((uint)PgType.Int32, domainType.BaseTypeOid);

        var codec = PgCodecs.Domain(domainType, PgCodecs.Int32);
        Assert.Equal(7, Db.Query("SELECT $1::int", codec.Bind(7)).Get<int>(0, 0));
        var error = Assert.Throws<PgSqlException>(() => Db.Query("SELECT $1::int", codec.Bind(-1)));
        Assert.Equal("23514", error.SqlState);
        Assert.Equal(1, Db.Scalar<int>("SELECT 1"));
    }

    [Fact]
    public void ArrayRangeAndComposite_ThroughEngine()
    {
        var intArray = PgCodecs.Array(Db.GetTypeInfo("pg_catalog.int4[]"), PgCodecs.Int32);
        var rectangular = new PgArray<int>(
            [new PgArrayDimension(2, -2), new PgArrayDimension(2, 7)],
            [new PgValue<int>(1), PgValue<int>.Null, new PgValue<int>(3), new PgValue<int>(4)]);
        var decodedArray = Db.Query("SELECT $1", intArray.Bind(rectangular)).Get(0, 0, intArray);
        Assert.Equal(1, decodedArray.GetValue(-2, 7).Value);
        Assert.False(decodedArray.GetValue(-2, 8).HasValue);
        Assert.Equal(4, decodedArray.GetValue(-1, 8).Value);

        var rangeCodec = PgCodecs.Range(Db.GetTypeInfo("pg_catalog.int4range"), PgCodecs.Int32);
        var range = Db.Query("SELECT $1", rangeCodec.Bind(new PgRange<int>(1, true, 5, false))).Get(0, 0, rangeCodec);
        Assert.Equal(1, range.Lower.Value);
        Assert.Equal(5, range.Upper.Value);
        Assert.False(range.UpperInclusive);

        var typeName = $"pg_temp.{Fixture.NewTable("comp")}";
        Db.Execute($"CREATE TYPE {typeName} AS (id int, label text)");
        PgCompositeField[] fields =
        [
            new(1, "id", (uint)PgType.Int32, -1, false),
            new(2, "label", (uint)PgType.Text, -1, false),
        ];
        var compositeCodec = PgCodecs.Composite(Db.GetTypeInfo(typeName), fields);
        var composite = Db.Query("SELECT $1", compositeCodec.Bind(new PgComposite(fields, "7", "x")))
            .Get(0, 0, compositeCodec);
        Assert.Equal("7", composite.GetText(0));
        Assert.Equal("x", composite.GetText(1));
        Assert.Equal(7, composite.Get<int>(0, PgCodecs.Int32));
    }

    [Fact]
    public void Extensions_ListIncludesReviewedShippedOnes()
    {
        var extensions = Db.GetExtensions();
        Assert.Contains(extensions, e => e.Name == "plpgsql" && e.InstalledVersion is not null);
        var vector = Assert.Single(extensions, e => e.Name == "vector");
        Assert.Equal("0.8.2", vector.DefaultVersion);
        Assert.True(vector.Reviewed);
    }

    [Fact]
    public void PgVector_ExtensionTypeAndNearestNeighbour()
    {
        Db.Execute("CREATE EXTENSION IF NOT EXISTS vector");
        var vectorCodec = PgCodecs.Vector(Db.GetTypeInfo("vector"));
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int, embedding vector(3))");
        Db.Execute($"INSERT INTO {table} VALUES (1, $1), (2, $2)",
            vectorCodec.Bind([1f, 2f, 3f]), vectorCodec.Bind([9f, 9f, 9f]));

        var nearest = Db.Query(
            $"SELECT id FROM {table} ORDER BY embedding <-> $1 LIMIT 1",
            vectorCodec.Bind([1.1f, 2.1f, 3.1f]));
        Assert.Equal(1, nearest.Get<int>(0, 0));
        var stored = Db.Query($"SELECT embedding FROM {table} WHERE id = 1");
        Assert.Equal(new[] { 1f, 2f, 3f }, vectorCodec.Decode(stored.GetText(0, 0)!));
    }
}

[Collection("Engine")]
public sealed class EnginePathTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    [Fact]
    public void SequentialBatch_PartialOutcomeIsRetained()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY)");
        var error = Assert.Throws<PgBatchException>(() => Db.ExecuteBatch(
            new PgBatchCommand[]
            {
                new($"INSERT INTO {table} VALUES (1)"),
                new($"INSERT INTO {table} VALUES (1)"),
            },
            PgBatchMode.Sequential));
        Assert.Equal(1, error.FailedIndex);
        Assert.Equal(PgBatchRollback.NotRequested, error.Rollback);
        Assert.Equal(1L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
    }

    [Fact]
    public async Task SavepointReleaseAndSerializableTransaction()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int)");
        await using var tx = await Db.BeginTransactionAsync(
            PgIsolationLevel.Serializable, cancellationToken: TestContext.Current.CancellationToken);
        await tx.ExecuteAsync($"INSERT INTO {table} VALUES (1)", new PgCommandOptions(TestContext.Current.CancellationToken));
        await tx.SavepointAsync("sp1", TestContext.Current.CancellationToken);
        await tx.ExecuteAsync($"INSERT INTO {table} VALUES (2)", new PgCommandOptions(TestContext.Current.CancellationToken));
        await tx.ReleaseAsync("sp1", TestContext.Current.CancellationToken);
        await tx.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
    }

    [Fact]
    public async Task TransactionDisposeWithoutCommitRollsBack()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int)");
        await using (var tx = await Db.BeginTransactionAsync(cancellationToken: TestContext.Current.CancellationToken))
        {
            await tx.ExecuteAsync($"INSERT INTO {table} VALUES (1)", new PgCommandOptions(TestContext.Current.CancellationToken));
        }
        Assert.Equal(0L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
    }

    [Fact]
    public async Task StatementTimeout_InterruptsSleepAndSessionRecovers()
    {
        var error = await Assert.ThrowsAsync<TimeoutException>(() => Db.QueryAsync(
            "SELECT pg_sleep(12)",
            new PgCommandOptions(TestContext.Current.CancellationToken, TimeSpan.FromMilliseconds(150)))
            .WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken));
        Assert.IsType<PgSqlException>(error.InnerException);
        Assert.Equal("57014", ((PgSqlException)error.InnerException!).SqlState);
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
        Assert.Equal(PgTransactionState.Idle, Db.TransactionState);
    }

    [Fact]
    public void PreparedStatement_AfterDropTableFailsAndSessionRecovers()
    {
        var table = Fixture.NewTable();
        Db.Execute($"CREATE TABLE {table} (id int)");
        using var statement = Db.Prepare($"SELECT id FROM {table}");
        Db.Execute($"DROP TABLE {table}");
        Assert.ThrowsAny<PgSqlException>(() => statement.Query());
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
    }
}
