using System.Text.Json;
using Xunit;

namespace PgInline.Tests;

/// <summary>Built-in scalar text codecs: encode/decode without an engine.</summary>
public sealed class ScalarCodecTests
{
    [Fact]
    public void Boolean_EncodesPostgreSqlText()
    {
        Assert.Equal("t", PgCodecs.Boolean.Encode(true));
        Assert.Equal("f", PgCodecs.Boolean.Encode(false));
        Assert.True(PgCodecs.Boolean.Decode("t"));
        Assert.False(PgCodecs.Boolean.Decode("f"));
    }

    [Fact]
    public void Integers_EncodeInvariantDecimal()
    {
        Assert.Equal("-42", PgCodecs.Int32.Encode(-42));
        Assert.Equal("9223372036854775807", PgCodecs.Int64.Encode(long.MaxValue));
        Assert.Equal("7", PgCodecs.Int16.Encode(7));
        Assert.Equal(-42, PgCodecs.Int32.Decode("-42"));
        Assert.Equal(long.MaxValue, PgCodecs.Int64.Decode("9223372036854775807"));
    }

    [Fact]
    public void FloatingPoint_RoundTrips()
    {
        Assert.Equal("1.5", PgCodecs.Float64.Encode(1.5));
        Assert.Equal(1.5, PgCodecs.Float64.Decode("1.5"));
        Assert.Equal(-0.25f, PgCodecs.Float32.Decode(PgCodecs.Float32.Encode(-0.25f)));
    }

    [Fact]
    public void NumericAndText_EncodeInvariant()
    {
        Assert.Equal("123.45", PgCodecs.Numeric.Encode(123.45m));
        Assert.Equal(123.45m, PgCodecs.Numeric.Decode("123.45"));
        Assert.Equal("abc", PgCodecs.Text.Encode("abc"));
        Assert.Equal("abc", PgCodecs.Text.Decode("abc"));
    }

    [Fact]
    public void Uuid_UsesCanonicalText()
    {
        var value = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        Assert.Equal("00112233-4455-6677-8899-aabbccddeeff", PgCodecs.Uuid.Encode(value));
        Assert.Equal(value, PgCodecs.Uuid.Decode("00112233-4455-6677-8899-aabbccddeeff"));
    }

    [Fact]
    public void Bytea_UsesHexFormat()
    {
        Assert.Equal("\\x00FF", PgCodecs.Bytea.Encode(new byte[] { 0, 255 }));
        Assert.Equal(new byte[] { 0, 255 }, PgCodecs.Bytea.Decode("\\x00FF"));
    }

    [Fact]
    public void Tid_RoundTrips()
    {
        var tid = new PgTid(3, 7);
        Assert.Equal("(3,7)", PgCodecs.Tid.Encode(tid));
        Assert.Equal(tid, PgCodecs.Tid.Decode("(3,7)"));
    }

    [Fact]
    public void Date_RoundTrips()
    {
        var date = new DateOnly(2024, 2, 29);
        Assert.Equal("2024-02-29", PgCodecs.Date.Encode(date));
        Assert.Equal(date, PgCodecs.Date.Decode("2024-02-29"));
    }

    [Fact]
    public void Interval_EncodesVerboseTextAndDecodesIso8601()
    {
        var interval = new PgInterval(2, 3, 4_000_005);
        Assert.Equal("2 mons 3 days 4000005 microseconds", PgCodecs.Interval.Encode(interval));
        Assert.Equal(interval, PgCodecs.Interval.Decode("P2M3DT4.000005S"));
        Assert.Throws<FormatException>(() => PgCodecs.Interval.Decode("2 mons 3 days 4000005 microseconds"));
    }

    [Fact]
    public void Timestamp_RoundTripsUnspecified()
    {
        var value = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Unspecified).AddTicks(123_450);
        var decoded = PgCodecs.Timestamp.Decode(PgCodecs.Timestamp.Encode(value));
        Assert.Equal(value, decoded);
        Assert.Equal(DateTimeKind.Unspecified, decoded.Kind);
    }

    [Fact]
    public void Timestamp_EncodeRejectsUtcKind()
    {
        Assert.Throws<ArgumentException>(() => PgCodecs.Timestamp.Encode(DateTime.UtcNow));
    }

    [Fact]
    public void Time_RoundTrips()
    {
        var value = new TimeOnly(3, 4, 5).Add(TimeSpan.FromTicks(123_450));
        Assert.Equal(value, PgCodecs.Time.Decode(PgCodecs.Time.Encode(value)));
    }

    [Fact]
    public void CodecTypeOidsMatchPgType()
    {
        Assert.Equal((uint)PgType.Boolean, PgCodecs.Boolean.TypeOid);
        Assert.Equal((uint)PgType.Int32, PgCodecs.Int32.TypeOid);
        Assert.Equal((uint)PgType.Text, PgCodecs.Text.TypeOid);
        Assert.Equal((uint)PgType.Uuid, PgCodecs.Uuid.TypeOid);
        Assert.Equal((uint)PgType.Interval, PgCodecs.Interval.TypeOid);
        Assert.Equal((uint)PgType.Jsonb, PgCodecs.Jsonb.TypeOid);
    }

    [Fact]
    public void Bind_ProducesTypedParameter()
    {
        var bound = PgCodecs.Int32.Bind(5);
        Assert.Equal((uint)PgType.Int32, bound.TypeOid);
        Assert.False(bound.IsNull);
        Assert.True(PgCodecs.Int32.BindNull().IsNull);
    }

    [Fact]
    public void JsonCodec_PreservesRawText()
    {
        using var document = JsonDocument.Parse("{\"a\":1}");
        var element = document.RootElement.Clone();
        Assert.Equal("{\"a\":1}", PgCodecs.Json.Encode(element));
        var decoded = PgCodecs.Jsonb.Decode("{\"a\":1}");
        Assert.Equal(1, decoded.GetProperty("a").GetInt32());
    }

    [Fact]
    public void PgValue_NullSemantics()
    {
        Assert.False(default(PgValue<int>).HasValue);
        Assert.False(PgValue<int>.Null.HasValue);
        Assert.Throws<InvalidOperationException>(() => _ = PgValue<int>.Null.Value);
        PgValue<int> wrapped = 42;
        Assert.True(wrapped.HasValue);
        Assert.Equal(42, wrapped.Value);
        Assert.Throws<ArgumentNullException>(() => new PgValue<string>(null!));
    }
}
