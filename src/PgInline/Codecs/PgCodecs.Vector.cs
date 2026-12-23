using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PgInline;

/// <summary>A sparse vector with strictly increasing zero-based indices,
/// finite nonzero float values and a positive logical dimension.</summary>
public sealed class PgSparseVector
{
    public int Dimension { get; }
    public IReadOnlyList<int> Indices { get; }
    public IReadOnlyList<float> Values { get; }
    public int NonzeroCount => Indices.Count;

    public PgSparseVector(int dimension, IEnumerable<int> indices, IEnumerable<float> values)
    {
        if (dimension is < 1 or > 1_000_000_000) throw new ArgumentOutOfRangeException(nameof(dimension));
        ArgumentNullException.ThrowIfNull(indices);
        ArgumentNullException.ThrowIfNull(values);
        int[] index = indices.ToArray();
        float[] data = values.ToArray();
        if (index.Length != data.Length || index.Length > 16000 || index.Length > dimension)
            throw new ArgumentException("Sparse vector index/value count mismatch or limit exceeded.");
        for (int i = 0; i < index.Length; i++)
        {
            if (index[i] < 0 || index[i] >= dimension || (i > 0 && index[i - 1] >= index[i]))
                throw new ArgumentException("Sparse vector indices must be sorted, unique and in range.", nameof(indices));
            if (!float.IsFinite(data[i]) || data[i] == 0)
                throw new ArgumentException("Sparse vector values must be finite and nonzero.", nameof(values));
        }
        Dimension = dimension;
        Indices = Array.AsReadOnly(index);
        Values = Array.AsReadOnly(data);
    }
}

public static partial class PgCodecs
{
    /// <summary>pgvector float32 values, binary binding, binary results and canonical text results.</summary>
    public static PgCodec<float[]> Vector(PgTypeInfo type)
    {
        RequireVectorType(type, "vector");
        return new(type.Oid, EncodeVectorText, DecodeVector, EncodeVectorBinary, DecodeVectorBinary);
    }

    /// <summary>pgvector float16 values, binary binding, binary results and canonical text results.</summary>
    public static PgCodec<Half[]> HalfVector(PgTypeInfo type)
    {
        RequireVectorType(type, "halfvec");
        return new(type.Oid, EncodeHalfText, DecodeHalf, EncodeHalfBinary, DecodeHalfBinary);
    }

    public static PgCodec<PgSparseVector> SparseVector(PgTypeInfo type)
    {
        RequireVectorType(type, "sparsevec");
        return new(type.Oid, EncodeSparseText, DecodeSparse, EncodeSparseBinary, DecodeSparseBinary);
    }

    /// <summary>PostgreSQL bit/varbit values, preserving length and leading zeroes.</summary>
    public static PgCodec<string> BitVector(PgTypeInfo type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Kind != PgTypeKind.Base || (type.Oid != (uint)PgType.Bit && type.Oid != (uint)PgType.Varbit))
            throw new ArgumentException("Expected PostgreSQL bit or varbit.", nameof(type));
        return new(type.Oid, ValidateBits, ValidateBits, EncodeBits, DecodeBitsBinary);
    }

    private static void RequireVectorType(PgTypeInfo type, string name)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Oid == 0 || type.Kind != PgTypeKind.Base || !string.Equals(type.Name, name, StringComparison.Ordinal))
            throw new ArgumentException($"Expected a discovered pgvector {name} type.", nameof(type));
    }

    private static void CheckDenseLength(int count)
    {
        if (count is < 1 or > 16000) throw new ArgumentException("pgvector dimensions must be in 1..16000.");
    }

    private static string EncodeVectorText(float[] values)
    {
        CheckDenseLength(values.Length);
        var text = new StringBuilder("[");
        for (int i = 0; i < values.Length; i++)
        {
            if (!float.IsFinite(values[i])) throw new ArgumentException("pgvector elements must be finite.");
            if (i != 0) text.Append(',');
            text.Append(values[i].ToString("R", CultureInfo.InvariantCulture));
        }
        return text.Append(']').ToString();
    }

    private static byte[] EncodeVectorBinary(float[] values)
    {
        CheckDenseLength(values.Length);
        byte[] bytes = new byte[4 + 4 * values.Length];
        BinaryPrimitives.WriteInt16BigEndian(bytes, (short)values.Length);
        for (int i = 0; i < values.Length; i++)
        {
            if (!float.IsFinite(values[i])) throw new ArgumentException("pgvector elements must be finite.");
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(4 + 4 * i), BitConverter.SingleToInt32Bits(values[i]));
        }
        return bytes;
    }

    private static float[] DecodeVector(string text)
    {
        if (text.Length < 3 || text[0] != '[' || text[^1] != ']') throw new FormatException("Invalid pgvector output.");
        var items = text[1..^1].Split(',');
        CheckDenseLength(items.Length);
        var values = new float[items.Length];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = float.Parse(items[i], NumberStyles.Float, CultureInfo.InvariantCulture);
            if (!float.IsFinite(values[i])) throw new FormatException("Nonfinite pgvector element.");
        }
        return values;
    }

    // Inverse of EncodeVectorBinary: int16 dimension, then float32 elements.
    private static float[] DecodeVectorBinary(byte[] bytes)
    {
        if (bytes.Length < 4) throw new FormatException("Invalid pgvector binary value.");
        short dimension = BinaryPrimitives.ReadInt16BigEndian(bytes);
        if (dimension < 1 || bytes.Length != 4 + 4L * dimension)
            throw new FormatException("Invalid pgvector binary value.");
        CheckDenseLength(dimension);
        var values = new float[dimension];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(4 + 4 * i)));
            if (!float.IsFinite(values[i])) throw new FormatException("Nonfinite pgvector element.");
        }
        return values;
    }

    private static string EncodeHalfText(Half[] values)
    {
        CheckDenseLength(values.Length);
        var text = new StringBuilder("[");
        for (int i = 0; i < values.Length; i++)
        {
            if (!Half.IsFinite(values[i])) throw new ArgumentException("halfvec elements must be finite.");
            if (i != 0) text.Append(',');
            // The exact half value round-trips via float32 decimal output.
            text.Append(((float)values[i]).ToString("R", CultureInfo.InvariantCulture));
        }
        return text.Append(']').ToString();
    }

    private static byte[] EncodeHalfBinary(Half[] values)
    {
        CheckDenseLength(values.Length);
        byte[] bytes = new byte[4 + 2 * values.Length];
        BinaryPrimitives.WriteInt16BigEndian(bytes, (short)values.Length);
        for (int i = 0; i < values.Length; i++)
        {
            if (!Half.IsFinite(values[i])) throw new ArgumentException("halfvec elements must be finite.");
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4 + 2 * i), BitConverter.HalfToUInt16Bits(values[i]));
        }
        return bytes;
    }

    private static Half[] DecodeHalf(string text)
    {
        var floats = DecodeVector(text);
        var values = new Half[floats.Length];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = (Half)floats[i];
            if (!Half.IsFinite(values[i])) throw new FormatException("Invalid halfvec element.");
        }
        return values;
    }

    // Inverse of EncodeHalfBinary: int16 dimension, then uint16 half elements.
    private static Half[] DecodeHalfBinary(byte[] bytes)
    {
        if (bytes.Length < 4) throw new FormatException("Invalid halfvec binary value.");
        short dimension = BinaryPrimitives.ReadInt16BigEndian(bytes);
        if (dimension < 1 || bytes.Length != 4 + 2L * dimension)
            throw new FormatException("Invalid halfvec binary value.");
        CheckDenseLength(dimension);
        var values = new Half[dimension];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4 + 2 * i)));
            if (!Half.IsFinite(values[i])) throw new FormatException("Invalid halfvec element.");
        }
        return values;
    }

    private static string EncodeSparseText(PgSparseVector value)
    {
        var text = new StringBuilder("{");
        for (int i = 0; i < value.NonzeroCount; i++)
        {
            if (i != 0) text.Append(',');
            text.Append((value.Indices[i] + 1).ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(value.Values[i].ToString("R", CultureInfo.InvariantCulture));
        }
        return text.Append("}/").Append(value.Dimension.ToString(CultureInfo.InvariantCulture)).ToString();
    }

    private static byte[] EncodeSparseBinary(PgSparseVector value)
    {
        byte[] bytes = new byte[12 + 8 * value.NonzeroCount];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value.Dimension);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(4), value.NonzeroCount);
        for (int i = 0; i < value.NonzeroCount; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(12 + 4 * i), value.Indices[i]);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(12 + 4 * value.NonzeroCount + 4 * i),
                BitConverter.SingleToInt32Bits(value.Values[i]));
        }
        return bytes;
    }

    private static PgSparseVector DecodeSparse(string text)
    {
        int end = text.IndexOf("}/", StringComparison.Ordinal);
        if (end < 1 || text[0] != '{' || end + 2 == text.Length) throw new FormatException("Invalid sparsevec output.");
        int dimension = int.Parse(text.AsSpan(end + 2), NumberStyles.None, CultureInfo.InvariantCulture);
        var index = new List<int>();
        var values = new List<float>();
        if (end > 1)
        {
            foreach (string entry in text[1..end].Split(','))
            {
                int colon = entry.IndexOf(':');
                if (colon < 1) throw new FormatException("Invalid sparsevec element.");
                int oneBased = int.Parse(entry.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture);
                index.Add(checked(oneBased - 1));
                values.Add(float.Parse(entry.AsSpan(colon + 1), NumberStyles.Float, CultureInfo.InvariantCulture));
            }
        }
        return new PgSparseVector(dimension, index, values);
    }

    // Inverse of EncodeSparseBinary: int32 dimension, int32 nonzero count,
    // then zero-based int32 indices, then float32 values.
    private static PgSparseVector DecodeSparseBinary(byte[] bytes)
    {
        if (bytes.Length < 12) throw new FormatException("Invalid sparsevec binary value.");
        int dimension = BinaryPrimitives.ReadInt32BigEndian(bytes);
        int count = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(4));
        if (count < 0 || bytes.Length != 12L + 8L * count)
            throw new FormatException("Invalid sparsevec binary value.");
        var indices = new int[count];
        var values = new float[count];
        for (int i = 0; i < count; i++)
        {
            indices[i] = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(12 + 4 * i));
            values[i] = BitConverter.Int32BitsToSingle(
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(12 + 4 * count + 4 * i)));
        }
        try
        {
            return new PgSparseVector(dimension, indices, values);
        }
        catch (ArgumentException ex)
        {
            throw new FormatException("Invalid sparsevec binary value.", ex);
        }
    }

    private static string ValidateBits(string bits)
    {
        foreach (char bit in bits) if (bit is not ('0' or '1')) throw new FormatException("Expected only 0 and 1.");
        return bits;
    }

    private static byte[] EncodeBits(string bits)
    {
        ValidateBits(bits);
        if (bits.Length > (16 * 1024 * 1024 - 4) * 8) throw new ArgumentException("Bit vector exceeds request limit.");
        byte[] bytes = new byte[4 + (bits.Length + 7) / 8];
        BinaryPrimitives.WriteInt32BigEndian(bytes, bits.Length);
        for (int i = 0; i < bits.Length; i++)
            if (bits[i] == '1') bytes[4 + i / 8] |= (byte)(0x80 >> (i % 8));
        return bytes;
    }

    // Inverse of EncodeBits: int32 bit length, then packed bits, most
    // significant bit of each byte first.
    private static string DecodeBitsBinary(byte[] bytes)
    {
        if (bytes.Length < 4) throw new FormatException("Invalid bit binary value.");
        int bitLength = BinaryPrimitives.ReadInt32BigEndian(bytes);
        if (bitLength < 0 || bytes.Length != 4L + (bitLength + 7L) / 8)
            throw new FormatException("Invalid bit binary value.");
        var chars = new char[bitLength];
        for (int i = 0; i < bitLength; i++)
            chars[i] = (bytes[4 + i / 8] & (0x80 >> (i % 8))) != 0 ? '1' : '0';
        return new string(chars);
    }
}
