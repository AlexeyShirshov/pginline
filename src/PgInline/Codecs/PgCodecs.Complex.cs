using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PgInline;

public static partial class PgCodecs
{
    public static PgCodec<PgArray<T>> Array<T>(PgTypeInfo type, PgCodec<T> element)
    {
        RequireKind(type, PgTypeKind.Array);
        ArgumentNullException.ThrowIfNull(element);
        if (type.ElementOid != element.TypeOid) throw new ArgumentException("Array element OID mismatch.", nameof(element));
        char delimiter = type.Delimiter;
        if (delimiter is '\0' or '{' or '}' or '"' or '\\' || char.IsWhiteSpace(delimiter))
            throw new NotSupportedException("Unsupported array element delimiter.");
        return new(type.Oid, value => EncodeArray(value, element, delimiter),
            text => DecodeArray(text, element, delimiter),
            decodeBinary: bytes => DecodeArrayBinary(bytes, element));
    }

    /// <summary>PostgreSQL <c>int4[]</c> values as a CLR <c>int[]</c>, using the same
    /// text representation as the <see cref="PgArray{T}"/> codec path. Binding an empty
    /// array produces a non-NULL empty <c>int4[]</c>; SQL NULL is bound with
    /// <see cref="PgCodec{T}.BindNull"/> and read through the existing
    /// <see cref="PgValue{T}"/> NULL contract (never as an empty array). Reading a
    /// result that contains a NULL element or has more than one dimension throws
    /// <see cref="InvalidOperationException"/> rather than dropping, substituting or
    /// flattening elements; use the <c>PgArray&lt;int&gt;</c> codec for those shapes.
    /// One-dimensional lower bounds are not retained in a CLR <c>int[]</c>.</summary>
    public static PgCodec<int[]> Int32Array { get; } = CreateInt32ArrayCodec();

    private static PgCodec<int[]> CreateInt32ArrayCodec()
    {
        // A fresh element codec avoids depending on static initialization order
        // between the partial-class files; its text format is Int32's.
        PgCodec<int> element = Scalar<int>(PgType.Int32, v => v.ToString(s_invariant));
        return new((uint)PgType.Int32Array,
            value => EncodeArray(PgArray<int>.FromValues(value), element, ','),
            text => DecodeInt32Array(DecodeArray(text, element, ',')),
            decodeBinary: bytes => DecodeInt32Array(DecodeArrayBinary(bytes, element)));
    }

    private static int[] DecodeInt32Array(PgArray<int> value)
    {
        if (value.Rank == 0) return [];
        if (value.Rank != 1)
            throw new InvalidOperationException(
                "A multidimensional PostgreSQL int4[] result cannot be read as int[]; use the PgArray<int> codec.");
        var values = new int[value.Count];
        for (int i = 0; i < values.Length; i++)
        {
            PgValue<int> element = value.Values[i];
            if (!element.HasValue)
                throw new InvalidOperationException(
                    "A PostgreSQL int4[] result containing NULL elements cannot be read as int[]; use the PgArray<int> codec.");
            values[i] = element.Value;
        }
        return values;
    }

    public static PgCodec<PgRange<T>> Range<T>(PgTypeInfo type, PgCodec<T> element)
    {
        RequireKind(type, PgTypeKind.Range);
        ArgumentNullException.ThrowIfNull(element);
        if (type.RangeSubtypeOid != element.TypeOid) throw new ArgumentException("Range subtype OID mismatch.", nameof(element));
        return new(type.Oid, value => EncodeRange(value, element), text =>
        {
            var reader = new ComplexTextReader(text);
            var range = ReadRange(reader, element);
            reader.Finish();
            return range;
        }, decodeBinary: bytes => DecodeRangeBinary(bytes, element));
    }

    public static PgCodec<PgMultirange<T>> Multirange<T>(PgTypeInfo type, PgCodec<T> element)
    {
        RequireKind(type, PgTypeKind.Multirange);
        ArgumentNullException.ThrowIfNull(element);
        if (type.RangeSubtypeOid != element.TypeOid) throw new ArgumentException("Multirange subtype OID mismatch.", nameof(element));
        return new(type.Oid, value => "{" + string.Join(",", value.Ranges.Select(range => EncodeRange(range, element))) + "}",
            text =>
            {
                var reader = new ComplexTextReader(text);
                reader.Expect('{');
                var ranges = new List<PgRange<T>>();
                if (!reader.Take('}'))
                {
                    do { ranges.Add(ReadRange(reader, element)); } while (reader.Take(','));
                    reader.Expect('}');
                }
                reader.Finish();
                return new PgMultirange<T>(ranges.ToArray());
            }, decodeBinary: bytes => DecodeMultirangeBinary(bytes, element));
    }

    public static PgCodec<PgComposite> Composite(PgTypeInfo type, IReadOnlyList<PgCompositeField> fields)
    {
        RequireKind(type, PgTypeKind.Composite);
        return RecordCodec(type.Oid, fields);
    }

    /// <summary>Decode an anonymous PostgreSQL record using a caller-supplied shape.
    /// PostgreSQL itself does not support binding arbitrary anonymous records.</summary>
    public static PgCodec<PgComposite> Record(IReadOnlyList<PgCompositeField> fields) =>
        RecordCodec((uint)PgType.Record, fields);

    private static PgCodec<PgComposite> RecordCodec(uint oid, IReadOnlyList<PgCompositeField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var shape = System.Array.AsReadOnly(fields.ToArray());
        foreach (var field in shape) ArgumentNullException.ThrowIfNull(field);
        return new(oid, value =>
        {
            if (value.HasBinaryValues) throw new InvalidOperationException(
                "A binary-decoded composite cannot be encoded as PostgreSQL text without field codecs.");
            if (!shape.SequenceEqual(value.Fields)) throw new ArgumentException("Composite shape differs from its codec.", nameof(value));
            return "(" + string.Join(",", value.Values.Select(v => v is null ? "" : Quote(v))) + ")";
        }, text =>
        {
            var reader = new ComplexTextReader(text);
            reader.Expect('(');
            var values = new string?[shape.Count];
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0) reader.Expect(',');
                var token = reader.Token(',', ')', doubledQuotes: true);
                values[i] = token.IsPlainEmpty ? null : token.Text;
            }
            reader.Expect(')');
            reader.Finish();
            return new PgComposite(shape, values);
        }, decodeBinary: bytes => DecodeCompositeBinary(bytes, shape));
    }

    // --- Binary decoders (step-3): inverses of the PostgreSQL *_send layouts
    // documented in .pdca/issue-90/rv3/format-oracle-step3.md. Structural
    // malformed payloads refuse with FormatException; element/field decode
    // goes through the supplied codec, so codecs without a binary decoder
    // (Enum/Domain/custom encode-only) refuse with NotSupportedException
    // exactly as at the top level — including when nested.

    private static int ReadBinaryInt32(ReadOnlySpan<byte> bytes, ref int pos, string what)
    {
        if (bytes.Length - pos < 4) throw new FormatException($"Truncated PostgreSQL binary {what}.");
        int value = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(pos));
        pos += 4;
        return value;
    }

    private static uint ReadBinaryUInt32(ReadOnlySpan<byte> bytes, ref int pos, string what)
    {
        if (bytes.Length - pos < 4) throw new FormatException($"Truncated PostgreSQL binary {what}.");
        uint value = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(pos));
        pos += 4;
        return value;
    }

    private static byte[] ReadBinaryBytes(ReadOnlySpan<byte> bytes, ref int pos, int length, string what)
    {
        if (length < 0) throw new FormatException($"Invalid PostgreSQL binary {what} length.");
        if (bytes.Length - pos < length) throw new FormatException($"Truncated PostgreSQL binary {what}.");
        byte[] value = bytes.Slice(pos, length).ToArray();
        pos += length;
        return value;
    }

    private static PgArray<T> DecodeArrayBinary<T>(byte[] bytes, PgCodec<T> element)
    {
        var (elementOid, dimensions, elements) = PgScalarCodec.ParseBinaryArray(bytes, element.TypeOid);
        if (elementOid != element.TypeOid)
            throw new FormatException(
                $"Binary array element OID {elementOid} does not match the element codec OID {element.TypeOid}.");
        var values = new PgValue<T>[elements.Length];
        for (int i = 0; i < elements.Length; i++)
            values[i] = elements[i] is null
                ? PgValue<T>.Null
                : new PgValue<T>(element.DecodeBinary(elements[i]!));
        return new PgArray<T>(dimensions, values);
    }

    private static PgRange<T> DecodeRangeBinary<T>(byte[] bytes, PgCodec<T> element)
    {
        int pos = 0;
        var range = DecodeRangeBinaryAt(bytes, ref pos, element);
        if (pos != bytes.Length) throw new FormatException("Trailing bytes in PostgreSQL binary range field.");
        return range;
    }

    private static PgRange<T> DecodeRangeBinaryAt<T>(ReadOnlySpan<byte> bytes, ref int pos, PgCodec<T> element)
    {
        if (pos >= bytes.Length) throw new FormatException("Truncated PostgreSQL binary range flags.");
        byte flags = bytes[pos++];
        if ((flags & 0xE0) != 0) throw new FormatException("Reserved bits set in PostgreSQL binary range flags.");
        bool empty = (flags & 0x01) != 0;
        if (empty)
        {
            if (flags != 0x01) throw new FormatException("Inconsistent flags in PostgreSQL binary empty range.");
            return PgRange<T>.Empty;
        }
        bool lowerInclusive = (flags & 0x02) != 0;
        bool upperInclusive = (flags & 0x04) != 0;
        bool lowerInfinite = (flags & 0x08) != 0;
        bool upperInfinite = (flags & 0x10) != 0;
        if (lowerInfinite && lowerInclusive)
            throw new FormatException("Inclusive infinite lower bound in PostgreSQL binary range flags.");
        if (upperInfinite && upperInclusive)
            throw new FormatException("Inclusive infinite upper bound in PostgreSQL binary range flags.");
        return new PgRange<T>(ReadRangeBound(bytes, ref pos, element, lowerInfinite), lowerInclusive,
            ReadRangeBound(bytes, ref pos, element, upperInfinite), upperInclusive);
    }

    private static PgValue<T> ReadRangeBound<T>(ReadOnlySpan<byte> bytes, ref int pos, PgCodec<T> element, bool infinite)
    {
        if (infinite) return PgValue<T>.Null;
        int length = ReadBinaryInt32(bytes, ref pos, "range bound");
        byte[] bound = ReadBinaryBytes(bytes, ref pos, length, "range bound");
        return new PgValue<T>(element.DecodeBinary(bound));
    }

    private static PgMultirange<T> DecodeMultirangeBinary<T>(byte[] bytes, PgCodec<T> element)
    {
        int pos = 0;
        int count = ReadBinaryInt32(bytes, ref pos, "multirange count");
        if (count < 0) throw new FormatException("Negative range count in PostgreSQL binary multirange field.");
        var ranges = new List<PgRange<T>>();
        for (int i = 0; i < count; i++)
        {
            int length = ReadBinaryInt32(bytes, ref pos, "multirange range length");
            byte[] rangeBytes = ReadBinaryBytes(bytes, ref pos, length, "multirange range");
            int inner = 0;
            var range = DecodeRangeBinaryAt(rangeBytes, ref inner, element);
            if (inner != rangeBytes.Length)
                throw new FormatException("Range length mismatch in PostgreSQL binary multirange field.");
            ranges.Add(range);
        }
        if (pos != bytes.Length) throw new FormatException("Trailing bytes in PostgreSQL binary multirange field.");
        return new PgMultirange<T>([.. ranges]);
    }

    private static PgComposite DecodeCompositeBinary(byte[] bytes, IReadOnlyList<PgCompositeField> shape)
    {
        int pos = 0;
        int count = ReadBinaryInt32(bytes, ref pos, "composite field count");
        if (count < 0) throw new FormatException("Negative field count in PostgreSQL binary composite field.");
        if (count != shape.Count)
            throw new FormatException("Field count does not match the composite shape in PostgreSQL binary composite field.");
        var texts = new string?[count];
        var binaries = new byte[]?[count];
        for (int i = 0; i < count; i++)
        {
            uint fieldOid = ReadBinaryUInt32(bytes, ref pos, "composite field OID");
            if (fieldOid != shape[i].TypeOid)
                throw new FormatException(
                    $"Composite field {i} OID {fieldOid} does not match the shape field OID {shape[i].TypeOid}.");
            int length = ReadBinaryInt32(bytes, ref pos, "composite field length");
            if (length < -1) throw new FormatException("Invalid field length in PostgreSQL binary composite field.");
            if (length >= 0)
            {
                byte[] fieldBytes = ReadBinaryBytes(bytes, ref pos, length, "composite field");
                binaries[i] = fieldBytes;
                texts[i] = BinaryFieldText(fieldOid, fieldBytes);
            }
        }
        if (pos != bytes.Length) throw new FormatException("Trailing bytes in PostgreSQL binary composite field.");
        return new PgComposite(shape, texts, binaries);
    }

    // Best-effort generic text for a composite field value (populates
    // PgComposite.Values only): known scalar OIDs, int4[] arrays, and nested
    // records convert recursively; anything else (user range/array/composite
    // OIDs, deferred types) yields null and typed reads use the retained
    // bytes through the caller's field codec instead.
    private static string? BinaryFieldText(uint oid, byte[] bytes)
    {
        if (PgScalarCodec.TryDecodeBinaryToText(oid, bytes, out string? text)) return text;
        if (oid == (uint)PgType.Int32Array) return BinaryInt32ArrayText(bytes);
        if (oid == (uint)PgType.Record) return BinaryRecordText(bytes);
        return null;
    }

    private static string? BinaryInt32ArrayText(byte[] bytes)
    {
        try
        {
            var (elementOid, dimensions, elements) = PgScalarCodec.ParseBinaryArray(bytes, (uint)PgType.Int32Array);
            if (elementOid != (uint)PgType.Int32) return null;
            if (dimensions.Length == 0) return "{}";
            var builder = new StringBuilder();
            if (dimensions.Any(static d => d.LowerBound != 1))
            {
                foreach (var dimension in dimensions)
                    builder.Append('[').Append(dimension.LowerBound.ToString(CultureInfo.InvariantCulture))
                        .Append(':').Append(dimension.UpperBound.ToString(CultureInfo.InvariantCulture)).Append(']');
                builder.Append('=');
            }
            int cursor = 0;
            bool failed = false;
            WriteLevel(0);
            return failed ? null : builder.ToString();

            void WriteLevel(int depth)
            {
                if (failed) return;
                builder.Append('{');
                for (int i = 0; i < dimensions[depth].Length; i++)
                {
                    if (i > 0) builder.Append(',');
                    if (depth + 1 < dimensions.Length) WriteLevel(depth + 1);
                    else
                    {
                        byte[]? element = elements[cursor++];
                        if (element is null) builder.Append("NULL");
                        else if (PgScalarCodec.TryDecodeBinaryToText(elementOid, element, out string? elementText))
                            AppendQuoted(builder, elementText!);
                        else failed = true;
                    }
                    if (failed) return;
                }
                builder.Append('}');
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return null;
        }
    }

    private static string? BinaryRecordText(byte[] bytes)
    {
        try
        {
            int pos = 0;
            int count = ReadBinaryInt32(bytes.AsSpan(), ref pos, "composite field count");
            if (count < 0) return null;
            var texts = new string?[count];
            for (int i = 0; i < count; i++)
            {
                uint fieldOid = ReadBinaryUInt32(bytes.AsSpan(), ref pos, "composite field OID");
                int length = ReadBinaryInt32(bytes.AsSpan(), ref pos, "composite field length");
                if (length < -1) return null;
                if (length >= 0)
                {
                    byte[] fieldBytes = ReadBinaryBytes(bytes.AsSpan(), ref pos, length, "composite field");
                    texts[i] = BinaryFieldText(fieldOid, fieldBytes);
                    if (texts[i] is null) return null;
                }
            }
            if (pos != bytes.Length) return null;
            return "(" + string.Join(",", texts.Select(v => v is null ? "" : Quote(v))) + ")";
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return null;
        }
    }

    private static string EncodeArray<T>(PgArray<T> value, PgCodec<T> element, char delimiter)
    {
        var builder = new StringBuilder();
        if (value.Rank == 0) return "{}";
        if (value.Dimensions.Any(static dimension => dimension.LowerBound != 1))
        {
            foreach (var dimension in value.Dimensions)
                builder.Append('[').Append(dimension.LowerBound.ToString(CultureInfo.InvariantCulture))
                    .Append(':').Append(dimension.UpperBound.ToString(CultureInfo.InvariantCulture)).Append(']');
            builder.Append('=');
        }
        int index = 0;
        WriteLevel(0);
        return builder.ToString();

        void WriteLevel(int depth)
        {
            builder.Append('{');
            for (int i = 0; i < value.Dimensions[depth].Length; i++)
            {
                if (i > 0) builder.Append(delimiter);
                if (depth + 1 < value.Rank) WriteLevel(depth + 1);
                else
                {
                    PgValue<T> item = value.Values[index++];
                    if (item.HasValue) AppendQuoted(builder, element.Encode(item.Value));
                    else builder.Append("NULL");
                }
            }
            builder.Append('}');
        }
    }

    private static PgArray<T> DecodeArray<T>(string text, PgCodec<T> element, char delimiter)
    {
        var reader = new ComplexTextReader(text);
        var declared = new List<PgArrayDimension>();
        while (reader.Take('['))
        {
            if (declared.Count == 6) throw new FormatException("Array rank exceeds six.");
            int lower = reader.Integer();
            reader.Expect(':');
            int upper = reader.Integer();
            reader.Expect(']');
            long length = (long)upper - lower + 1;
            if (length <= 0 || length > int.MaxValue) throw new FormatException("Invalid array dimensions.");
            declared.Add(new PgArrayDimension((int)length, lower));
        }
        if (declared.Count != 0) reader.Expect('=');
        var values = new List<PgValue<T>>();
        int[] dimensions = ReadLevel(0);
        reader.Finish();
        if (declared.Count != 0 && !declared.Select(static d => d.Length).SequenceEqual(dimensions))
            throw new FormatException("Array data does not match declared dimensions.");
        IEnumerable<PgArrayDimension> shape = declared.Count == 0
            ? dimensions.Select(static length => new PgArrayDimension(length)) : declared;
        return new PgArray<T>(shape, values);

        int[] ReadLevel(int depth)
        {
            if (depth >= 6) throw new FormatException("Array rank exceeds six.");
            reader.Expect('{');
            if (reader.Take('}'))
            {
                if (depth != 0) throw new FormatException("Nested empty array dimension.");
                return [];
            }
            bool nested = reader.Peek == '{';
            int[]? child = null;
            int count = 0;
            while (true)
            {
                if ((reader.Peek == '{') != nested) throw new FormatException("Array dimensions are not rectangular.");
                if (nested)
                {
                    int[] next = ReadLevel(depth + 1);
                    if (child is not null && !child.SequenceEqual(next))
                        throw new FormatException("Array dimensions are not rectangular.");
                    child = next;
                }
                else
                {
                    var token = reader.Token(delimiter, '}', doubledQuotes: false, rejectBrace: true);
                    if (token.IsPlainEmpty) throw new FormatException("Empty unquoted array element.");
                    bool isNull = !token.Quoted && !token.Escaped &&
                        string.Equals(token.Text, "NULL", StringComparison.OrdinalIgnoreCase);
                    values.Add(isNull ? PgValue<T>.Null : new PgValue<T>(element.Decode(token.Text)));
                }
                count = checked(count + 1);
                if (reader.Take('}')) break;
                reader.Expect(delimiter);
            }
            var shape = new int[1 + (child?.Length ?? 0)];
            shape[0] = count;
            child?.CopyTo(shape, 1);
            return shape;
        }
    }

    private static string EncodeRange<T>(PgRange<T> value, PgCodec<T> element)
    {
        if (value.IsEmpty) return "empty";
        string lower = value.Lower.HasValue ? Quote(element.Encode(value.Lower.Value)) : "";
        string upper = value.Upper.HasValue ? Quote(element.Encode(value.Upper.Value)) : "";
        return (value.LowerInclusive ? "[" : "(") + lower + "," + upper + (value.UpperInclusive ? "]" : ")");
    }

    private static PgRange<T> ReadRange<T>(ComplexTextReader reader, PgCodec<T> element)
    {
        if (reader.TakeWord("empty")) return PgRange<T>.Empty;
        char open = reader.Read();
        if (open is not ('[' or '(')) throw new FormatException("Expected a PostgreSQL range.");
        var lower = reader.Token(',', ']', doubledQuotes: true, extraStop: ')');
        reader.Expect(',');
        var upper = reader.Token(',', ']', doubledQuotes: true, extraStop: ')');
        char close = reader.Read();
        if (close is not (']' or ')')) throw new FormatException("Invalid range end.");
        return new PgRange<T>(lower.IsPlainEmpty ? PgValue<T>.Null : new(element.Decode(lower.Text)), open == '[',
            upper.IsPlainEmpty ? PgValue<T>.Null : new(element.Decode(upper.Text)), close == ']');
    }

    private static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        AppendQuoted(builder, value);
        return builder.ToString();
    }

    private static void AppendQuoted(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (char ch in value)
        {
            if (ch == '\0') throw new FormatException("PostgreSQL text cannot contain NUL.");
            if (ch is '"' or '\\') builder.Append('\\');
            builder.Append(ch);
        }
        builder.Append('"');
    }

    /// <summary>Reads canonical PostgreSQL text output, not SQL literals.
    /// Each container layer removes only its own quoting/escaping.</summary>
    private sealed class ComplexTextReader
    {
        private readonly string _text;
        private int _position;
        internal ComplexTextReader(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            if (text.Contains('\0')) throw new FormatException("NUL in PostgreSQL type output.");
            _text = text;
        }

        internal char Peek => _position < _text.Length ? _text[_position] : '\0';
        internal char Read() => _position < _text.Length ? _text[_position++] :
            throw new FormatException("Unexpected end of PostgreSQL value.");
        internal bool Take(char ch)
        {
            if (Peek != ch || _position == _text.Length) return false;
            _position++;
            return true;
        }
        internal bool TakeWord(string word)
        {
            if (!_text.AsSpan(_position).StartsWith(word, StringComparison.Ordinal)) return false;
            _position += word.Length;
            return true;
        }
        internal void Expect(char ch)
        {
            if (!Take(ch)) throw new FormatException($"Expected '{ch}' at offset {_position}.");
        }
        internal void Finish()
        {
            if (_position != _text.Length) throw new FormatException("Unexpected trailing PostgreSQL value data.");
        }
        internal int Integer()
        {
            int start = _position;
            if (Peek is '+' or '-') _position++;
            while (char.IsAsciiDigit(Peek)) _position++;
            if (!int.TryParse(_text.AsSpan(start, _position - start), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out int number)) throw new FormatException("Invalid array dimension bound.");
            return number;
        }

        internal ValueToken Token(char stop1, char stop2, bool doubledQuotes, char extraStop = '\0', bool rejectBrace = false)
        {
            bool IsStop(char ch) => ch == stop1 || ch == stop2 || ch == extraStop || ch == '\0';
            bool quoted = Take('"');
            bool escaped = false;
            var builder = new StringBuilder();
            if (quoted)
            {
                while (true)
                {
                    char ch = Read();
                    if (ch == '\\') { builder.Append(Read()); escaped = true; }
                    else if (ch == '"')
                    {
                        if (doubledQuotes && Take('"')) { builder.Append('"'); escaped = true; }
                        else break;
                    }
                    else builder.Append(ch);
                }
                if (!IsStop(Peek)) throw new FormatException("Unexpected text following a quoted field.");
            }
            else
            {
                while (!IsStop(Peek))
                {
                    char ch = Read();
                    if (ch == '\\') { builder.Append(Read()); escaped = true; }
                    else if (ch == '"' || (rejectBrace && ch == '{'))
                        throw new FormatException("Invalid unquoted PostgreSQL field.");
                    else builder.Append(ch);
                }
            }
            return new(builder.ToString(), quoted, escaped);
        }
    }

    private readonly record struct ValueToken(string Text, bool Quoted, bool Escaped)
    {
        internal bool IsPlainEmpty => !Quoted && !Escaped && Text.Length == 0;
    }
}
