using System.Globalization;

namespace PgInline;

internal static partial class PgScalarCodec
{
    private static readonly CultureInfo s_invariant = CultureInfo.InvariantCulture;

    internal static T Decode<T>(uint oid, string value)
    {
        object decoded = (PgType)oid switch
        {
            PgType.Boolean => value switch { "t" => true, "f" => false, _ => throw new FormatException("Invalid PostgreSQL boolean.") },
            PgType.Int16 => short.Parse(value, NumberStyles.Integer, s_invariant),
            PgType.Int32 => int.Parse(value, NumberStyles.Integer, s_invariant),
            PgType.Int64 => long.Parse(value, NumberStyles.Integer, s_invariant),
            PgType.Oid or PgType.Xid => uint.Parse(value, NumberStyles.None, s_invariant),
            PgType.Xid8 => ulong.Parse(value, NumberStyles.None, s_invariant),
            PgType.Float32 => float.Parse(value, NumberStyles.Float, s_invariant),
            PgType.Float64 => double.Parse(value, NumberStyles.Float, s_invariant),
            PgType.Numeric => decimal.Parse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, s_invariant),
            PgType.Text or PgType.Char or PgType.Varchar => value,
            PgType.Bytea => DecodeBytea(value),
            PgType.Uuid => Guid.ParseExact(value, "D"),
            _ => throw new NotSupportedException($"No typed codec for PostgreSQL OID {oid}; use GetText.")
        };
        return decoded is T typed ? typed :
            throw new InvalidCastException($"PostgreSQL OID {oid} cannot be read as {typeof(T).Name}.");
    }

    private static byte[] DecodeBytea(string value)
    {
        if (!value.StartsWith("\\x", StringComparison.Ordinal))
            throw new FormatException("Typed bytea requires PostgreSQL bytea_output=hex.");
        return Convert.FromHexString(value.AsSpan(2));
    }
}
