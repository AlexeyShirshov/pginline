using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PgInline;

/// <summary>Immutable positional Bind value. The payload is owned by the parameter
/// and is never interpolated into SQL. Binary values must specify an exact OID.</summary>
public sealed class PgParameter
{
    private static readonly UTF8Encoding s_utf8 = new(false, true);
    private const int MaxPayload = 16 * 1024 * 1024;
    internal byte[]? Payload { get; }
    public uint TypeOid { get; }
    public PgFormat Format { get; }
    public bool IsNull => Payload is null;

    private PgParameter(uint oid, PgFormat format, byte[]? payload)
    {
        TypeOid = oid;
        Format = format;
        Payload = payload;
    }

    public static PgParameter Null(PgType type) => Null((uint)type);
    public static PgParameter Null(uint typeOid) => new(typeOid, PgFormat.Text, null);
    public static PgParameter Inferred(string? value) => FromText(0u, value);
    public static PgParameter FromText(PgType type, string? value) => FromText((uint)type, value);
    public static PgParameter FromText(uint typeOid, string? value)
    {
        if (value is null) return Null(typeOid);
        if (value.Contains('\0'))
            throw new ArgumentException("PostgreSQL text cannot contain NUL.", nameof(value));
        if (s_utf8.GetByteCount(value) > MaxPayload)
            throw new ArgumentException("Parameter exceeds the request limit.", nameof(value));
        return new(typeOid, PgFormat.Text, s_utf8.GetBytes(value));
    }

    public static PgParameter FromBinary(PgType type, ReadOnlySpan<byte> value) => FromBinary((uint)type, value);
    public static PgParameter FromBinary(uint typeOid, ReadOnlySpan<byte> value)
    {
        if (typeOid == 0) throw new ArgumentException("A binary parameter needs an explicit OID.", nameof(typeOid));
        if (value.Length > MaxPayload) throw new ArgumentException("Parameter exceeds the request limit.", nameof(value));
        return new(typeOid, PgFormat.Binary, value.ToArray());
    }

    public static PgParameter From<T>(PgCodec<T> codec, T value) =>
        (codec ?? throw new ArgumentNullException(nameof(codec))).Bind(value);
    public static PgParameter FromValue<T>(PgCodec<T> codec, PgValue<T> value) =>
        (codec ?? throw new ArgumentNullException(nameof(codec))).BindValue(value);

    /// <summary>A null CLR nullable element is SQL NULL; JSON null is a JsonElement of kind Null.</summary>
    public static PgParameter Json(System.Text.Json.JsonElement? value) =>
        value.HasValue ? PgCodecs.Json.Bind(value.Value) : Null(PgType.Json);
    public static PgParameter Jsonb(System.Text.Json.JsonElement? value) =>
        value.HasValue ? PgCodecs.Jsonb.Bind(value.Value) : Null(PgType.Jsonb);

    public static PgParameter Text(string? value) => FromText(PgType.Text, value);
    public static PgParameter Bytea(byte[]? value) =>
        value is null ? Null(PgType.Bytea) : FromBinary(PgType.Bytea, value);
    public static PgParameter Boolean(bool? value) => value.HasValue
        ? new((uint)PgType.Boolean, PgFormat.Binary, new byte[] { value.Value ? (byte)1 : (byte)0 })
        : Null(PgType.Boolean);
    public static PgParameter Int16(short? value)
    {
        if (!value.HasValue) return Null(PgType.Int16);
        byte[] bytes = new byte[2];
        BinaryPrimitives.WriteInt16BigEndian(bytes, value.Value);
        return new((uint)PgType.Int16, PgFormat.Binary, bytes);
    }
    public static PgParameter Int32(int? value) => value.HasValue ? Fixed32(PgType.Int32, value.Value) : Null(PgType.Int32);

    /// <summary>Binds a CLR <c>int[]</c> as a PostgreSQL <c>int4[]</c> parameter with
    /// the same type, text format and element data as the <see cref="PgArray{T}"/>
    /// codec path (<see cref="PgCodecs.Int32Array"/>). A null array is a typed SQL
    /// NULL; an empty array is a non-NULL empty <c>int4[]</c>. Multidimensional
    /// values are out of scope; use the <c>PgArray&lt;int&gt;</c> codec for them.</summary>
    public static PgParameter Int32Array(int[]? value) =>
        value is null ? Null(PgType.Int32Array) : PgCodecs.Int32Array.Bind(value);
    public static PgParameter Int64(long? value) => value.HasValue ? Fixed64(PgType.Int64, value.Value) : Null(PgType.Int64);
    public static PgParameter Float32(float? value) => value.HasValue
        ? Fixed32(PgType.Float32, BitConverter.SingleToInt32Bits(value.Value)) : Null(PgType.Float32);
    public static PgParameter Float64(double? value) => value.HasValue
        ? Fixed64(PgType.Float64, BitConverter.DoubleToInt64Bits(value.Value)) : Null(PgType.Float64);
    public static PgParameter Numeric(decimal? value) =>
        FromText(PgType.Numeric, value?.ToString(CultureInfo.InvariantCulture));
    public static PgParameter Uuid(Guid? value) => value.HasValue
        ? new((uint)PgType.Uuid, PgFormat.Binary, value.Value.ToByteArray(bigEndian: true)) : Null(PgType.Uuid);

    public static PgParameter Oid(uint? value) => value.HasValue ? Fixed32(PgType.Oid, unchecked((int)value.Value)) : Null(PgType.Oid);
    public static PgParameter Xid(uint? value) => value.HasValue ? Fixed32(PgType.Xid, unchecked((int)value.Value)) : Null(PgType.Xid);
    public static PgParameter Xid8(ulong? value) => value.HasValue ? Fixed64(PgType.Xid8, unchecked((long)value.Value)) : Null(PgType.Xid8);

    private static readonly DateOnly s_dateEpoch = new(2000, 1, 1);
    private static readonly DateTime s_timestampEpoch = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    public static PgParameter Date(DateOnly? value) => value.HasValue
        ? Fixed32(PgType.Date, value.Value.DayNumber - s_dateEpoch.DayNumber) : Null(PgType.Date);

    public static PgParameter Time(TimeOnly? value) => value.HasValue
        ? Fixed64(PgType.Time, Microseconds(value.Value.Ticks)) : Null(PgType.Time);

    /// <summary>A timestamp without time zone requires an unspecified DateTime.
    /// No implicit time zone conversion or loss of sub-microsecond precision.</summary>
    public static PgParameter Timestamp(DateTime? value)
    {
        if (!value.HasValue) return Null(PgType.Timestamp);
        if (value.Value.Kind != DateTimeKind.Unspecified)
            throw new ArgumentException("timestamp requires DateTimeKind.Unspecified.", nameof(value));
        return Fixed64(PgType.Timestamp, Microseconds(value.Value.Ticks - s_timestampEpoch.Ticks));
    }

    /// <summary>A UTC instant. The original offset is not stored by PostgreSQL.</summary>
    public static PgParameter TimestampTz(DateTimeOffset? value) => value.HasValue
        ? Fixed64(PgType.TimestampTz, Microseconds(value.Value.UtcDateTime.Ticks - s_timestampEpoch.Ticks))
        : Null(PgType.TimestampTz);

    public static PgParameter TimeTz(PgTimeTz? value)
    {
        if (!value.HasValue) return Null(PgType.TimeTz);
        var time = value.Value;
        if (time.Offset.Ticks % TimeSpan.TicksPerSecond != 0 ||
            time.Offset.Ticks <= -16 * TimeSpan.TicksPerHour || time.Offset.Ticks >= 16 * TimeSpan.TicksPerHour)
            throw new ArgumentOutOfRangeException(nameof(value), "timetz offset must be whole seconds within ±15:59:59.");
        byte[] bytes = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(bytes, Microseconds(time.Time.Ticks));
        // PostgreSQL stores the offset in seconds WEST of UTC.
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), checked(-(int)(time.Offset.Ticks / TimeSpan.TicksPerSecond)));
        return new((uint)PgType.TimeTz, PgFormat.Binary, bytes);
    }

    public static PgParameter Interval(PgInterval? value)
    {
        if (!value.HasValue) return Null(PgType.Interval);
        byte[] bytes = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value.Value.Microseconds);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), value.Value.Days);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(12), value.Value.Months);
        return new((uint)PgType.Interval, PgFormat.Binary, bytes);
    }

    public static PgParameter Tid(PgTid? value)
    {
        if (!value.HasValue) return Null(PgType.Tid);
        byte[] bytes = new byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value.Value.Block);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), value.Value.Offset);
        return new((uint)PgType.Tid, PgFormat.Binary, bytes);
    }

    private static long Microseconds(long ticks)
    {
        if (ticks % 10 != 0)
            throw new ArgumentException("PostgreSQL supports microseconds, not sub-microsecond ticks.");
        return ticks / 10;
    }

    private static PgParameter Fixed32(PgType type, int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return new((uint)type, PgFormat.Binary, bytes);
    }
    private static PgParameter Fixed64(PgType type, long value)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return new((uint)type, PgFormat.Binary, bytes);
    }
}
