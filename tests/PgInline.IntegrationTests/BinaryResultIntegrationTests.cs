using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Xunit;

namespace PgInline.IntegrationTests;

/// <summary>
/// Live binary-format result delivery through the default native path
/// (issue #90 step-5, authored compile-only in step-5; the verdict is the
/// CI per-RID run against the restaged payload). Every binary assertion is
/// paired with the same query in text format as the oracle. Staged-payload
/// gating is the harness convention: EngineFixture requires
/// PGINLINE_NATIVE_PATH and throws otherwise, so these tests never run
/// against an unstaged library and are never silently skipped.
///
/// Per-column mixed results limitation (LIVE-90-1): the public managed
/// option (PgCommandOptions.ResultFormat) expresses only all-columns
/// requests — zero result codes (text) or one code applying to every
/// column (binary), see WireRequest.BindValues. A mixed per-column 0/1
/// request cannot be authored through the public API without inventing a
/// new option, which step-5 deliberately does not do; the native validator
/// accepts per-column code lists, but no managed live case can emit one
/// today. That limitation is recorded here instead of a fabricated test.
///
/// Enum/Domain streaming (LIVE-90-2): the production catalog fetch runs on
/// the buffered path only (a streaming reader exclusively owns the
/// session); the streaming assertions therefore run after the buffered
/// query in the same test has warmed the per-lifetime catalog cache from
/// the live pg_catalog text fetch. A cold-cache streaming read refuses
/// explicitly by design (step-4) and is not asserted here.
/// </summary>
[Collection("Engine")]
public sealed class BinaryResultLiveTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    private static PgCommandOptions BinaryOptions() =>
        new(TestContext.Current.CancellationToken) { ResultFormat = PgFormat.Binary };

    private static PgCommandOptions TextOptions() =>
        new(TestContext.Current.CancellationToken) { ResultFormat = PgFormat.Text };

    // LIVE-90-1: buffered query — S_min (int, text) and R2 (numeric, jsonb)
    // representatives decode from binary results to the text-oracle values.
    [Fact]
    public async Task Live90_1_BinaryBufferedQuery_DecodesSMinAndR2Reps_TextOracle()
    {
        const string sql = """SELECT $1::int, $2::text, $3::numeric, '{"a": 1}'::jsonb""";
        var parameters = new[] { PgParameter.Int32(42), PgParameter.Text("hello"), PgParameter.Numeric(12.345m) };

        var text = await Db.QueryAsync(sql, TextOptions(), parameters);
        var binary = await Db.QueryAsync(sql, BinaryOptions(), parameters);

        Assert.Equal(text.Get<int>(0, 0), binary.Get<int>(0, 0));
        Assert.Equal(text.Get<string>(0, 1), binary.Get<string>(0, 1));
        Assert.Equal(text.Get<decimal>(0, 2), binary.Get<decimal>(0, 2));
        Assert.Equal(text.Get<JsonElement>(0, 3).GetRawText(), binary.Get<JsonElement>(0, 3).GetRawText());
        Assert.Equal(1, binary.Get<JsonElement>(0, 3).GetProperty("a").GetInt32());
    }

    // LIVE-90-1: prepared statement buffered path with the binary option.
    [Fact]
    public async Task Live90_1_BinaryPrepared_DecodesBuffered_TextOracle()
    {
        using var statement = Db.Prepare("SELECT $1::int, $2::text, $3::numeric", PgType.Int32, PgType.Text, PgType.Numeric);
        var parameters = new[] { PgParameter.Int32(7), PgParameter.Text("prepared"), PgParameter.Numeric(9.5m) };

        var text = await statement.QueryAsync(TextOptions(), parameters);
        var binary = await statement.QueryAsync(BinaryOptions(), parameters);

        Assert.Equal(text.Get<int>(0, 0), binary.Get<int>(0, 0));
        Assert.Equal(text.Get<string>(0, 1), binary.Get<string>(0, 1));
        Assert.Equal(text.Get<decimal>(0, 2), binary.Get<decimal>(0, 2));
    }

    // LIVE-90-1: streaming reader — scalar/R2 columns and a complex int[]
    // column (step-3 cohort) decode from binary results to the oracle.
    [Fact]
    public async Task Live90_1_BinaryStreaming_DecodesRepsAndArray_TextOracle()
    {
        const string sql = "SELECT g, g::numeric, to_jsonb(g), ARRAY[g, g + 1] FROM generate_series(1, 3) AS g";

        var textValues = new List<(int, decimal, string, int[])>();
        await using (var textReader = await Db.OpenReaderAsync(sql, TextOptions()))
        {
            while (await textReader.ReadAsync(TestContext.Current.CancellationToken))
                textValues.Add((textReader.Get<int>(0), textReader.Get<decimal>(1),
                    textReader.Get<JsonElement>(2).GetRawText(), textReader.Get(3, PgCodecs.Int32Array)));
        }

        var binaryValues = new List<(int, decimal, string, int[])>();
        await using (var binaryReader = await Db.OpenReaderAsync(sql, BinaryOptions()))
        {
            while (await binaryReader.ReadAsync(TestContext.Current.CancellationToken))
                binaryValues.Add((binaryReader.Get<int>(0), binaryReader.Get<decimal>(1),
                    binaryReader.Get<JsonElement>(2).GetRawText(), binaryReader.Get(3, PgCodecs.Int32Array)));
        }

        // Tuple equality would compare the int[] elements by reference, so
        // compare row-by-row with sequence equality for the array column
        // (live CI evidence: visually identical values reported as differing).
        Assert.Equal(textValues.Count, binaryValues.Count);
        for (int i = 0; i < textValues.Count; i++)
        {
            Assert.Equal(textValues[i].Item1, binaryValues[i].Item1);
            Assert.Equal(textValues[i].Item2, binaryValues[i].Item2);
            Assert.Equal(textValues[i].Item3, binaryValues[i].Item3);
            Assert.Equal(textValues[i].Item4, binaryValues[i].Item4);
        }
        Assert.Equal(new[] { 1, 2, 3 }, binaryValues.Select(static row => row.Item1).ToArray());
        Assert.Equal(new[] { 3, 4 }, binaryValues[2].Item4);
    }

    // LIVE-90-1: complex cohort representative (int array) on the buffered
    // query path, read through the explicit codec.
    [Fact]
    public async Task Live90_1_BinaryBufferedQuery_DecodesComplexArray_TextOracle()
    {
        var parameter = PgCodecs.Int32Array.Bind(new[] { 1, 2, 3 });

        var text = await Db.QueryAsync("SELECT $1", TextOptions(), parameter);
        var binary = await Db.QueryAsync("SELECT $1", BinaryOptions(), parameter);

        Assert.Equal(text.Get(0, 0, PgCodecs.Int32Array), binary.Get(0, 0, PgCodecs.Int32Array));
        Assert.Equal(new[] { 1, 2, 3 }, binary.Get(0, 0, PgCodecs.Int32Array));
    }

    // LIVE-90-2: production pg_catalog fetch for a live-created enum —
    // buffered binary decode, then streaming decode from the warmed
    // per-lifetime cache (see class remarks).
    [Fact]
    public async Task Live90_2_BinaryEnum_ProductionCatalogBufferedAndStreaming()
    {
        var typeName = $"pg_temp.{Fixture.NewTable("mood90")}";
        Db.Execute($"CREATE TYPE {typeName} AS ENUM ('calm', 'wild')");
        var moodType = Db.GetTypeInfo(typeName);
        var codec = PgCodecs.EnumLabel(moodType);
        var sql = $"SELECT 'wild'::{typeName}";

        var text = await Db.QueryAsync(sql, TextOptions());
        Assert.Equal("wild", text.Get(0, 0, codec));

        var binary = await Db.QueryAsync(sql, BinaryOptions());
        Assert.Equal("wild", binary.Get(0, 0, codec));

        await using var reader = await Db.OpenReaderAsync(sql, BinaryOptions());
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal("wild", reader.Get(0, codec));
        Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
    }

    // LIVE-90-2: production pg_catalog fetch for a live-created domain over
    // int — buffered binary decode, then streaming decode from the warmed
    // per-lifetime cache (see class remarks).
    [Fact]
    public async Task Live90_2_BinaryDomain_ProductionCatalogBufferedAndStreaming()
    {
        var typeName = $"pg_temp.{Fixture.NewTable("dom90")}";
        Db.Execute($"CREATE DOMAIN {typeName} AS int CHECK (VALUE > 0)");
        var domainType = Db.GetTypeInfo(typeName);
        var codec = PgCodecs.Domain(domainType, PgCodecs.Int32);
        var sql = $"SELECT 7::{typeName}";

        var text = await Db.QueryAsync(sql, TextOptions());
        Assert.Equal(7, text.Get(0, 0, codec));

        var binary = await Db.QueryAsync(sql, BinaryOptions());
        Assert.Equal(7, binary.Get(0, 0, codec));

        await using var reader = await Db.OpenReaderAsync(sql, BinaryOptions());
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(7, reader.Get(0, codec));
        Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
    }

    // LIVE-90-3: custom codec with an encodeBinary/decodeBinary counterpart
    // pair decodes the live binary result back to the bound value.
    [Fact]
    public async Task Live90_3_CustomCodecWithCounterpart_LiveBinaryDecode()
    {
        var codec = new PgCodec<int>((uint)PgType.Int32,
            static value => value.ToString(CultureInfo.InvariantCulture),
            static text => int.Parse(text, CultureInfo.InvariantCulture),
            encodeBinary: static value =>
            {
                var bytes = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(bytes, value);
                return bytes;
            },
            decodeBinary: static bytes => BinaryPrimitives.ReadInt32BigEndian(bytes));

        var text = await Db.QueryAsync("SELECT $1", TextOptions(), codec.Bind(1234));
        Assert.Equal(1234, text.Get(0, 0, codec));

        var binary = await Db.QueryAsync("SELECT $1", BinaryOptions(), codec.Bind(1234));
        Assert.Equal(1234, binary.Get(0, 0, codec));
    }

    // LIVE-90-3: custom encode-only codec (encodeBinary, no decodeBinary
    // counterpart) refuses the live binary result explicitly while its
    // text path keeps working.
    [Fact]
    public async Task Live90_3_CustomEncodeOnlyCodec_LiveBinaryRefuses()
    {
        var codec = new PgCodec<int>((uint)PgType.Int32,
            static value => value.ToString(CultureInfo.InvariantCulture),
            static text => int.Parse(text, CultureInfo.InvariantCulture),
            encodeBinary: static value =>
            {
                var bytes = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(bytes, value);
                return bytes;
            });

        var text = await Db.QueryAsync("SELECT $1", TextOptions(), codec.Bind(5));
        Assert.Equal(5, text.Get(0, 0, codec));

        var binary = await Db.QueryAsync("SELECT $1", BinaryOptions(), codec.Bind(5));
        Assert.Throws<NotSupportedException>(() => binary.Get(0, 0, codec));
    }
}
