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
    public static PgParameter Inferred(string? value) => FromText(0, value);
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
