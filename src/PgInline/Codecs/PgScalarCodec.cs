using System.Buffers.Binary;
using System.Globalization;
using System.Text;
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

    private static readonly DateOnly s_dateEpoch = new(2000, 1, 1);
    private static readonly long s_timestampEpochTicks = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).Ticks;

    // Inverse of the binary parameter definitions in PgParameter (fixed-width
    // big-endian integers, microseconds since the PostgreSQL epoch, and the
    // timetz/interval field layouts) and of the COPY-IN binary definitions in
    // BinaryCopyInput (numeric base-10000 digits, raw UTF-8 text/JSON, and the
    // versioned jsonb form) and, for int4[] (OID 1007), the array_send layout
    // parsed by ParseBinaryArray. Types without a binary definition here refuse
    // with NotSupportedException; malformed lengths and ranges refuse with
    // FormatException, mirroring the text decoder above.
    internal static T DecodeBinary<T>(uint oid, ReadOnlySpan<byte> value)
    {
        void Require(ReadOnlySpan<byte> span, int length)
        {
            if (span.Length != length)
                throw new FormatException($"Invalid PostgreSQL binary field length for OID {oid}.");
        }
        long MicrosToTicks(ReadOnlySpan<byte> bytes)
        {
            try { return checked(BinaryPrimitives.ReadInt64BigEndian(bytes) * 10); }
            catch (OverflowException ex) { throw new FormatException("PostgreSQL binary temporal value out of range.", ex); }
        }
        long TimestampTicks(ReadOnlySpan<byte> bytes)
        {
            try { return checked(s_timestampEpochTicks + MicrosToTicks(bytes)); }
            catch (OverflowException ex) { throw new FormatException("PostgreSQL binary timestamp out of range.", ex); }
        }
        TimeOnly DecodeTimeOfDay(long ticks)
        {
            if ((ulong)ticks >= (ulong)TimeSpan.TicksPerDay)
                throw new FormatException("PostgreSQL binary time of day out of range.");
            return TimeOnly.FromTimeSpan(new TimeSpan(ticks));
        }

        object decoded;
        switch ((PgType)oid)
        {
            case PgType.Boolean:
                Require(value, 1);
                decoded = value[0] switch
                {
                    0 => false,
                    1 => true,
                    _ => throw new FormatException("Invalid PostgreSQL boolean.")
                };
                break;
            case PgType.Int16:
                Require(value, 2);
                decoded = BinaryPrimitives.ReadInt16BigEndian(value);
                break;
            case PgType.Int32:
                Require(value, 4);
                decoded = BinaryPrimitives.ReadInt32BigEndian(value);
                break;
            case PgType.Int64:
                Require(value, 8);
                decoded = BinaryPrimitives.ReadInt64BigEndian(value);
                break;
            case PgType.Oid:
            case PgType.Xid:
                Require(value, 4);
                decoded = BinaryPrimitives.ReadUInt32BigEndian(value);
                break;
            case PgType.Xid8:
                Require(value, 8);
                decoded = BinaryPrimitives.ReadUInt64BigEndian(value);
                break;
            case PgType.Float32:
                Require(value, 4);
                decoded = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(value));
                break;
            case PgType.Float64:
                Require(value, 8);
                decoded = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(value));
                break;
            case PgType.Bytea:
                decoded = value.ToArray();
                break;
            case PgType.Uuid:
                Require(value, 16);
                decoded = new Guid(value.ToArray(), bigEndian: true);
                break;
            case PgType.Date:
                decoded = DecodeDate(value);
                break;
            case PgType.Time:
                Require(value, 8);
                decoded = DecodeTimeOfDay(MicrosToTicks(value));
                break;
            case PgType.Timestamp:
                decoded = DecodeTimestamp(value);
                break;
            case PgType.TimestampTz:
                decoded = DecodeTimestampTz(value);
                break;
            case PgType.TimeTz:
                decoded = DecodeTimeTz(value);
                break;
            case PgType.Interval:
                Require(value, 16);
                decoded = new PgInterval(
                    BinaryPrimitives.ReadInt32BigEndian(value.Slice(12)),
                    BinaryPrimitives.ReadInt32BigEndian(value.Slice(8)),
                    BinaryPrimitives.ReadInt64BigEndian(value));
                break;
            case PgType.Tid:
                Require(value, 6);
                decoded = new PgTid(
                    BinaryPrimitives.ReadUInt32BigEndian(value),
                    BinaryPrimitives.ReadUInt16BigEndian(value.Slice(4)));
                break;
            case PgType.Numeric:
                decoded = DecodeNumericBinary(value, oid);
                break;
            case PgType.Text:
            case PgType.Char:
            case PgType.Varchar:
                decoded = StrictUtf8(value, oid);
                break;
            case PgType.Json:
                decoded = PgCodecs.ParseJson(DecodeBinaryJsonText(oid, value));
                break;
            case PgType.Jsonb:
                decoded = PgCodecs.ParseJson(DecodeBinaryJsonText(oid, value));
                break;
            case PgType.Int32Array:
                decoded = DecodeBinaryInt32Array<T>(value, oid);
                break;
            default:
                // Catalog-bound results/readers only (ambient scope set by
                // PgResult/PgRowReader): an enum OID reads as its label and
                // a domain OID as its base payload when the mapping is
                // complete. Without a scope/mapping the previous explicit
                // refusal is unchanged.
                var catalog = PgBinaryCatalogAmbient.Current.Value;
                if (catalog is not null && PgBinaryCatalogDecode.TryDecodeGeneric<T>(oid, value, catalog, 0, out object? catalogDecoded))
                {
                    decoded = catalogDecoded!;
                    break;
                }
                throw new NotSupportedException($"No binary codec for PostgreSQL OID {oid}; read this field in text result format.");
        }
        return decoded is T typed ? typed :
            throw new InvalidCastException($"PostgreSQL OID {oid} cannot be read as {typeof(T).Name}.");

        DateOnly DecodeDate(ReadOnlySpan<byte> span)
        {
            Require(span, 4);
            long dayNumber = (long)s_dateEpoch.DayNumber + BinaryPrimitives.ReadInt32BigEndian(span);
            if (dayNumber < DateOnly.MinValue.DayNumber || dayNumber > DateOnly.MaxValue.DayNumber)
                throw new FormatException("PostgreSQL binary date out of range.");
            return DateOnly.FromDayNumber((int)dayNumber);
        }
        DateTime DecodeTimestamp(ReadOnlySpan<byte> span)
        {
            Require(span, 8);
            long ticks = TimestampTicks(span);
            if ((ulong)ticks > (ulong)DateTime.MaxValue.Ticks)
                throw new FormatException("PostgreSQL binary timestamp out of range.");
            return DateTime.SpecifyKind(new DateTime(ticks), DateTimeKind.Unspecified);
        }
        DateTimeOffset DecodeTimestampTz(ReadOnlySpan<byte> span)
        {
            Require(span, 8);
            long ticks = TimestampTicks(span);
            if ((ulong)ticks > (ulong)DateTime.MaxValue.Ticks)
                throw new FormatException("PostgreSQL binary timestamptz out of range.");
            return new DateTimeOffset(ticks, TimeSpan.Zero);
        }
        PgTimeTz DecodeTimeTz(ReadOnlySpan<byte> span)
        {
            Require(span, 12);
            TimeOnly time = DecodeTimeOfDay(MicrosToTicks(span[..8]));
            long eastSeconds = -(long)BinaryPrimitives.ReadInt32BigEndian(span.Slice(8));
            if (Math.Abs(eastSeconds) > 57_599)
                throw new FormatException("PostgreSQL binary timetz offset out of range.");
            return new PgTimeTz(time, TimeSpan.FromSeconds(eastSeconds));
        }
    }

    private static readonly Encoding s_strictUtf8 = new UTF8Encoding(false, true);

    private static string StrictUtf8(ReadOnlySpan<byte> value, uint oid)
    {
        try { return s_strictUtf8.GetString(value); }
        catch (DecoderFallbackException ex)
        {
            throw new FormatException($"Invalid PostgreSQL binary UTF-8 field for OID {oid}.", ex);
        }
    }

    // Structural parse of the PostgreSQL array_send layout (arrayfuncs.c):
    // int32 ndim, int32 has-null flag, uint32 element OID, per dimension
    // int32 length + int32 lower bound, then per element int32 length
    // (-1 = NULL) + bytes. Element bytes are returned undecoded; callers
    // decode them through the element codec for the payload element OID.
    // Inconsistent ndim/dims/flags/lengths and truncated or trailing data
    // refuse with FormatException.
    internal static (uint ElementOid, PgArrayDimension[] Dimensions, byte[]?[] Elements) ParseBinaryArray(
        ReadOnlySpan<byte> value, uint oid)
    {
        FormatException Bad(string what) =>
            new($"Invalid PostgreSQL binary array field for OID {oid}: {what}.");
        if (value.Length < 12) throw Bad("truncated header");
        int ndim = BinaryPrimitives.ReadInt32BigEndian(value);
        int flags = BinaryPrimitives.ReadInt32BigEndian(value.Slice(4));
        uint elementOid = BinaryPrimitives.ReadUInt32BigEndian(value.Slice(8));
        if (ndim < 0 || ndim > 6) throw Bad("dimension count out of range");
        if (flags is not (0 or 1)) throw Bad("invalid flags");
        if (ndim == 0 && flags != 0) throw Bad("empty array with has-null flag");
        if (value.Length < 12 + 8 * ndim) throw Bad("truncated header");
        var dimensions = new PgArrayDimension[ndim];
        long count = ndim == 0 ? 0 : 1;
        for (int i = 0; i < ndim; i++)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(value.Slice(12 + 8 * i));
            int lowerBound = BinaryPrimitives.ReadInt32BigEndian(value.Slice(16 + 8 * i));
            if (length <= 0) throw Bad("dimension length is not positive");
            try { _ = checked(lowerBound + (length - 1)); }
            catch (OverflowException) { throw Bad("dimension bounds overflow"); }
            count *= length;
            if (count > int.MaxValue) throw Bad("too many elements");
            dimensions[i] = new PgArrayDimension(length, lowerBound);
        }
        var elements = new List<byte[]?>();
        int pos = 12 + 8 * ndim;
        for (long i = 0; i < count; i++)
        {
            if (value.Length - pos < 4) throw Bad("truncated element");
            int length = BinaryPrimitives.ReadInt32BigEndian(value.Slice(pos));
            pos += 4;
            if (length < -1) throw Bad("invalid element length");
            if (length == -1)
            {
                if (flags == 0) throw Bad("NULL element without has-null flag");
                elements.Add(null);
            }
            else
            {
                if (value.Length - pos < length) throw Bad("truncated element");
                elements.Add(value.Slice(pos, length).ToArray());
                pos += length;
            }
        }
        if (pos != value.Length) throw Bad("trailing bytes");
        return (elementOid, dimensions, [.. elements]);
    }

    // Generic binary dispatch for the one built-in array OID in PgType
    // (int4[], 1007 — the payload element OID must be int4/23). Mirrors the
    // PgCodecs.Int32Array text semantics exactly: int[] refuses NULL elements
    // and multidimensional values with InvalidOperationException instead of
    // dropping or flattening them; PgArray<int> carries the full shape.
    private static object DecodeBinaryInt32Array<T>(ReadOnlySpan<byte> value, uint oid)
    {
        var (elementOid, dimensions, elements) = ParseBinaryArray(value, oid);
        if (elementOid != (uint)PgType.Int32)
            throw new NotSupportedException(
                $"No binary codec for PostgreSQL element OID {elementOid} in OID {oid}; use an explicit array codec.");
        var values = new PgValue<int>[elements.Length];
        for (int i = 0; i < elements.Length; i++)
            values[i] = elements[i] is null
                ? PgValue<int>.Null
                : new PgValue<int>(DecodeBinary<int>(elementOid, elements[i]!));
        var array = new PgArray<int>(dimensions, values);
        if (typeof(T) != typeof(int[])) return array;
        if (array.Rank == 0) return Array.Empty<int>();
        if (array.Rank != 1)
            throw new InvalidOperationException(
                "A multidimensional PostgreSQL int4[] result cannot be read as int[]; use the PgArray<int> codec.");
        var result = new int[array.Count];
        for (int i = 0; i < result.Length; i++)
        {
            if (!array.Values[i].HasValue)
                throw new InvalidOperationException(
                    "A PostgreSQL int4[] result containing NULL elements cannot be read as int[]; use the PgArray<int> codec.");
            result[i] = array.Values[i].Value;
        }
        return result;
    }

    // Best-effort binary -> text conversion for known scalar OIDs, used only
    // to populate PgComposite text values after a binary composite decode
    // (typed field reads decode from the retained bytes, never from this
    // text). Returns false for OIDs without a generic conversion and for
    // payloads the scalar decoder refuses; the structural composite/range/
    // array parsers own malformed refusal there.
    internal static bool TryDecodeBinaryToText(uint oid, ReadOnlySpan<byte> value, out string? text)
    {
        text = null;
        try
        {
            text = (PgType)oid switch
            {
                PgType.Boolean => PgCodecs.Boolean.Encode(DecodeBinary<bool>(oid, value)),
                PgType.Int16 => PgCodecs.Int16.Encode(DecodeBinary<short>(oid, value)),
                PgType.Int32 => PgCodecs.Int32.Encode(DecodeBinary<int>(oid, value)),
                PgType.Int64 => PgCodecs.Int64.Encode(DecodeBinary<long>(oid, value)),
                PgType.Oid or PgType.Xid => PgCodecs.Oid.Encode(DecodeBinary<uint>(oid, value)),
                PgType.Xid8 => PgCodecs.Xid8.Encode(DecodeBinary<ulong>(oid, value)),
                PgType.Float32 => PgCodecs.Float32.Encode(DecodeBinary<float>(oid, value)),
                PgType.Float64 => PgCodecs.Float64.Encode(DecodeBinary<double>(oid, value)),
                PgType.Numeric => PgCodecs.Numeric.Encode(DecodeBinary<decimal>(oid, value)),
                PgType.Text or PgType.Char or PgType.Varchar => DecodeBinary<string>(oid, value),
                PgType.Json or PgType.Jsonb => PgCodecs.Json.Encode(DecodeBinary<System.Text.Json.JsonElement>(oid, value)),
                PgType.Bytea => PgCodecs.Bytea.Encode(DecodeBinary<byte[]>(oid, value)),
                PgType.Uuid => PgCodecs.Uuid.Encode(DecodeBinary<Guid>(oid, value)),
                PgType.Date => PgCodecs.Date.Encode(DecodeBinary<DateOnly>(oid, value)),
                PgType.Time => PgCodecs.Time.Encode(DecodeBinary<TimeOnly>(oid, value)),
                PgType.Timestamp => PgCodecs.Timestamp.Encode(DecodeBinary<DateTime>(oid, value)),
                PgType.TimestampTz => PgCodecs.TimestampTz.Encode(DecodeBinary<DateTimeOffset>(oid, value)),
                PgType.TimeTz => PgCodecs.TimeTz.Encode(DecodeBinary<PgTimeTz>(oid, value)),
                PgType.Interval => BinaryIntervalText(DecodeBinary<PgInterval>(oid, value)),
                PgType.Tid => PgCodecs.Tid.Encode(DecodeBinary<PgTid>(oid, value)),
                _ => null
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidOperationException
            or ArgumentException or System.Text.Json.JsonException)
        {
            text = null;
            return false;
        }
        return text is not null;
    }

    // ISO-8601 text the interval text decoder accepts (its pattern is ISO,
    // unlike the human-readable PgCodecs.Interval text encoder).
    private static string BinaryIntervalText(PgInterval value)
    {
        var builder = new StringBuilder("P");
        if (value.Months != 0) builder.Append(value.Months).Append('M');
        if (value.Days != 0) builder.Append(value.Days).Append('D');
        if (value.Microseconds != 0)
        {
            builder.Append('T');
            long seconds = value.Microseconds / 1_000_000;
            long fraction = Math.Abs(value.Microseconds % 1_000_000);
            if (value.Microseconds < 0 && seconds == 0) builder.Append("-0");
            else builder.Append(seconds);
            if (fraction != 0) builder.Append('.').Append(fraction.ToString("D6", s_invariant).TrimEnd('0'));
            builder.Append('S');
        }
        if (builder.Length == 1) builder.Append("0D");
        return builder.ToString();
    }

    // Binary text forms shared by the Json/Jsonb scalar cases and the
    // JsonObject codecs: Json is raw UTF-8 text; Jsonb is one version byte
    // (0x01) followed by UTF-8 text — the definitions BinaryCopyInput uses
    // for binary COPY input.
    internal static string DecodeBinaryJsonText(uint oid, ReadOnlySpan<byte> value)
    {
        if ((PgType)oid == PgType.Jsonb)
        {
            if (value.Length == 0 || value[0] != 1)
                throw new FormatException("Invalid PostgreSQL binary jsonb field: missing or unsupported version byte.");
            value = value[1..];
        }
        return StrictUtf8(value, oid);
    }

    // Inverse of BinaryCopyInput.EncodeNumeric: int16 digit count, int16
    // weight of the first base-10000 digit, uint16 sign (0x4000 = negative),
    // int16 decimal scale, then big-endian base-10000 digits. The value is
    // rebuilt as a decimal string and passed through the text decoder's
    // exactness guard, so binary and text agree digit for digit. PostgreSQL
    // numeric specials (NaN 0xC000, ±Infinity 0xD000/0xF000) have no System.Decimal
    // form and the text decoder cannot express them either: refuse with
    // OverflowException, like an unrepresentable finite value.
    private static decimal DecodeNumericBinary(ReadOnlySpan<byte> value, uint oid)
    {
        if (value.Length < 8)
            throw new FormatException($"Invalid PostgreSQL binary field length for OID {oid}.");
        int ndigits = BinaryPrimitives.ReadInt16BigEndian(value);
        long weight = BinaryPrimitives.ReadInt16BigEndian(value.Slice(2));
        ushort sign = BinaryPrimitives.ReadUInt16BigEndian(value.Slice(4));
        int dscale = BinaryPrimitives.ReadInt16BigEndian(value.Slice(6));
        if (ndigits < 0 || dscale < 0 || value.Length != 8 + 2 * ndigits)
            throw new FormatException($"Invalid PostgreSQL binary numeric field for OID {oid}.");
        switch (sign)
        {
            case 0x0000:
            case 0x4000:
                break;
            case 0xC000:
            case 0xD000:
            case 0xF000:
                if (ndigits != 0)
                    throw new FormatException($"Invalid PostgreSQL binary numeric field for OID {oid}.");
                throw new OverflowException("PostgreSQL numeric special value cannot be represented exactly as System.Decimal.");
            default:
                throw new FormatException($"Invalid PostgreSQL binary numeric sign for OID {oid}.");
        }

        var all = new StringBuilder(4 * ndigits);
        for (int i = 0; i < ndigits; ++i)
        {
            short digit = BinaryPrimitives.ReadInt16BigEndian(value.Slice(8 + 2 * i));
            if ((uint)digit > 9999)
                throw new FormatException($"Invalid PostgreSQL binary numeric digit for OID {oid}.");
            all.Append(digit.ToString("D4", s_invariant));
        }

        string whole, fraction;
        if (ndigits == 0)
        {
            whole = "0";
            fraction = new string('0', dscale);
        }
        else
        {
            long wholeLength = (weight + 1) * 4;
            if (wholeLength <= 0)
            {
                whole = "0";
                fraction = new string('0', (int)-wholeLength) + all;
            }
            else if (wholeLength >= all.Length)
            {
                whole = all.ToString() + new string('0', (int)(wholeLength - all.Length));
                fraction = "";
            }
            else
            {
                whole = all.ToString(0, (int)wholeLength);
                fraction = all.ToString((int)wholeLength, all.Length - (int)wholeLength);
            }
            if (fraction.Length < dscale)
                fraction += new string('0', dscale - fraction.Length);
        }
        string text = (sign == 0x4000 ? "-" : "") + whole +
            (fraction.Length > 0 ? "." + fraction : "");
        return DecodeNumeric(text);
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
