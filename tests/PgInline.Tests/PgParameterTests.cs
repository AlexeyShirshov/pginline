using System.Text;
using System.Text.Json;
using Xunit;

namespace PgInline.Tests;

/// <summary>Managed-only parameter factories: no engine required.</summary>
public sealed class PgParameterTests
{
    [Fact]
    public void Null_ByType_IsTextNullWithTypeOid()
    {
        var parameter = PgParameter.Null(PgType.Int32);

        Assert.Equal((uint)PgType.Int32, parameter.TypeOid);
        Assert.Equal(PgFormat.Text, parameter.Format);
        Assert.True(parameter.IsNull);
    }

    [Fact]
    public void Null_ByOid_KeepsOid()
    {
        var parameter = PgParameter.Null(2950u);

        Assert.Equal(2950u, parameter.TypeOid);
        Assert.True(parameter.IsNull);
    }

    [Fact]
    public void Text_ValueAndNull()
    {
        var value = PgParameter.Text("hello");
        Assert.Equal((uint)PgType.Text, value.TypeOid);
        Assert.Equal(PgFormat.Text, value.Format);
        Assert.False(value.IsNull);

        var nullValue = PgParameter.Text(null);
        Assert.Equal((uint)PgType.Text, nullValue.TypeOid);
        Assert.True(nullValue.IsNull);
    }

    [Fact]
    public void Inferred_UsesOidZero()
    {
        Assert.Equal(0u, PgParameter.Inferred("x").TypeOid);
        Assert.True(PgParameter.Inferred(null).IsNull);
    }

    [Fact]
    public void FromText_NullBecomesSqlNull_AndNulIsRejected()
    {
        Assert.True(PgParameter.FromText(PgType.Text, null).IsNull);
        Assert.Throws<ArgumentException>(() => PgParameter.FromText(PgType.Text, "a\0b"));
    }

    [Fact]
    public void FromBinary_RequiresOidAndUsesBinaryFormat()
    {
        Assert.Throws<ArgumentException>(() => PgParameter.FromBinary(0u, new byte[] { 1 }));
        var parameter = PgParameter.FromBinary((uint)PgType.Bytea, new byte[] { 1, 2 });
        Assert.Equal(PgFormat.Binary, parameter.Format);
        Assert.False(parameter.IsNull);
    }

    [Fact]
    public void TypedNulls_CarryTheirTypeOid()
    {
        Assert.True(PgParameter.Boolean(null).IsNull);
        Assert.Equal((uint)PgType.Boolean, PgParameter.Boolean(null).TypeOid);
        Assert.True(PgParameter.Int16(null).IsNull);
        Assert.True(PgParameter.Int32(null).IsNull);
        Assert.True(PgParameter.Int64(null).IsNull);
        Assert.True(PgParameter.Float32(null).IsNull);
        Assert.True(PgParameter.Float64(null).IsNull);
        Assert.True(PgParameter.Numeric(null).IsNull);
        Assert.True(PgParameter.Uuid(null).IsNull);
        Assert.True(PgParameter.Oid(null).IsNull);
        Assert.True(PgParameter.Xid(null).IsNull);
        Assert.True(PgParameter.Xid8(null).IsNull);
        Assert.True(PgParameter.Bytea(null).IsNull);
        Assert.True(PgParameter.Date(null).IsNull);
        Assert.True(PgParameter.Time(null).IsNull);
        Assert.True(PgParameter.Timestamp(null).IsNull);
        Assert.True(PgParameter.TimestampTz(null).IsNull);
        Assert.True(PgParameter.Interval(null).IsNull);
        Assert.True(PgParameter.Tid(null).IsNull);
    }

    [Fact]
    public void TypedValues_AreNotNullAndCarryTypeOid()
    {
        Assert.Equal((uint)PgType.Boolean, PgParameter.Boolean(true).TypeOid);
        Assert.Equal((uint)PgType.Int16, PgParameter.Int16(7).TypeOid);
        Assert.Equal((uint)PgType.Int32, PgParameter.Int32(7).TypeOid);
        Assert.Equal((uint)PgType.Int64, PgParameter.Int64(7).TypeOid);
        Assert.Equal((uint)PgType.Float32, PgParameter.Float32(1.5f).TypeOid);
        Assert.Equal((uint)PgType.Float64, PgParameter.Float64(1.5).TypeOid);
        Assert.Equal((uint)PgType.Numeric, PgParameter.Numeric(1.25m).TypeOid);
        Assert.Equal((uint)PgType.Uuid, PgParameter.Uuid(Guid.NewGuid()).TypeOid);
        Assert.Equal((uint)PgType.Oid, PgParameter.Oid(42u).TypeOid);
        Assert.Equal((uint)PgType.Xid, PgParameter.Xid(42u).TypeOid);
        Assert.Equal((uint)PgType.Xid8, PgParameter.Xid8(42ul).TypeOid);
        Assert.Equal((uint)PgType.Date, PgParameter.Date(new DateOnly(2024, 1, 2)).TypeOid);
        Assert.Equal((uint)PgType.Time, PgParameter.Time(new TimeOnly(3, 4, 5)).TypeOid);
        Assert.False(PgParameter.Int32(0).IsNull);
        Assert.False(PgParameter.Boolean(false).IsNull);
        Assert.False(PgParameter.Bytea([]).IsNull);
    }

    [Fact]
    public void Timestamp_RequiresUnspecifiedKind()
    {
        var unspecified = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
        Assert.False(PgParameter.Timestamp(unspecified).IsNull);
        Assert.Throws<ArgumentException>(() => PgParameter.Timestamp(DateTime.UtcNow));
    }

    [Fact]
    public void Time_SubMicrosecondTicksRejected()
    {
        Assert.Throws<ArgumentException>(() => PgParameter.Time(new TimeOnly(1)));
    }

    [Fact]
    public void TimeTz_OffsetMustBeWholeSecondsWithinRange()
    {
        var valid = new PgTimeTz(new TimeOnly(3, 4, 5), TimeSpan.FromHours(-5));
        Assert.False(PgParameter.TimeTz(valid).IsNull);
        var fractional = new PgTimeTz(new TimeOnly(3, 4, 5), TimeSpan.FromTicks(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PgParameter.TimeTz(fractional));
        var tooLarge = new PgTimeTz(new TimeOnly(3, 4, 5), TimeSpan.FromHours(16));
        Assert.Throws<ArgumentOutOfRangeException>(() => PgParameter.TimeTz(tooLarge));
    }

    [Fact]
    public void IntervalAndTid_ValuesCarryTypeOid()
    {
        Assert.Equal((uint)PgType.Interval, PgParameter.Interval(new PgInterval(2, 3, 4)).TypeOid);
        Assert.Equal((uint)PgType.Tid, PgParameter.Tid(new PgTid(1, 2)).TypeOid);
    }

    [Fact]
    public void Json_NullElementIsSqlNull_ValueIsNot()
    {
        Assert.True(PgParameter.Json(null).IsNull);
        Assert.True(PgParameter.Jsonb(null).IsNull);
        using var document = JsonDocument.Parse("{\"a\":1}");
        Assert.False(PgParameter.Json(document.RootElement).IsNull);
        Assert.Equal((uint)PgType.Jsonb, PgParameter.Jsonb(document.RootElement).TypeOid);
    }

    [Fact]
    public void From_NullCodecRejected()
    {
        Assert.Throws<ArgumentNullException>(() => PgParameter.From<int>(null!, 1));
        Assert.Throws<ArgumentNullException>(() => PgParameter.FromValue<int>(null!, default));
    }

    [Fact]
    public void FromValue_NullValueRoutesToBindNull()
    {
        var parameter = PgParameter.FromValue(PgCodecs.Int32, PgValue<int>.Null);
        Assert.True(parameter.IsNull);
        Assert.Equal((uint)PgType.Int32, parameter.TypeOid);
        Assert.False(PgParameter.From(PgCodecs.Int32, 5).IsNull);
    }

    [Fact]
    public void Int32Array_BindsClrArrayAsInt4ArrayTextParameter()
    {
        var parameter = PgParameter.Int32Array([1, -2, 3]);

        Assert.Equal(1007u, parameter.TypeOid);
        Assert.Equal((uint)PgType.Int32Array, parameter.TypeOid);
        Assert.Equal(PgFormat.Text, parameter.Format);
        Assert.False(parameter.IsNull);
        Assert.Equal("{\"1\",\"-2\",\"3\"}", Encoding.UTF8.GetString(parameter.Payload!));
    }

    [Fact]
    public void Int32Array_IsEquivalentToRichPgArrayBindingPath()
    {
        var richType = new PgTypeInfo(1007u, "pg_catalog", "_int4", PgTypeKind.Array,
            (uint)PgType.Int32, 1007u, 0u, ',', 0u, 0u, 0u, 0u);
        var rich = PgCodecs.Array(richType, PgCodecs.Int32);
        int[] values = [4, 0, -7];

        var viaFactory = PgParameter.Int32Array(values);
        var viaRichPath = rich.Bind(PgArray<int>.FromValues(values));
        var viaCodec = PgCodecs.Int32Array.Bind(values);

        Assert.Equal(viaRichPath.TypeOid, viaFactory.TypeOid);
        Assert.Equal(viaRichPath.Format, viaFactory.Format);
        Assert.Equal(viaRichPath.IsNull, viaFactory.IsNull);
        Assert.Equal(viaRichPath.Payload, viaFactory.Payload);
        Assert.Equal(viaFactory.TypeOid, viaCodec.TypeOid);
        Assert.Equal(viaFactory.Format, viaCodec.Format);
        Assert.Equal(viaFactory.Payload, viaCodec.Payload);
        Assert.Equal(rich.Encode(PgArray<int>.FromValues(values)), PgCodecs.Int32Array.Encode(values));
    }

    [Fact]
    public void Int32Array_EmptyIsNonNullAndNullIsTypedSqlNull()
    {
        var empty = PgParameter.Int32Array([]);
        Assert.False(empty.IsNull);
        Assert.Equal((uint)PgType.Int32Array, empty.TypeOid);
        Assert.Equal(PgFormat.Text, empty.Format);
        Assert.Equal("{}", Encoding.UTF8.GetString(empty.Payload!));

        var richEmpty = PgCodecs.Array(
            new PgTypeInfo(1007u, "pg_catalog", "_int4", PgTypeKind.Array,
                (uint)PgType.Int32, 1007u, 0u, ',', 0u, 0u, 0u, 0u),
            PgCodecs.Int32).Bind(PgArray<int>.Vector());
        Assert.Equal(richEmpty.Payload, empty.Payload);
        Assert.Equal(richEmpty.TypeOid, empty.TypeOid);
        Assert.Equal(richEmpty.Format, empty.Format);

        var sqlNull = PgParameter.Int32Array(null);
        Assert.True(sqlNull.IsNull);
        Assert.Equal((uint)PgType.Int32Array, sqlNull.TypeOid);
        Assert.Null(sqlNull.Payload);

        var codecNull = PgCodecs.Int32Array.BindNull();
        Assert.True(codecNull.IsNull);
        Assert.Equal(sqlNull.TypeOid, codecNull.TypeOid);
        Assert.Equal(sqlNull.Format, codecNull.Format);
    }
}
