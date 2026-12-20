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
            text => DecodeArray(text, element, delimiter));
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
            text => DecodeInt32Array(DecodeArray(text, element, ',')));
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
        });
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
            });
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
        });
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
