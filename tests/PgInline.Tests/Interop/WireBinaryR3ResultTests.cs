using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace PgInline.Tests;

/// <summary>Binary result format for the complex cohort (issue #90 step-3):
/// arrays, ranges, multiranges and composites decode to the same values as
/// the existing text codecs (the oracle). Payloads are built here directly
/// from the PostgreSQL *_send layouts (see format-oracle-step3.md in rv3).
/// Deferred refusals (Enum/Domain/custom encode-only, incl. nested) stay
/// explicit; malformed layouts refuse with FormatException.</summary>
public sealed partial class WireBinaryResultTests
{
    private static byte[] BinaryInt32(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] ArrayBinaryPayload(uint elementOid, (int Length, int LowerBound)[] dimensions,
        params byte[]?[] elements)
    {
        using var stream = new MemoryStream();
        byte[] word = new byte[4];
        void WriteInt32(int value)
        {
            BinaryPrimitives.WriteInt32BigEndian(word, value);
            stream.Write(word);
        }
        void WriteUInt32(uint value)
        {
            BinaryPrimitives.WriteUInt32BigEndian(word, value);
            stream.Write(word);
        }
        WriteInt32(dimensions.Length);
        WriteInt32(elements.Any(e => e is null) ? 1 : 0);
        WriteUInt32(elementOid);
        foreach (var (length, lowerBound) in dimensions)
        {
            WriteInt32(length);
            WriteInt32(lowerBound);
        }
        foreach (var element in elements)
        {
            if (element is null) WriteInt32(-1);
            else
            {
                WriteInt32(element.Length);
                stream.Write(element);
            }
        }
        return stream.ToArray();
    }

    private static byte[] RangeBinaryPayload(byte flags, byte[]? lower, byte[]? upper)
    {
        using var stream = new MemoryStream();
        Span<byte> word = stackalloc byte[4];
        stream.WriteByte(flags);
        foreach (var bound in new[] { lower, upper })
        {
            if (bound is null) continue;
            BinaryPrimitives.WriteInt32BigEndian(word, bound.Length);
            stream.Write(word);
            stream.Write(bound);
        }
        return stream.ToArray();
    }

    private static byte[] MultirangeBinaryPayload(params byte[][] ranges)
    {
        using var stream = new MemoryStream();
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, ranges.Length);
        stream.Write(word);
        foreach (var range in ranges)
        {
            BinaryPrimitives.WriteInt32BigEndian(word, range.Length);
            stream.Write(word);
            stream.Write(range);
        }
        return stream.ToArray();
    }

    private static byte[] CompositeBinaryPayload(params (uint Oid, byte[]? Value)[] fields)
    {
        using var stream = new MemoryStream();
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, fields.Length);
        stream.Write(word);
        foreach (var (oid, value) in fields)
        {
            BinaryPrimitives.WriteUInt32BigEndian(word, oid);
            stream.Write(word);
            if (value is null)
            {
                BinaryPrimitives.WriteInt32BigEndian(word, -1);
                stream.Write(word);
            }
            else
            {
                BinaryPrimitives.WriteInt32BigEndian(word, value.Length);
                stream.Write(word);
                stream.Write(value);
            }
        }
        return stream.ToArray();
    }

    private static PgTypeInfo BinaryArrayTypeOf(uint arrayOid, uint elementOid) =>
        new(arrayOid, "public", "_arr", PgTypeKind.Array, elementOid, arrayOid, 0, ',', 0, 0, 0, 0);

    private static PgTypeInfo BinaryRangeTypeOf(uint oid, uint subtypeOid) =>
        new(oid, "public", "rng", PgTypeKind.Range, 0, 0, 0, ',', 0, subtypeOid, oid, 0);

    private static PgTypeInfo BinaryMultirangeTypeOf(uint oid, uint subtypeOid) =>
        new(oid, "public", "mrng", PgTypeKind.Multirange, 0, 0, 0, ',', 0, subtypeOid, 0, oid);

    private static PgTypeInfo BinaryCompositeTypeOf(uint oid) =>
        new(oid, "public", "comp", PgTypeKind.Composite, 0, 0, 0, ',', 4242, 0, 0, 0);

    private static PgCodec<PgArray<int>> BinaryIntRichArrayCodec(uint arrayOid = 16410) =>
        PgCodecs.Array(BinaryArrayTypeOf(arrayOid, (uint)PgType.Int32), PgCodecs.Int32);

    private static PgCodec<PgRange<int>> BinaryIntRangeCodec(uint oid = 16402) =>
        PgCodecs.Range(BinaryRangeTypeOf(oid, (uint)PgType.Int32), PgCodecs.Int32);

    private static PgCodec<PgMultirange<int>> BinaryIntMultirangeCodec(uint oid = 16403) =>
        PgCodecs.Multirange(BinaryMultirangeTypeOf(oid, (uint)PgType.Int32), PgCodecs.Int32);

    private static void AssertArrayEquals(PgArray<int> expected, PgArray<int> actual)
    {
        Assert.Equal(expected.Dimensions, actual.Dimensions);
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected.Values[i].HasValue, actual.Values[i].HasValue);
            if (expected.Values[i].HasValue)
                Assert.Equal(expected.Values[i].Value, actual.Values[i].Value);
        }
    }

    private static void AssertRangeEquals(PgRange<int> expected, PgRange<int> actual)
    {
        Assert.Equal(expected.IsEmpty, actual.IsEmpty);
        Assert.Equal(expected.Lower.HasValue, actual.Lower.HasValue);
        if (expected.Lower.HasValue) Assert.Equal(expected.Lower.Value, actual.Lower.Value);
        Assert.Equal(expected.Upper.HasValue, actual.Upper.HasValue);
        if (expected.Upper.HasValue) Assert.Equal(expected.Upper.Value, actual.Upper.Value);
        Assert.Equal(expected.LowerInclusive, actual.LowerInclusive);
        Assert.Equal(expected.UpperInclusive, actual.UpperInclusive);
    }

    // --- F-90-1: arrays == text oracle -----------------------------------------

    [Fact]
    public void BinaryDecode_ArrayEmptyEqualsTextOracle_F90_1()
    {
        var codec = BinaryIntRichArrayCodec();
        byte[] payload = ArrayBinaryPayload((uint)PgType.Int32, []);
        var decoded = codec.DecodeBinary(payload);
        AssertArrayEquals(codec.Decode("{}"), decoded);
        Assert.Equal(0, decoded.Rank);
        Assert.Empty(PgCodecs.Int32Array.DecodeBinary(payload));
        var result = BinaryResult(((uint)PgType.Int32Array, payload));
        Assert.Empty(result.Get<int[]>(0, 0));
        Assert.Equal(0, result.Get<PgArray<int>>(0, 0).Count);
    }

    [Fact]
    public void BinaryDecode_ArrayNullElementsEqualsTextOracle_F90_1()
    {
        var codec = BinaryIntRichArrayCodec();
        byte[] payload = ArrayBinaryPayload((uint)PgType.Int32, [(3, 1)],
            BinaryInt32(1), null, BinaryInt32(3));
        var decoded = codec.DecodeBinary(payload);
        AssertArrayEquals(codec.Decode("{1,NULL,3}"), decoded);
        Assert.False(decoded.GetValue(2).HasValue);
        // int[] semantics mirror the text codec: NULL elements refuse.
        Assert.Throws<InvalidOperationException>(() => PgCodecs.Int32Array.DecodeBinary(payload));
        var result = BinaryResult(((uint)PgType.Int32Array, payload));
        Assert.Throws<InvalidOperationException>(() => result.Get<int[]>(0, 0));
        Assert.Throws<InvalidOperationException>(() => result.Get(0, 0, PgCodecs.Int32Array));
    }

    [Fact]
    public void BinaryDecode_ArrayMultidimEqualsTextOracle_F90_1()
    {
        var codec = BinaryIntRichArrayCodec();
        byte[] payload = ArrayBinaryPayload((uint)PgType.Int32, [(2, 1), (3, 1)],
            BinaryInt32(1), BinaryInt32(2), BinaryInt32(3), BinaryInt32(4), BinaryInt32(5), BinaryInt32(6));
        var decoded = codec.DecodeBinary(payload);
        AssertArrayEquals(codec.Decode("{{1,2,3},{4,5,6}}"), decoded);
        Assert.Equal(2, decoded.Rank);
        Assert.Equal(6, decoded.GetValue(2, 3).Value);
        Assert.Throws<InvalidOperationException>(() => PgCodecs.Int32Array.DecodeBinary(payload));
    }

    [Fact]
    public void BinaryDecode_ArrayLowerBoundsEqualsTextOracle_F90_1()
    {
        var codec = BinaryIntRichArrayCodec();
        byte[] payload = ArrayBinaryPayload((uint)PgType.Int32, [(3, 0), (2, -2)],
            BinaryInt32(10), BinaryInt32(20), BinaryInt32(30), BinaryInt32(40), BinaryInt32(50), BinaryInt32(60));
        var decoded = codec.DecodeBinary(payload);
        AssertArrayEquals(codec.Decode("[0:2][-2:-1]={{10,20},{30,40},{50,60}}"), decoded);
        Assert.Equal(0, decoded.Dimensions[0].LowerBound);
        Assert.Equal(-2, decoded.Dimensions[1].LowerBound);
        Assert.Equal(10, decoded.GetValue(0, -2).Value);
        Assert.Equal(60, decoded.GetValue(2, -1).Value);
        // One-dimensional lower bound≠1 through the int[] shortcut: values in order.
        byte[] oneDim = ArrayBinaryPayload((uint)PgType.Int32, [(3, 0)],
            BinaryInt32(7), BinaryInt32(8), BinaryInt32(9));
        Assert.Equal([7, 8, 9], PgCodecs.Int32Array.DecodeBinary(oneDim));
    }

    [Fact]
    public void BinaryDecode_TextArrayEqualsTextOracle_F90_1()
    {
        var codec = PgCodecs.Array(BinaryArrayTypeOf(16411, (uint)PgType.Text), PgCodecs.Text);
        byte[] payload = ArrayBinaryPayload((uint)PgType.Text, [(3, 1)],
            Encoding.UTF8.GetBytes("a,b"), null, Encoding.UTF8.GetBytes(""));
        var decoded = codec.DecodeBinary(payload);
        var oracle = codec.Decode("{\"a,b\",NULL,\"\"}");
        Assert.Equal(oracle.Dimensions, decoded.Dimensions);
        Assert.Equal("a,b", decoded.GetValue(1).Value);
        Assert.False(decoded.GetValue(2).HasValue);
        Assert.Equal("", decoded.GetValue(3).Value);
    }

    // --- F-90-2: ranges/multiranges == text oracle ------------------------------

    [Theory]
    [InlineData(0x01, "empty")]
    [InlineData(0x02, "[1,5)")]
    [InlineData(0x04, "(1,5]")]
    [InlineData(0x00, "(1,5)")]
    [InlineData(0x06, "[1,5]")]
    [InlineData(0x0C, "(,5]")]
    [InlineData(0x12, "[1,)")]
    [InlineData(0x18, "(,)")]
    public void BinaryDecode_RangeFlagsEqualsTextOracle_F90_2(byte flags, string text)
    {
        var codec = BinaryIntRangeCodec();
        byte[] lower = flags == 0x01 || (flags & 0x08) != 0 ? null! : BinaryInt32(1);
        byte[] upper = flags == 0x01 || (flags & 0x10) != 0 ? null! : BinaryInt32(5);
        byte[] payload = RangeBinaryPayload(flags, flags == 0x01 ? null : lower, flags == 0x01 ? null : upper);
        var oracle = codec.Decode(text);
        var decoded = codec.DecodeBinary(payload);
        AssertRangeEquals(oracle, decoded);
        var result = BinaryResult((16402u, payload));
        AssertRangeEquals(oracle, result.Get(0, 0, codec));
    }

    [Fact]
    public void BinaryDecode_TextRangeEqualsTextOracle_F90_2()
    {
        var codec = PgCodecs.Range(BinaryRangeTypeOf(16414, (uint)PgType.Text), PgCodecs.Text);
        byte[] payload = RangeBinaryPayload(0x06, Encoding.UTF8.GetBytes("a,b"), Encoding.UTF8.GetBytes("c,d"));
        var expected = new PgRange<string>("a,b", true, "c,d", true);
        var decoded = codec.DecodeBinary(payload);
        Assert.Equal(expected.Lower.Value, decoded.Lower.Value);
        Assert.Equal(expected.Upper.Value, decoded.Upper.Value);
        Assert.True(decoded.LowerInclusive && decoded.UpperInclusive);
        var oracle = codec.Decode(codec.Encode(expected));
        Assert.Equal(oracle.Lower.Value, decoded.Lower.Value);
    }

    [Fact]
    public void BinaryDecode_MultirangeEmptyAndMultiEqualsTextOracle_F90_2()
    {
        var codec = BinaryIntMultirangeCodec();
        var empty = codec.DecodeBinary(MultirangeBinaryPayload());
        Assert.Empty(empty.Ranges);
        Assert.Empty(codec.Decode("{}").Ranges);

        byte[] first = RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(2));
        byte[] second = RangeBinaryPayload(0x06, BinaryInt32(5), BinaryInt32(6));
        byte[] third = RangeBinaryPayload(0x0C, null, BinaryInt32(9));
        var decoded = codec.DecodeBinary(MultirangeBinaryPayload(first, second, third));
        var oracle = codec.Decode("{[1,2),[5,6],(,9]}");
        Assert.Equal(oracle.Ranges.Count, decoded.Ranges.Count);
        for (int i = 0; i < oracle.Ranges.Count; i++)
            AssertRangeEquals(oracle.Ranges[i], decoded.Ranges[i]);
    }

    // --- F-90-3: composites == text oracle, nested both ways --------------------

    private static PgCompositeField[] BinaryCompositeFields() =>
    [
        new(1, "id", (uint)PgType.Int32, -1, false),
        new(2, "label", (uint)PgType.Text, -1, false),
        new(3, "score", (uint)PgType.Numeric, -1, false),
        new(4, "tags", (uint)PgType.Int32Array, -1, false),
    ];

    private static byte[] BinaryCompositePayload() =>
        CompositeBinaryPayload(
            ((uint)PgType.Int32, BinaryInt32(7)),
            ((uint)PgType.Text, null),
            ((uint)PgType.Numeric, NumericPayload("123.45")),
            ((uint)PgType.Int32Array, ArrayBinaryPayload((uint)PgType.Int32, [(2, 1)], BinaryInt32(9), BinaryInt32(8))));

    [Fact]
    public void BinaryDecode_CompositeEqualsTextOracle_F90_3()
    {
        var codec = PgCodecs.Composite(BinaryCompositeTypeOf(16420), BinaryCompositeFields());
        var expected = new PgComposite(BinaryCompositeFields(), "7", null, "123.45", "{\"9\",\"8\"}");
        var oracle = codec.Decode(codec.Encode(expected));
        var result = BinaryResult((16420u, BinaryCompositePayload()));
        var composite = result.Get(0, 0, codec);
        Assert.Equal(oracle.Get(0, PgCodecs.Int32), composite.Get(0, PgCodecs.Int32));
        Assert.True(composite.IsNull(1));
        Assert.Equal(oracle.Get(2, PgCodecs.Numeric), composite.Get(2, PgCodecs.Numeric));
        Assert.Equal(oracle.Get(3, PgCodecs.Int32Array), composite.Get(3, PgCodecs.Int32Array));
        Assert.Equal("7", composite.GetText(0));
        Assert.Null(composite.GetText(1));
        // Numeric text conversion preserves the wire scale (123.4500); the
        // value equality above (123.45m) is the oracle.
        Assert.Equal("123.4500", composite.GetText(2));
        Assert.Equal(oracle.GetText(3), composite.GetText(3));
    }

    [Fact]
    public void BinaryDecode_CompositeNestedBothWays_F90_3()
    {
        var innerFields = new PgCompositeField[]
        {
            new(1, "x", (uint)PgType.Int32, -1, false),
            new(2, "y", (uint)PgType.Text, -1, false),
        };
        var innerCodec = PgCodecs.Composite(BinaryCompositeTypeOf(16421), innerFields);
        byte[] InnerPayload(int x, string? y) => CompositeBinaryPayload(
            ((uint)PgType.Int32, BinaryInt32(x)),
            ((uint)PgType.Text, y is null ? null : Encoding.UTF8.GetBytes(y)));

        var rangeCodec = BinaryIntRangeCodec();
        var multirangeCodec = BinaryIntMultirangeCodec();
        var outerFields = new PgCompositeField[]
        {
            new(1, "arr", (uint)PgType.Int32Array, -1, false),
            new(2, "rng", 16402u, -1, false),
            new(3, "inner", 16421u, -1, false),
            new(4, "multi", 16403u, -1, false),
            new(5, "nothing", (uint)PgType.Text, -1, false),
        };
        var outerCodec = PgCodecs.Composite(BinaryCompositeTypeOf(16422), outerFields);
        byte[] outerPayload = CompositeBinaryPayload(
            ((uint)PgType.Int32Array, ArrayBinaryPayload((uint)PgType.Int32, [(2, 1)], BinaryInt32(9), BinaryInt32(8))),
            (16402u, RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(5))),
            (16421u, InnerPayload(42, "deep")),
            (16403u, MultirangeBinaryPayload(RangeBinaryPayload(0x04, BinaryInt32(3), BinaryInt32(7)))),
            ((uint)PgType.Text, null));
        var outer = BinaryResult((16422u, outerPayload)).Get(0, 0, outerCodec);
        Assert.Equal([9, 8], outer.Get(0, PgCodecs.Int32Array));
        AssertRangeEquals(new PgRange<int>(1, true, 5, false), outer.Get(1, rangeCodec));
        var inner = outer.Get(2, innerCodec);
        Assert.Equal(42, inner.Get(0, PgCodecs.Int32));
        Assert.Equal("deep", inner.Get(1, PgCodecs.Text));
        Assert.Single(outer.Get(3, multirangeCodec).Ranges);
        AssertRangeEquals(new PgRange<int>(3, false, 7, true), outer.Get(3, multirangeCodec).Ranges[0]);
        Assert.True(outer.IsNull(4));

        // And back: composites (and ranges) as array elements.
        var arrayOfInner = PgCodecs.Array(BinaryArrayTypeOf(16423, 16421u), innerCodec);
        byte[] arrayPayload = ArrayBinaryPayload(16421u, [(3, 1)],
            InnerPayload(1, "a"), null, InnerPayload(2, null));
        var inners = arrayOfInner.DecodeBinary(arrayPayload);
        Assert.Equal(1, inners.GetValue(1).Value.Get(0, PgCodecs.Int32));
        Assert.Equal("a", inners.GetValue(1).Value.Get(1, PgCodecs.Text));
        Assert.False(inners.GetValue(2).HasValue);
        Assert.True(inners.GetValue(3).Value.IsNull(1));

        var arrayOfRange = PgCodecs.Array(BinaryArrayTypeOf(16424, 16402u), rangeCodec);
        byte[] rangeArrayPayload = ArrayBinaryPayload(16402u, [(2, 1)],
            RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(5)),
            RangeBinaryPayload(0x01, null, null));
        var ranges = arrayOfRange.DecodeBinary(rangeArrayPayload);
        AssertRangeEquals(new PgRange<int>(1, true, 5, false), ranges.GetValue(1).Value);
        Assert.True(ranges.GetValue(2).Value.IsEmpty);
    }

    // --- F-90-4: malformed layouts refuse explicitly -----------------------------

    [Fact]
    public void BinaryRefusal_ArrayMalformed_F90_4()
    {
        var codec = BinaryIntRichArrayCodec();
        // Truncated header (below the 12-byte array header).
        Assert.Throws<FormatException>(() => codec.DecodeBinary([0, 0, 0]));
        // ndim out of range: -1 and 7 (rank cap is 6, PgArray).
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            WithHeaderNd(ArrayBinaryPayload((uint)PgType.Int32, [(1, 1)], BinaryInt32(1)), -1)));
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0, 23]));
        // Flags other than 0/1.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 23, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 4, 0, 0, 0, 1]));
        // Dimension length 0 and -1.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 23, 0, 0, 0, 0, 0, 0, 0, 1]));
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 23, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 1]));
        // Declared dims announce 3 elements, only 2 present.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            WithDimLength(ArrayBinaryPayload((uint)PgType.Int32, [(3, 1)], BinaryInt32(1), BinaryInt32(2)), 3)));
        // Element length -2 (invalid; only -1 is NULL).
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 23, 0, 0, 0, 1, 0, 0, 0, 1, 0xFF, 0xFF, 0xFF, 0xFE]));
        // Element length beyond the payload.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 23, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 8, 0, 0, 0, 1]));
        // Trailing bytes after the last element.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [.. ArrayBinaryPayload((uint)PgType.Int32, [(1, 1)], BinaryInt32(1)), 0x7F]));
        // NULL element while the has-null flag is 0.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 23, 0, 0, 0, 1, 0, 0, 0, 1, 0xFF, 0xFF, 0xFF, 0xFF]));
    }

    [Fact]
    public void BinaryRefusal_RangeMalformed_F90_4()
    {
        var codec = BinaryIntRangeCodec();
        // No flags byte at all.
        Assert.Throws<FormatException>(() => codec.DecodeBinary([]));
        // Reserved flag bits (0x20 LB_NULL / 0x40 UB_NULL / 0x80 CONTAIN_EMPTY
        // are internal-only and never sent on the wire).
        Assert.Throws<FormatException>(() => codec.DecodeBinary(RangeBinaryPayload(0x20, BinaryInt32(1), BinaryInt32(5))));
        Assert.Throws<FormatException>(() => codec.DecodeBinary(RangeBinaryPayload(0x80, BinaryInt32(1), BinaryInt32(5))));
        Assert.Throws<FormatException>(() => codec.DecodeBinary(RangeBinaryPayload(0xFF, BinaryInt32(1), BinaryInt32(5))));
        // Empty combined with other bits is inconsistent.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(RangeBinaryPayload(0x03, BinaryInt32(1), BinaryInt32(5))));
        // Inclusive + infinite on the same bound is inconsistent.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(RangeBinaryPayload(0x0A, null, BinaryInt32(5))));
        Assert.Throws<FormatException>(() => codec.DecodeBinary(RangeBinaryPayload(0x14, BinaryInt32(1), null)));
        // Bound length -1: bounds are never NULL.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0x02, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 4, 0, 0, 0, 5]));
        // Bound length beyond the payload.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0x02, 0, 0, 0, 8, 0, 0, 0, 1]));
        // Truncated bound-length header.
        Assert.Throws<FormatException>(() => codec.DecodeBinary([0x02, 0x00, 0x00]));
        // Trailing bytes after a complete range.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [.. RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(5)), 0x7F]));
    }

    [Fact]
    public void BinaryRefusal_MultirangeMalformed_F90_4()
    {
        var codec = BinaryIntMultirangeCodec();
        byte[] validRange = RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(5));
        // Truncated count, negative count.
        Assert.Throws<FormatException>(() => codec.DecodeBinary([0, 0]));
        Assert.Throws<FormatException>(() => codec.DecodeBinary([0xFF, 0xFF, 0xFF, 0xFF]));
        // Count announces 2 ranges, only 1 present.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            WithCount(MultirangeBinaryPayload(validRange), 2)));
        // Range length -1 and beyond the payload.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 1, 0xFF, 0xFF, 0xFF, 0xFF]));
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 1, 0, 0, 0, 99, 2, 0, 0, 0, 4]));
        // Constituent range itself malformed (reserved flags).
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            MultirangeBinaryPayload(RangeBinaryPayload(0x20, BinaryInt32(1), BinaryInt32(5)))));
        // Constituent range shorter than its length prefix (inner trailing data).
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            MultirangeBinaryPayload([.. validRange, 0x7F])));
        // Trailing bytes after the declared ranges.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [.. MultirangeBinaryPayload(validRange), 0x7F]));
    }

    [Fact]
    public void BinaryRefusal_CompositeMalformed_F90_4()
    {
        var fields = new PgCompositeField[]
        {
            new(1, "id", (uint)PgType.Int32, -1, false),
            new(2, "label", (uint)PgType.Text, -1, false),
        };
        var codec = PgCodecs.Record(fields);
        byte[] valid = CompositeBinaryPayload(
            ((uint)PgType.Int32, BinaryInt32(1)),
            ((uint)PgType.Text, Encoding.UTF8.GetBytes("x")));
        // Truncated header, negative count.
        Assert.Throws<FormatException>(() => codec.DecodeBinary([0, 0]));
        Assert.Throws<FormatException>(() => codec.DecodeBinary([0xFF, 0xFF, 0xFF, 0xFF]));
        // Field count does not match the shape.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            CompositeBinaryPayload(((uint)PgType.Int32, BinaryInt32(1)))));
        // Field OID does not match the shape (also covers unknown OID 99999).
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            CompositeBinaryPayload((99999u, BinaryInt32(1)), ((uint)PgType.Text, Encoding.UTF8.GetBytes("x")))));
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            CompositeBinaryPayload(((uint)PgType.Int64, BinaryInt32(1)), ((uint)PgType.Text, Encoding.UTF8.GetBytes("x")))));
        // Field length -2 (invalid; only -1 is NULL).
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 2, 0, 0, 0, 23, 0xFF, 0xFF, 0xFF, 0xFE]));
        // Truncated field bytes.
        Assert.Throws<FormatException>(() => codec.DecodeBinary(
            [0, 0, 0, 1, 0, 0, 0, 23, 0, 0, 0, 8, 0, 0, 0, 1]));
        // Trailing bytes.
        Assert.Throws<FormatException>(() => codec.DecodeBinary([.. valid, 0x7F]));
        // Unsupported text encode of a binary-decoded composite is explicit,
        // never a silently wrong text value.
        var decoded = codec.DecodeBinary(valid);
        Assert.Throws<InvalidOperationException>(() => codec.Encode(decoded));
    }

    // --- F-90-5: deferred/unknown nested refusal, no value produced -------------

    [Fact]
    public void BinaryRefusal_DeferredNested_F90_5()
    {
        var enumInfo = new PgTypeInfo(16400, "public", "mood", PgTypeKind.Enum, 0, 0, 0, ',', 0, 0, 0, 0);
        var enumCodec = PgCodecs.EnumLabel(enumInfo);
        var domainInfo = new PgTypeInfo(16406, "public", "pos_int", PgTypeKind.Domain, 0, 0,
            (uint)PgType.Int32, ',', 0, 0, 0, 0);
        var domainCodec = PgCodecs.Domain(domainInfo, PgCodecs.Int32);
        var customCodec = new PgCodec<int>(99998, v => v.ToString(), int.Parse,
            encodeBinary: v => BinaryInt32(v));

        // Array of enum: element codec has no binary decoder.
        var enumArray = PgCodecs.Array(BinaryArrayTypeOf(16413, 16400u), enumCodec);
        byte[] enumArrayPayload = ArrayBinaryPayload(16400u, [(1, 1)], Encoding.UTF8.GetBytes("happy"));
        Assert.Throws<NotSupportedException>(() => enumArray.DecodeBinary(enumArrayPayload));

        // Array of domain over a decoding base: domain codec has no binary decoder.
        var domainArray = PgCodecs.Array(BinaryArrayTypeOf(16415, 16406u), domainCodec);
        Assert.Throws<NotSupportedException>(() => domainArray.DecodeBinary(
            ArrayBinaryPayload(16406u, [(1, 1)], BinaryInt32(3))));

        // Array of custom encode-only codec.
        var customArray = PgCodecs.Array(BinaryArrayTypeOf(16416, 99998u), customCodec);
        Assert.Throws<NotSupportedException>(() => customArray.DecodeBinary(
            ArrayBinaryPayload(99998u, [(1, 1)], BinaryInt32(3))));

        // Unknown element OID in the payload (codec mismatch): explicit refusal.
        var intArray = BinaryIntRichArrayCodec();
        Assert.Throws<FormatException>(() => intArray.DecodeBinary(
            ArrayBinaryPayload(99999u, [(1, 1)], BinaryInt32(3))));

        // Range bound of deferred subtype (domain element codec).
        var domainRange = PgCodecs.Range(BinaryRangeTypeOf(16417, 16406u), domainCodec);
        Assert.Throws<NotSupportedException>(() => domainRange.DecodeBinary(
            RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(5))));

        // Composite enum field: the composite carries the bytes; reading the
        // deferred field through its codec refuses, the accepted field reads.
        var fields = new PgCompositeField[]
        {
            new(1, "mood", 16400u, -1, false),
            new(2, "id", (uint)PgType.Int32, -1, false),
        };
        var recordCodec = PgCodecs.Record(fields);
        byte[] payload = CompositeBinaryPayload(
            (16400u, Encoding.UTF8.GetBytes("happy")),
            ((uint)PgType.Int32, BinaryInt32(11)));
        var composite = recordCodec.DecodeBinary(payload);
        Assert.Equal(11, composite.Get(1, PgCodecs.Int32));
        Assert.Throws<NotSupportedException>(() => composite.Get(0, enumCodec));

        // Deferred nested deeply: array of composites with an enum field.
        var arrayOfRecords = PgCodecs.Array(BinaryArrayTypeOf(16418, (uint)PgType.Record), recordCodec);
        var records = arrayOfRecords.DecodeBinary(
            ArrayBinaryPayload((uint)PgType.Record, [(1, 1)], payload));
        Assert.Equal(11, records.GetValue(1).Value.Get(1, PgCodecs.Int32));
        Assert.Throws<NotSupportedException>(() => records.GetValue(1).Value.Get(0, enumCodec));

        // S4-sup conversion (step-4): the direct calls above are the
        // no-catalog (incomplete) refusal half. The same payloads through
        // catalog-bound results decode the enum/domain nested halves with
        // a complete fake mapping (label payload "happy" validated); the
        // custom encode-only element still refuses (not superseded).
        var catalog = new FakeBinaryCatalog();
        catalog.Enums[16400] = [new("happy")];
        catalog.Domains[16406] = (uint)PgType.Int32;
        Assert.Equal("happy", BinaryResultWithCatalog(catalog, (16413u, enumArrayPayload))
            .Get(0, 0, enumArray).GetValue(1).Value);
        Assert.Equal(3, BinaryResultWithCatalog(catalog, (16415u,
            ArrayBinaryPayload(16406u, [(1, 1)], BinaryInt32(3))))
            .Get(0, 0, domainArray).GetValue(1).Value);
        var positiveRange = BinaryResultWithCatalog(catalog, (16417u,
            RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(5)))).Get(0, 0, domainRange);
        Assert.Equal(1, positiveRange.Lower.Value);
        Assert.Equal(5, positiveRange.Upper.Value);
        var positiveComposite = BinaryResultWithCatalog(catalog, ((uint)PgType.Record, payload))
            .Get(0, 0, recordCodec);
        Assert.Equal("happy", positiveComposite.Get(0, enumCodec));
        Assert.Equal(11, positiveComposite.Get(1, PgCodecs.Int32));
        var positiveRecords = BinaryResultWithCatalog(catalog, (16418u,
            ArrayBinaryPayload((uint)PgType.Record, [(1, 1)], payload))).Get(0, 0, arrayOfRecords);
        Assert.Equal("happy", positiveRecords.GetValue(1).Value.Get(0, enumCodec));
        Assert.Equal(11, positiveRecords.GetValue(1).Value.Get(1, PgCodecs.Int32));
        Assert.Throws<NotSupportedException>(() => BinaryResultWithCatalog(catalog, (16416u,
            ArrayBinaryPayload(99998u, [(1, 1)], BinaryInt32(3)))).Get(0, 0, customArray));
    }

    // --- F-90-6: buffered == streaming reader for included families ---------------

    [Fact]
    public async Task BinaryParity_ComplexBufferedAndStreamingReader_F90_6()
    {
        var fields = new PgCompositeField[]
        {
            new(1, "id", (uint)PgType.Int32, -1, false),
            new(2, "label", (uint)PgType.Text, -1, false),
        };
        var recordCodec = PgCodecs.Record(fields);
        var rangeCodec = BinaryIntRangeCodec();
        var multirangeCodec = BinaryIntMultirangeCodec();
        byte[] arrayPayload = ArrayBinaryPayload((uint)PgType.Int32, [(2, 1)], BinaryInt32(1), BinaryInt32(2));
        byte[] rangePayload = RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(5));
        byte[] multiPayload = MultirangeBinaryPayload(rangePayload);
        byte[] compositePayload = CompositeBinaryPayload(
            ((uint)PgType.Int32, BinaryInt32(1)),
            ((uint)PgType.Text, Encoding.UTF8.GetBytes("x")));

        var buffered = BinaryResult(
            ((uint)PgType.Int32Array, arrayPayload),
            (16402u, rangePayload),
            (16403u, multiPayload),
            ((uint)PgType.Record, compositePayload));
        Assert.Equal([1, 2], buffered.Get(0, 0, PgCodecs.Int32Array));
        AssertRangeEquals(new PgRange<int>(1, true, 5, false), buffered.Get(0, 1, rangeCodec));
        Assert.Single(buffered.Get(0, 2, multirangeCodec).Ranges);
        Assert.Equal("x", buffered.Get(0, 3, recordCodec).Get(1, PgCodecs.Text));

        var reader = NewBinaryReaderForTest();
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(reader);
        try
        {
            Feed(handle, Frame('T', RowDescription(
                ("a", (uint)PgType.Int32Array, PgFormat.Binary),
                ("r", 16402u, PgFormat.Binary),
                ("m", 16403u, PgFormat.Binary),
                ("c", (uint)PgType.Record, PgFormat.Binary))));
            Feed(handle, Frame('D', DataRowBytes(arrayPayload, rangePayload, multiPayload, compositePayload)));

            Assert.Same(reader, await reader.InitializeAsync());
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(buffered.Get(0, 0, PgCodecs.Int32Array), reader.Get(0, PgCodecs.Int32Array));
            AssertRangeEquals(buffered.Get(0, 1, rangeCodec), reader.Get(1, rangeCodec));
            Assert.Equal(
                buffered.Get(0, 2, multirangeCodec).Ranges[0].Lower.Value,
                reader.Get(2, multirangeCodec).Ranges[0].Lower.Value);
            Assert.Equal(
                buffered.Get(0, 3, recordCodec).Get(1, PgCodecs.Text),
                reader.Get(3, recordCodec).Get(1, PgCodecs.Text));
            Assert.Equal(1, reader.Get(3, recordCodec).Get(0, PgCodecs.Int32));
        }
        finally { handle.Free(); }
    }

    // Small payload mutators for the malformed battery (structure rewrites).
    private static byte[] WithHeaderNd(byte[] payload, int ndim)
    {
        byte[] copy = [.. payload];
        BinaryPrimitives.WriteInt32BigEndian(copy, ndim);
        return copy;
    }

    private static byte[] WithDimLength(byte[] payload, int length)
    {
        byte[] copy = [.. payload];
        BinaryPrimitives.WriteInt32BigEndian(copy.AsSpan(12), length);
        return copy;
    }

    private static byte[] WithCount(byte[] payload, int count)
    {
        byte[] copy = [.. payload];
        BinaryPrimitives.WriteInt32BigEndian(copy, count);
        return copy;
    }
}
