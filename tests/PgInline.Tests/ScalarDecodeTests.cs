using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace PgInline.Tests;

/// <summary>Scalar decode error paths, synthetic PgResult reads, codec factories/custom codecs.</summary>
public sealed class ScalarDecodeTests
{
    [Fact]
    public void Decode_BooleanRejectsNonPostgreSqlText()
    {
        Assert.Throws<FormatException>(() => PgCodecs.Boolean.Decode("yes"));
        Assert.Throws<FormatException>(() => PgCodecs.Int32.Decode("abc"));
        Assert.Throws<OverflowException>(() => PgCodecs.Int64.Decode("99999999999999999999"));
        Assert.Throws<FormatException>(() => PgCodecs.Uuid.Decode("not-a-guid"));
    }

    [Fact]
    public void Decode_NumericExactness()
    {
        Assert.Equal(1.23m, PgCodecs.Numeric.Decode("1.2300"));
        Assert.Equal(0m, PgCodecs.Numeric.Decode("-0.000"));
        Assert.Equal(123m, PgCodecs.Numeric.Decode("+00123"));
        Assert.Throws<OverflowException>(() =>
            PgCodecs.Numeric.Decode("123456789012345678901234567890.5"));
    }

    [Fact]
    public void Decode_ByteaRequiresHexPrefix()
    {
        Assert.Throws<FormatException>(() => PgCodecs.Bytea.Decode("00FF"));
        Assert.Equal(new byte[] { 0xDE, 0xAD }, PgCodecs.Bytea.Decode("\\xDEAD"));
    }

    [Fact]
    public void Decode_DateTimeRejectMalformed()
    {
        Assert.Throws<FormatException>(() => PgCodecs.Date.Decode("2024-13-01"));
        Assert.Throws<FormatException>(() => PgCodecs.Time.Decode("25:00:00"));
        Assert.Throws<FormatException>(() => PgCodecs.Timestamp.Decode("2024-01-02"));
    }

    [Fact]
    public void Decode_TimestampTzOffsets()
    {
        var decoded = PgCodecs.TimestampTz.Decode("2024-01-02 03:04:05.25+05:30");
        Assert.Equal(TimeSpan.FromMinutes(330), decoded.Offset);
        Assert.Throws<FormatException>(() => PgCodecs.TimestampTz.Decode("2024-01-02 03:04:05"));
        Assert.Throws<FormatException>(() => PgCodecs.TimestampTz.Decode("2024-01-02 03:04:05+16:00"));
        Assert.Throws<FormatException>(() => PgCodecs.TimestampTz.Decode("2024-01-02 03:04:05+5:30"));
    }

    [Fact]
    public void Decode_TimeTzRoundTrips()
    {
        var value = new PgTimeTz(new TimeOnly(3, 4, 5), TimeSpan.FromMinutes(-330));
        Assert.Equal(value, PgCodecs.TimeTz.Decode(PgCodecs.TimeTz.Encode(value)));
    }

    [Fact]
    public void Decode_IntervalIso8601Variants()
    {
        Assert.Equal(new PgInterval(14, 3, 4_000_000), PgCodecs.Interval.Decode("P1Y2M3DT4S"));
        Assert.Equal(new PgInterval(-14, -3, -4_000_000), PgCodecs.Interval.Decode("P-1Y-2M-3DT-4S"));
        Assert.Throws<FormatException>(() => PgCodecs.Interval.Decode("P"));
        Assert.Throws<FormatException>(() => PgCodecs.Interval.Decode("PT"));
    }

    [Theory]
    [InlineData("1,2")]
    [InlineData("(1)")]
    [InlineData("(1,2")]
    [InlineData("(-1,2)")]
    [InlineData("(1,-2)")]
    public void Decode_TidRejectsMalformed(string text)
    {
        Assert.ThrowsAny<FormatException>(() => PgCodecs.Tid.Decode(text));
    }

    [Fact]
    public void Decode_UnsupportedOidViaResultThrows()
    {
        var result = SyntheticResult((uint)PgType.Text, "hello");
        Assert.Equal("hello", result.Get<string>(0, 0));
        Assert.Throws<InvalidCastException>(() => result.Get<int>(0, 0));
    }

    [Fact]
    public void Result_GetNullThrowsAndGetNullableReturnsNull()
    {
        var result = SyntheticResult((uint)PgType.Int32, null);
        Assert.Throws<InvalidOperationException>(() => result.Get<int>(0, 0));
        Assert.Null(result.GetNullable<int>(0, 0));
        Assert.True(result.GetValue(0, 0, PgCodecs.Int32).HasValue == false);
    }

    [Fact]
    public void Result_GetValueCodecOidMismatchThrows()
    {
        var result = SyntheticResult((uint)PgType.Text, "x");
        Assert.Throws<InvalidCastException>(() => result.GetValue(0, 0, PgCodecs.Int32));
        Assert.Throws<ArgumentNullException>(() => result.GetValue<int>(0, 0, null!));
    }

    [Theory]
    [InlineData("INSERT 0 3", 3L)]
    [InlineData("UPDATE 2", 2L)]
    [InlineData("DELETE 1", 1L)]
    [InlineData("COPY 5", 5L)]
    [InlineData("SELECT 1", null)]
    [InlineData("INSERT", null)]
    [InlineData("INSERT 0 x", null)]
    [InlineData("", null)]
    public void Result_AffectedRowsParsesCommandTags(string tag, long? expected)
    {
        var result = new PgResult([], []) { CommandTag = tag };
        if (expected is null)
            Assert.Null(result.AffectedRows);
        else
            Assert.Equal(expected.Value, result.AffectedRows);
    }

    [Fact]
    public void EnumLabelCodec_IdentityAfterKindValidation()
    {
        var codec = PgCodecs.EnumLabel(TestTypeInfo.Enum());
        Assert.Equal(9001u, codec.TypeOid);
        Assert.Equal("happy", codec.Decode(codec.Encode("happy")));
        Assert.Throws<ArgumentException>(() =>
            PgCodecs.EnumLabel(TestTypeInfo.Base((uint)PgType.Text, "text")));
        Assert.Throws<ArgumentNullException>(() => PgCodecs.EnumLabel(null!));
    }

    [Fact]
    public void EnumCodec_UsesCallerLabelMapping()
    {
        var codec = PgCodecs.Enum<TestMood>(TestTypeInfo.Enum(), m => m.ToString().ToLowerInvariant(),
            text => Enum.Parse<TestMood>(text, ignoreCase: true));
        Assert.Equal("sad", codec.Encode(TestMood.Sad));
        Assert.Equal(TestMood.Happy, codec.Decode("happy"));
        Assert.Throws<ArgumentException>(() =>
            PgCodecs.Enum<TestMood>(TestTypeInfo.Base(9002, "x"), m => "", _ => default));
    }

    private enum TestMood
    {
        Happy,
        Sad,
    }

    [Fact]
    public void DomainCodec_ValidatesBaseOid()
    {
        var codec = PgCodecs.Domain(TestTypeInfo.Domain(9003, (uint)PgType.Int32), PgCodecs.Int32);
        Assert.Equal(9003u, codec.TypeOid);
        Assert.Equal("42", codec.Encode(42));
        Assert.Throws<ArgumentException>(() =>
            PgCodecs.Domain(TestTypeInfo.Domain(9003, (uint)PgType.Int64), PgCodecs.Int32));
        Assert.Throws<ArgumentNullException>(() =>
            PgCodecs.Domain<int>(TestTypeInfo.Domain(9003, (uint)PgType.Int32), null!));
    }

    [Fact]
    public void JsonObjectCodec_RejectsJsonNull()
    {
        var codec = PgCodecs.JsonObject(TestJsonContext.Default.ListInt32);
        Assert.Equal("[1,2]", codec.Encode([1, 2]));
        Assert.Equal(new[] { 1, 2 }, codec.Decode("[1,2]"));
        Assert.Throws<FormatException>(() => codec.Decode("null"));
        Assert.Equal((uint)PgType.Json, PgCodecs.JsonObject(TestJsonContext.Default.ListInt32, jsonb: false).TypeOid);
    }

    [Fact]
    public void CustomCodec_ValidationBranches()
    {
        Assert.Throws<ArgumentException>(() => new PgCodec<int>(0, v => "x", _ => 0));
        Assert.Throws<ArgumentNullException>(() => new PgCodec<int>(23, null!, _ => 0));
        Assert.Throws<ArgumentNullException>(() => new PgCodec<int>(23, _ => "x", null!));
        var nullReturning = new PgCodec<int>(23, _ => null!, _ => 0);
        Assert.Throws<InvalidOperationException>(() => nullReturning.Encode(1));
        var nulReturning = new PgCodec<int>(23, _ => "a\0b", _ => 0);
        Assert.Throws<FormatException>(() => nulReturning.Encode(1));
        var nullBinary = new PgCodec<int>(23, v => "x", _ => 0, _ => null!);
        Assert.Throws<InvalidOperationException>(() => nullBinary.Bind(1));
        Assert.Throws<ArgumentNullException>(() => PgCodecs.Text.Encode(null!));
        Assert.Throws<ArgumentNullException>(() => PgCodecs.Text.Decode(null!));
    }

    [Fact]
    public void Parameter_OversizePayloadsRejected()
    {
        Assert.Throws<ArgumentException>(() =>
            PgParameter.Text(new string('x', 16 * 1024 * 1024 + 1)));
        Assert.Throws<ArgumentException>(() =>
            PgParameter.FromBinary((uint)PgType.Bytea, new byte[16 * 1024 * 1024 + 1]));
    }

    [Fact]
    public void Parameter_TemporalEdges()
    {
        Assert.False(PgParameter.Date(new DateOnly(1999, 12, 31)).IsNull);
        Assert.False(PgParameter.TimestampTz(new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(2))).IsNull);
        var edge = new PgTimeTz(new TimeOnly(0, 0, 0), new TimeSpan(15, 59, 59));
        Assert.False(PgParameter.TimeTz(edge).IsNull);
        Assert.False(PgParameter.Interval(new PgInterval(-2, -3, -4)).IsNull);
    }

    [Fact]
    public void Decode_TimeAndTimestampWithoutFraction()
    {
        Assert.Equal(new TimeOnly(3, 4, 5), PgCodecs.Time.Decode("03:04:05"));
        Assert.Equal(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Unspecified),
            PgCodecs.Timestamp.Decode("2024-01-02 03:04:05"));
    }

    [Fact]
    public void Decode_TimestampTzOffsetShapes()
    {
        Assert.Equal(TimeSpan.FromHours(5), PgCodecs.TimestampTz.Decode("2024-01-02 03:04:05+05").Offset);
        // DateTimeOffset requires whole-minute offsets; second-precision zone
        // offsets from this decoder surface as ArgumentException.
        Assert.Throws<ArgumentException>(() => PgCodecs.TimestampTz.Decode("2024-01-02 03:04:05.5+05:30:15"));
        Assert.Equal(TimeSpan.FromHours(-8), PgCodecs.TimestampTz.Decode("2024-01-02 03:04:05-08").Offset);
        Assert.Throws<FormatException>(() => PgCodecs.TimeTz.Decode("03:04:05+16:00"));
        Assert.Throws<FormatException>(() => PgCodecs.TimeTz.Decode("03:04:05"));
    }

    [Fact]
    public void Decode_NumericCanonicalForms()
    {
        Assert.Equal(123.45m, PgCodecs.Numeric.Decode("+00123.4500"));
        Assert.Equal(0.5m, PgCodecs.Numeric.Decode("000.5"));
        Assert.Equal(0m, PgCodecs.Numeric.Decode("-0"));
        Assert.Equal(100m, PgCodecs.Numeric.Decode("100."));
        Assert.Throws<FormatException>(() => PgCodecs.Numeric.Decode("1e5"));
    }

    [Fact]
    public void Decode_ByteaAndGuidRejectMalformed()
    {
        Assert.Throws<FormatException>(() => PgCodecs.Bytea.Decode("\\xZZ"));
        Assert.Throws<FormatException>(() => PgCodecs.Bytea.Decode("\\x0F0"));
        Assert.Throws<FormatException>(() => PgCodecs.Uuid.Decode("{00112233-4455-6677-8899-aabbccddeeff}"));
        Assert.Throws<FormatException>(() => PgCodecs.Float64.Decode("abc"));
    }

    [Fact]
    public void Result_UnknownOidThrowsNotSupported()
    {
        var result = SyntheticResult(999999, "anything");
        Assert.Throws<NotSupportedException>(() => result.Get<string>(0, 0));
    }

    private static PgResult SyntheticResult(uint oid, string? value) => new(
        ["col"],
        [[value]])
    {
        Fields = [new PgField("col", oid, 0, 0, -1, -1, PgFormat.Text)],
    };
}

[JsonSerializable(typeof(List<int>))]
internal sealed partial class TestJsonContext : JsonSerializerContext;
