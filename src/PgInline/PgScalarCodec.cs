using System.Globalization;
using System.Text.RegularExpressions;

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
            PgType.Numeric => DecodeNumeric(value),
            PgType.Text or PgType.Char or PgType.Varchar or PgType.Bit or PgType.Varbit => value,
            PgType.Json or PgType.Jsonb => PgCodecs.ParseJson(value),
            PgType.Bytea => DecodeBytea(value),
            PgType.Uuid => Guid.ParseExact(value, "D"),
            PgType.Date => DateOnly.ParseExact(value, "yyyy-MM-dd", s_invariant),
            PgType.Time => DecodeTime(value),
            PgType.Timestamp => DecodeTimestamp(value),
            PgType.TimestampTz => DecodeTimestampTz(value),
            PgType.TimeTz => DecodeTimeTz(value),
            PgType.Interval => DecodeInterval(value),
            PgType.Tid => DecodeTid(value),
            _ => throw new NotSupportedException($"No typed codec for PostgreSQL OID {oid}; use GetText.")
        };
        return decoded is T typed ? typed :
            throw new InvalidCastException($"PostgreSQL OID {oid} cannot be read as {typeof(T).Name}.");
    }

    private static decimal DecodeNumeric(string value)
    {
        decimal parsed = decimal.Parse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, s_invariant);
        // decimal.Parse can round excess precision. Never silently lose a
        // PostgreSQL numeric digit; callers can still read the exact raw text.
        if (CanonicalNumeric(value) != CanonicalNumeric(parsed.ToString(s_invariant)))
            throw new OverflowException("PostgreSQL numeric cannot be represented exactly as System.Decimal.");
        return parsed;
    }

    private static string CanonicalNumeric(string value)
    {
        bool negative = value.StartsWith('-');
        if (negative || value.StartsWith('+')) value = value[1..];
        int point = value.IndexOf('.');
        string whole = (point < 0 ? value : value[..point]).TrimStart('0');
        string fraction = point < 0 ? "" : value[(point + 1)..].TrimEnd('0');
        if (whole.Length == 0) whole = "0";
        if (whole == "0" && fraction.Length == 0) negative = false;
        return (negative ? "-" : "") + whole + (fraction.Length > 0 ? "." + fraction : "");
    }

    private static readonly string[] s_timeFormats = ["HH:mm:ss", "HH:mm:ss.FFFFFF"];
    private static readonly string[] s_timestampFormats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFF"];

    private static TimeOnly DecodeTime(string value) =>
        TimeOnly.ParseExact(value, s_timeFormats, s_invariant, DateTimeStyles.None);

    private static DateTime DecodeTimestamp(string value) =>
        DateTime.SpecifyKind(DateTime.ParseExact(value, s_timestampFormats, s_invariant, DateTimeStyles.None),
            DateTimeKind.Unspecified);

    private static DateTimeOffset DecodeTimestampTz(string value)
    {
        TimeSpan offset = ReadOffset(value, 10, out string local);
        return new DateTimeOffset(DecodeTimestamp(local), offset);
    }

    private static PgTimeTz DecodeTimeTz(string value)
    {
        TimeSpan offset = ReadOffset(value, 0, out string local);
        return new PgTimeTz(DecodeTime(local), offset);
    }

    private static TimeSpan ReadOffset(string value, int start, out string local)
    {
        int position = value.Length > start ? value.IndexOfAny(['+', '-'], start) : -1;
        if (position < 0)
            throw new FormatException("Expected a PostgreSQL ISO time zone offset.");
        local = value[..position];
        string[] components = value[(position + 1)..].Split(':');
        if (components.Length < 1 || components.Length > 3 ||
            components.Any(part => part.Length != 2 || !part.All(char.IsAsciiDigit)))
            throw new FormatException("Invalid PostgreSQL time zone offset.");
        int hours = int.Parse(components[0], s_invariant);
        int minutes = components.Length > 1 ? int.Parse(components[1], s_invariant) : 0;
        int seconds = components.Length > 2 ? int.Parse(components[2], s_invariant) : 0;
        if (hours > 15 || minutes > 59 || seconds > 59)
            throw new FormatException("PostgreSQL time zone offset is out of range.");
        return TimeSpan.FromSeconds((hours * 3600 + minutes * 60 + seconds) * (value[position] == '-' ? -1 : 1));
    }

    [GeneratedRegex(@"^P(?:(?<y>-?[0-9]+)Y)?(?:(?<mo>-?[0-9]+)M)?(?:(?<d>-?[0-9]+)D)?(?:T(?:(?<h>-?[0-9]+)H)?(?:(?<mi>-?[0-9]+)M)?(?:(?<s>-?[0-9]+(?:\.[0-9]{1,6})?)S)?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex IntervalPattern();

    private static PgInterval DecodeInterval(string value)
    {
        var match = IntervalPattern().Match(value);
        if (!match.Success || value.Length <= 2 || value.EndsWith('T'))
            throw new FormatException("Typed interval requires a finite PostgreSQL ISO-8601 interval.");
        long Part(string group) => match.Groups[group].Success
            ? long.Parse(match.Groups[group].Value, NumberStyles.AllowLeadingSign, s_invariant) : 0;
        decimal seconds = match.Groups["s"].Success
            ? decimal.Parse(match.Groups["s"].Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, s_invariant)
            : 0;
        // Decimal intermediate avoids overflow in the decomposition of a
        // valid extreme negative 64-bit time interval.
        decimal micros = ((decimal)Part("h") * 3600 + (decimal)Part("mi") * 60 + seconds) * 1_000_000;
        return new PgInterval(checked((int)(Part("y") * 12 + Part("mo"))), checked((int)Part("d")), checked((long)micros));
    }

    private static PgTid DecodeTid(string value)
    {
        if (value.Length < 5 || value[0] != '(' || value[^1] != ')')
            throw new FormatException("Invalid PostgreSQL tid.");
        int comma = value.IndexOf(',');
        if (comma < 2 || comma >= value.Length - 2)
            throw new FormatException("Invalid PostgreSQL tid.");
        return new PgTid(uint.Parse(value.AsSpan(1, comma - 1), NumberStyles.None, s_invariant),
            ushort.Parse(value.AsSpan(comma + 1, value.Length - comma - 2), NumberStyles.None, s_invariant));
    }

    private static byte[] DecodeBytea(string value)
    {
        if (!value.StartsWith("\\x", StringComparison.Ordinal))
            throw new FormatException("Typed bytea requires PostgreSQL bytea_output=hex.");
        return Convert.FromHexString(value.AsSpan(2));
    }
}
