using System.Buffers.Binary;
using System.Globalization;

namespace PgInline.Interop;

/// <summary>Generate PostgreSQL binary COPY data lazily; at most one row is
/// encoded at once, and native CopyData messages carry bounded fragments.</summary>
internal sealed class BinaryCopyInput : IDisposable
{
    private const int MaxRow = 16 * 1024 * 1024;
    private readonly uint[] _types;
    private readonly IEnumerable<PgParameter[]> _rows;
    private IEnumerator<PgParameter[]>? _enumerator;
    private byte[] _current = [80, 71, 67, 79, 80, 89, 10, 255, 13, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    private int _offset;
    private bool _trailer, _finished;

    internal BinaryCopyInput(uint[] types, IEnumerable<PgParameter[]> rows)
    {
        _types = types;
        _rows = rows;
    }

    internal int Read(Memory<byte> destination, CancellationToken token)
    {
        int written = 0;
        while (written < destination.Length)
        {
            token.ThrowIfCancellationRequested();
            if (_offset == _current.Length)
            {
                if (_finished) break;
                if (_trailer) { _finished = true; break; }
                _enumerator ??= _rows.GetEnumerator();
                if (!_enumerator.MoveNext())
                {
                    // Enumeration/disposal failure must reach CopyFail before
                    // the backend can commit, not be hidden after completion.
                    Dispose();
                    _current = [255, 255];
                    _trailer = true;
                }
                else _current = EncodeRow(_enumerator.Current);
                _offset = 0;
            }
            int n = Math.Min(destination.Length - written, _current.Length - _offset);
            _current.AsMemory(_offset, n).CopyTo(destination[written..]);
            written += n;
            _offset += n;
        }
        return written;
    }

    private byte[] EncodeRow(PgParameter[] row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Length != _types.Length) throw new ArgumentException("Binary COPY row column count mismatch.");
        using var buffer = new MemoryStream();
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt16BigEndian(header, checked((short)row.Length));
        buffer.Write(header[..2]);
        for (int i = 0; i < row.Length; ++i)
        {
            var parameter = row[i] ?? throw new ArgumentException("Binary COPY requires explicit typed NULL parameters.");
            if (parameter.TypeOid != _types[i])
                throw new ArgumentException($"Binary COPY row column {i} has OID {parameter.TypeOid}; expected {_types[i]}.");
            byte[]? bytes = BinaryValue(parameter);
            if ((long)buffer.Length + 4 + (bytes?.Length ?? 0) > MaxRow)
                throw new ArgumentException("Binary COPY row exceeds 16 MiB. Use the raw stream API for larger values.");
            BinaryPrimitives.WriteInt32BigEndian(header, bytes?.Length ?? -1);
            buffer.Write(header);
            if (bytes is not null) buffer.Write(bytes);
        }
        return buffer.ToArray();
    }

    private static byte[]? BinaryValue(PgParameter parameter)
    {
        var payload = parameter.Payload;
        if (payload is null || parameter.Format == PgFormat.Binary) return payload;
        return (PgType)parameter.TypeOid switch
        {
            PgType.Text or PgType.Char or PgType.Varchar or PgType.Json => payload,
            PgType.Jsonb => [1, .. payload],
            PgType.Numeric => EncodeNumeric(System.Text.Encoding.UTF8.GetString(payload)),
            _ => throw new NotSupportedException($"OID {parameter.TypeOid} requires an explicit binary parameter for typed COPY.")
        };
    }

    // PostgreSQL numeric's binary representation uses base-10000 digits,
    // a signed weight and decimal scale. Retain the decimal factory's scale.
    private static byte[] EncodeNumeric(string text)
    {
        decimal value = PgScalarCodec.Decode<decimal>((uint)PgType.Numeric, text);
        string canonical = value.ToString(CultureInfo.InvariantCulture);
        bool negative = canonical.StartsWith('-');
        if (negative) canonical = canonical[1..];
        int point = canonical.IndexOf('.');
        string whole = point < 0 ? canonical : canonical[..point];
        string fraction = point < 0 ? "" : canonical[(point + 1)..];
        int leftPad = (4 - whole.Length % 4) % 4;
        int rightPad = (4 - fraction.Length % 4) % 4;
        string all = new string('0', leftPad) + whole + fraction + new string('0', rightPad);
        var digits = new List<short>();
        for (int i = 0; i < all.Length; i += 4)
            digits.Add(short.Parse(all.AsSpan(i, 4), NumberStyles.None, CultureInfo.InvariantCulture));
        int weight = (whole.Length + leftPad) / 4 - 1;
        while (digits.Count != 0 && digits[0] == 0) { digits.RemoveAt(0); weight--; }
        while (digits.Count != 0 && digits[^1] == 0) digits.RemoveAt(digits.Count - 1);
        byte[] result = new byte[8 + 2 * digits.Count];
        BinaryPrimitives.WriteInt16BigEndian(result, (short)digits.Count);
        BinaryPrimitives.WriteInt16BigEndian(result.AsSpan(2), (short)(digits.Count == 0 ? 0 : weight));
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4), (ushort)(negative && digits.Count != 0 ? 0x4000 : 0));
        BinaryPrimitives.WriteInt16BigEndian(result.AsSpan(6), (short)fraction.Length);
        for (int i = 0; i < digits.Count; ++i)
            BinaryPrimitives.WriteInt16BigEndian(result.AsSpan(8 + 2 * i), digits[i]);
        return result;
    }

    public void Dispose()
    {
        var enumerator = _enumerator;
        _enumerator = null;
        enumerator?.Dispose();
    }
}
