using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace PgInline;

/// <summary>Composable text codecs, with explicit OIDs and invariant scalar
/// formats. The existing scalar PgParameter factories remain binary where supported.</summary>
public static partial class PgCodecs
{
    private static readonly CultureInfo s_invariant = CultureInfo.InvariantCulture;
    private static PgCodec<T> Scalar<T>(PgType type, Func<T, string> encode) =>
        new((uint)type, encode, text => PgScalarCodec.Decode<T>((uint)type, text),
            decodeBinary: bytes => PgScalarCodec.DecodeBinary<T>((uint)type, bytes));

    public static PgCodec<bool> Boolean { get; } = Scalar<bool>(PgType.Boolean, v => v ? "t" : "f");
    public static PgCodec<short> Int16 { get; } = Scalar<short>(PgType.Int16, v => v.ToString(s_invariant));
    public static PgCodec<int> Int32 { get; } = Scalar<int>(PgType.Int32, v => v.ToString(s_invariant));
    public static PgCodec<long> Int64 { get; } = Scalar<long>(PgType.Int64, v => v.ToString(s_invariant));
    public static PgCodec<float> Float32 { get; } = Scalar<float>(PgType.Float32, v => v.ToString("R", s_invariant));
    public static PgCodec<double> Float64 { get; } = Scalar<double>(PgType.Float64, v => v.ToString("R", s_invariant));
    public static PgCodec<decimal> Numeric { get; } = Scalar<decimal>(PgType.Numeric, v => v.ToString(s_invariant));
    public static PgCodec<string> Text { get; } = Scalar<string>(PgType.Text, v => v);
    public static PgCodec<string> Varchar { get; } = Scalar<string>(PgType.Varchar, v => v);
    public static PgCodec<string> Char { get; } = Scalar<string>(PgType.Char, v => v);
    public static PgCodec<Guid> Uuid { get; } = Scalar<Guid>(PgType.Uuid, v => v.ToString("D"));
    public static PgCodec<byte[]> Bytea { get; } = Scalar<byte[]>(PgType.Bytea, v => "\\x" + Convert.ToHexString(v));
    public static PgCodec<uint> Oid { get; } = Scalar<uint>(PgType.Oid, v => v.ToString(s_invariant));
    public static PgCodec<uint> Xid { get; } = Scalar<uint>(PgType.Xid, v => v.ToString(s_invariant));
    public static PgCodec<ulong> Xid8 { get; } = Scalar<ulong>(PgType.Xid8, v => v.ToString(s_invariant));
    public static PgCodec<PgTid> Tid { get; } = Scalar<PgTid>(PgType.Tid, v => FormattableString.Invariant($"({v.Block},{v.Offset})"));
    public static PgCodec<DateOnly> Date { get; } = Scalar<DateOnly>(PgType.Date, v => v.ToString("yyyy-MM-dd", s_invariant));
    public static PgCodec<TimeOnly> Time { get; } = Scalar<TimeOnly>(PgType.Time, v => TimeText(v));
    public static PgCodec<DateTime> Timestamp { get; } = Scalar<DateTime>(PgType.Timestamp, v =>
    {
        if (v.Kind != DateTimeKind.Unspecified) throw new ArgumentException("timestamp requires an unspecified DateTime.");
        CheckMicroseconds(v.Ticks);
        return v.ToString("yyyy-MM-dd HH:mm:ss.ffffff", s_invariant);
    });
    public static PgCodec<DateTimeOffset> TimestampTz { get; } = Scalar<DateTimeOffset>(PgType.TimestampTz, v =>
    {
        CheckMicroseconds(v.Ticks);
        return v.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.ffffffzzz", s_invariant);
    });
    public static PgCodec<PgTimeTz> TimeTz { get; } = Scalar<PgTimeTz>(PgType.TimeTz, v =>
        TimeText(v.Time) + OffsetText(v.Offset));
    public static PgCodec<PgInterval> Interval { get; } = Scalar<PgInterval>(PgType.Interval, v =>
        FormattableString.Invariant($"{v.Months} mons {v.Days} days {v.Microseconds} microseconds"));

    public static PgCodec<JsonElement> Json { get; } =
        new((uint)PgType.Json, v => v.GetRawText(), ParseJson,
            decodeBinary: bytes => PgScalarCodec.DecodeBinary<JsonElement>((uint)PgType.Json, bytes));
    public static PgCodec<JsonElement> Jsonb { get; } =
        new((uint)PgType.Jsonb, v => v.GetRawText(), ParseJson,
            decodeBinary: bytes => PgScalarCodec.DecodeBinary<JsonElement>((uint)PgType.Jsonb, bytes));

    internal static JsonElement ParseJson(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    /// <summary>Caller supplies source-generated or explicitly constructed JSON metadata.
    /// Use the JsonElement codecs for JSON null; BindNull is always SQL NULL.</summary>
    public static PgCodec<T> JsonObject<T>(JsonTypeInfo<T> typeInfo, bool jsonb = true)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        uint oid = (uint)(jsonb ? PgType.Jsonb : PgType.Json);
        return new(oid,
            value => JsonSerializer.Serialize(value, typeInfo),
            DecodeJson,
            decodeBinary: bytes => DecodeJson(PgScalarCodec.DecodeBinaryJsonText(oid, bytes)));

        T DecodeJson(string text)
        {
            T? value = JsonSerializer.Deserialize(text, typeInfo);
            return value is null
                ? throw new FormatException("The JSON value deserialized to null. Use the JsonElement codec.")
                : value;
        }
    }

    /// <summary>Enum labels as text. Binary-format results carry the label
    /// text itself (PostgreSQL enum_send sends the label): reading one
    /// through a result/reader bound to a catalog mapping validates the
    /// label against the mapping and then applies this codec; without a
    /// complete mapping the read refuses explicitly. Text results are
    /// unchanged.</summary>
    public static PgCodec<string> EnumLabel(PgTypeInfo type)
    {
        RequireKind(type, PgTypeKind.Enum);
        return new(type.Oid, value => value, text => text);
    }

    /// <summary>Enum values through caller label conversion. Binary-format
    /// results decode the same way as <see cref="EnumLabel(PgTypeInfo)"/>:
    /// label payload validated against the catalog -> <paramref name="decodeLabel"/>.</summary>
    public static PgCodec<T> Enum<T>(PgTypeInfo type, Func<T, string> encodeLabel, Func<string, T> decodeLabel)
        where T : struct, System.Enum
    {
        RequireKind(type, PgTypeKind.Enum);
        return new(type.Oid, encodeLabel, decodeLabel);
    }

    /// <summary>Bind using the domain OID, letting PostgreSQL enforce its constraints.
    /// PostgreSQL can expose the base OID rather than the domain in RowDescription;
    /// this codec accepts that base OID when reading (text and binary), as does
    /// reading through the base codec directly. Binary-format domain results
    /// carry the base payload: reading one through a result/reader bound to
    /// a catalog mapping (domain OID -> base OID) decodes it through
    /// <paramref name="baseCodec"/> (or refuses explicitly when the mapping
    /// is absent/incomplete, the catalog base differs, or the base itself
    /// cannot be decoded).</summary>
    public static PgCodec<T> Domain<T>(PgTypeInfo type, PgCodec<T> baseCodec)
    {
        RequireKind(type, PgTypeKind.Domain);
        ArgumentNullException.ThrowIfNull(baseCodec);
        if (type.BaseTypeOid != baseCodec.TypeOid) throw new ArgumentException("Domain base OID mismatch.", nameof(baseCodec));
        return new(type.Oid, baseCodec.Encode, baseCodec.Decode) { BinaryBaseCodec = baseCodec };
    }

    private static void RequireKind(PgTypeInfo type, PgTypeKind kind)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Kind != kind || type.Oid == 0) throw new ArgumentException($"Expected PostgreSQL {kind} type.", nameof(type));
    }

    private static void CheckMicroseconds(long ticks)
    {
        if (ticks % 10 != 0) throw new ArgumentException("PostgreSQL has microsecond precision.");
    }

    private static string TimeText(TimeOnly value)
    {
        CheckMicroseconds(value.Ticks);
        return value.ToString("HH:mm:ss.ffffff", s_invariant);
    }

    private static string OffsetText(TimeSpan value)
    {
        if (value.Ticks % TimeSpan.TicksPerSecond != 0 ||
            value.Ticks <= -16 * TimeSpan.TicksPerHour || value.Ticks >= 16 * TimeSpan.TicksPerHour)
            throw new ArgumentOutOfRangeException(nameof(value), "Offset must be whole seconds within ±15:59:59.");
        int seconds = Math.Abs((int)(value.Ticks / TimeSpan.TicksPerSecond));
        return FormattableString.Invariant($"{(value.Ticks < 0 ? "-" : "+")}{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}");
    }
}
