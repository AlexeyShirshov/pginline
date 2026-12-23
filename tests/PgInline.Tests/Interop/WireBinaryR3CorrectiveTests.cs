using System.Text;
using Xunit;

namespace PgInline.Tests;

/// <summary>Corrective round for CHECK recheck r2 (issue #90 step-3, attempt n=2,
/// test-only): field/element-level text-oracle comparisons (ACT-ORACLE-1), the
/// bounded enumerated element-type breadth set (ACT-BREADTH-1), and the F-90-5
/// route residuals (ACT-F905-ROUTE-1). The Mixed deferred-half restoration
/// (ACT-S3-MIX-1) lives inside BinaryMixed_R2AndArrayDecodeSameRow_F90_1 in
/// WireBinaryResultTests.cs. Builders/helpers are shared with the step-3 R3
/// cases in the same partial class; oracles below are text-path decodes
/// (codec.Decode(literal text)) compared field-by-field/element-by-element
/// against the binary decodes — not bare literals.</summary>
public sealed partial class WireBinaryResultTests
{
    private static PgCompositeField[] CorrectiveInnerFields() =>
    [
        new(1, "x", (uint)PgType.Int32, -1, false),
        new(2, "y", (uint)PgType.Text, -1, false),
    ];

    private static byte[] CorrectiveInnerPayload(int x, string? y) =>
        CompositeBinaryPayload(
            ((uint)PgType.Int32, BinaryInt32(x)),
            ((uint)PgType.Text, y is null ? null : Encoding.UTF8.GetBytes(y)));

    private static PgCodec<PgComposite> CorrectiveInnerCodec(uint oid = 16421) =>
        PgCodecs.Composite(BinaryCompositeTypeOf(oid), CorrectiveInnerFields());

    private static void AssertInnerCompositeEqual(PgComposite expected, PgComposite actual)
    {
        Assert.Equal(expected.IsNull(0), actual.IsNull(0));
        Assert.Equal(expected.IsNull(1), actual.IsNull(1));
        if (!expected.IsNull(0)) Assert.Equal(expected.Get(0, PgCodecs.Int32), actual.Get(0, PgCodecs.Int32));
        if (!expected.IsNull(1)) Assert.Equal(expected.Get(1, PgCodecs.Text), actual.Get(1, PgCodecs.Text));
    }

    // --- ACT-ORACLE-1: element-level text oracle, array of composites ----------

    [Fact]
    public void BinaryDecode_ArrayOfCompositeTextOracle_F90_3()
    {
        var innerCodec = CorrectiveInnerCodec();
        var arrayCodec = PgCodecs.Array(BinaryArrayTypeOf(16431, 16421u), innerCodec);
        byte[] payload = ArrayBinaryPayload(16421u, [(2, 1)],
            CorrectiveInnerPayload(1, "a"), CorrectiveInnerPayload(2, null));
        var binary = arrayCodec.DecodeBinary(payload);
        // Text oracle: canonical array text of composite elements, decoded
        // through the text path (element token -> inner codec text decode).
        var oracle = arrayCodec.Decode("{\"(1,a)\",\"(2,)\"}");
        Assert.Equal(oracle.Dimensions, binary.Dimensions);
        AssertInnerCompositeEqual(oracle.GetValue(1).Value, binary.GetValue(1).Value);
        AssertInnerCompositeEqual(oracle.GetValue(2).Value, binary.GetValue(2).Value);
    }

    // --- ACT-ORACLE-1: element-level text oracle, array of ranges -------------

    [Fact]
    public void BinaryDecode_ArrayOfRangeTextOracle_F90_3()
    {
        var rangeCodec = BinaryIntRangeCodec();
        var arrayCodec = PgCodecs.Array(BinaryArrayTypeOf(16432, 16402u), rangeCodec);
        byte[] payload = ArrayBinaryPayload(16402u, [(2, 1)],
            RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(5)),
            RangeBinaryPayload(0x01, null, null));
        var binary = arrayCodec.DecodeBinary(payload);
        var oracle = arrayCodec.Decode("{\"[1,5)\",empty}");
        AssertRangeEquals(oracle.GetValue(1).Value, binary.GetValue(1).Value);
        AssertRangeEquals(oracle.GetValue(2).Value, binary.GetValue(2).Value);
    }

    // --- ACT-BREADTH-1: array of multiranges (multirange as element type) -----

    [Fact]
    public void BinaryDecode_ArrayOfMultirangeTextOracle_F90_3()
    {
        var multirangeCodec = BinaryIntMultirangeCodec();
        var arrayCodec = PgCodecs.Array(BinaryArrayTypeOf(16433, 16403u), multirangeCodec);
        byte[] element = MultirangeBinaryPayload(
            RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(2)),
            RangeBinaryPayload(0x06, BinaryInt32(5), BinaryInt32(6)));
        byte[] payload = ArrayBinaryPayload(16403u, [(1, 1)], element);
        var binary = arrayCodec.DecodeBinary(payload);
        string oracleText = "{\"" + "{[1,2),[5,6]}" + "\"}";
        var oracle = arrayCodec.Decode(oracleText);
        var oracleElement = oracle.GetValue(1).Value;
        var binaryElement = binary.GetValue(1).Value;
        Assert.Equal(oracleElement.Ranges.Count, binaryElement.Ranges.Count);
        for (int i = 0; i < oracleElement.Ranges.Count; i++)
            AssertRangeEquals(oracleElement.Ranges[i], binaryElement.Ranges[i]);
    }

    // --- ACT-ORACLE-1: field-level text oracle, composite in composite --------

    [Fact]
    public void BinaryDecode_CompositeInCompositeTextOracle_F90_3()
    {
        var innerCodec = CorrectiveInnerCodec();
        var outerFields = new PgCompositeField[]
        {
            new(1, "inner", 16421u, -1, false),
            new(2, "id", (uint)PgType.Int32, -1, false),
        };
        var outerCodec = PgCodecs.Composite(BinaryCompositeTypeOf(16435), outerFields);
        byte[] payload = CompositeBinaryPayload(
            (16421u, CorrectiveInnerPayload(42, "deep")),
            ((uint)PgType.Int32, BinaryInt32(7)));
        var binary = outerCodec.DecodeBinary(payload);
        // Field-level text oracle (F-90-2 form): the sibling text composite
        // decoded through the text path, nested field read through the same
        // inner codec's text decode.
        var oracle = outerCodec.Decode("(\"(42,deep)\",7)");
        AssertInnerCompositeEqual(oracle.Get(0, innerCodec), binary.Get(0, innerCodec));
        Assert.Equal(oracle.Get(1, PgCodecs.Int32), binary.Get(1, PgCodecs.Int32));
    }

    // --- ACT-ORACLE-1: field-level text oracle, range field in composite ------

    [Fact]
    public void BinaryDecode_CompositeRangeFieldTextOracle_F90_3()
    {
        var rangeCodec = BinaryIntRangeCodec();
        var outerFields = new PgCompositeField[]
        {
            new(1, "rng", 16402u, -1, false),
            new(2, "label", (uint)PgType.Text, -1, false),
        };
        var outerCodec = PgCodecs.Composite(BinaryCompositeTypeOf(16436), outerFields);
        byte[] payload = CompositeBinaryPayload(
            (16402u, RangeBinaryPayload(0x02, BinaryInt32(1), BinaryInt32(5))),
            ((uint)PgType.Text, Encoding.UTF8.GetBytes("x")));
        var binary = outerCodec.DecodeBinary(payload);
        // Field-level text oracle: text composite -> range field via the range
        // codec's text decode (the F-90-2 codec.Decode(text) form), compared
        // against the binary field read via ReadBinary. This demonstrates the
        // text representation exists at field level even though the binary
        // PgComposite's own GetText projection refuses for range fields.
        var oracle = outerCodec.Decode("(\"[1,5)\",x)");
        AssertRangeEquals(oracle.Get(0, rangeCodec), binary.Get(0, rangeCodec));
        Assert.Equal(oracle.Get(1, PgCodecs.Text), binary.Get(1, PgCodecs.Text));
    }

    // --- ACT-ORACLE-1: field-level text oracle, multirange field in composite -

    [Fact]
    public void BinaryDecode_CompositeMultirangeFieldTextOracle_F90_3()
    {
        var multirangeCodec = BinaryIntMultirangeCodec();
        var outerFields = new PgCompositeField[]
        {
            new(1, "multi", 16403u, -1, false),
            new(2, "label", (uint)PgType.Text, -1, false),
        };
        var outerCodec = PgCodecs.Composite(BinaryCompositeTypeOf(16437), outerFields);
        byte[] payload = CompositeBinaryPayload(
            (16403u, MultirangeBinaryPayload(RangeBinaryPayload(0x02, BinaryInt32(3), BinaryInt32(7)))),
            ((uint)PgType.Text, Encoding.UTF8.GetBytes("x")));
        var binary = outerCodec.DecodeBinary(payload);
        var oracle = outerCodec.Decode("(\"{[3,7)}\",x)");
        var oracleField = oracle.Get(0, multirangeCodec);
        var binaryField = binary.Get(0, multirangeCodec);
        Assert.Equal(oracleField.Ranges.Count, binaryField.Ranges.Count);
        for (int i = 0; i < oracleField.Ranges.Count; i++)
            AssertRangeEquals(oracleField.Ranges[i], binaryField.Ranges[i]);
        Assert.Equal(oracle.Get(1, PgCodecs.Text), binary.Get(1, PgCodecs.Text));
    }

    // --- ACT-BREADTH-1: non-int/non-text cohort elements (numeric, float64) ---

    [Fact]
    public void BinaryDecode_ArrayOfNumericTextOracle_F90_1()
    {
        var codec = PgCodecs.Array(BinaryArrayTypeOf(16438, (uint)PgType.Numeric), PgCodecs.Numeric);
        byte[] payload = ArrayBinaryPayload((uint)PgType.Numeric, [(3, 1)],
            NumericPayload("1.5"), NumericPayload("-2.25"), null);
        var binary = codec.DecodeBinary(payload);
        var oracle = codec.Decode("{\"1.5\",\"-2.25\",NULL}");
        Assert.Equal(oracle.Dimensions, binary.Dimensions);
        Assert.Equal(oracle.GetValue(1).Value, binary.GetValue(1).Value);
        Assert.Equal(oracle.GetValue(2).Value, binary.GetValue(2).Value);
        Assert.False(binary.GetValue(3).HasValue);
    }

    [Fact]
    public void BinaryDecode_ArrayOfFloat64TextOracle_F90_1()
    {
        var codec = PgCodecs.Array(BinaryArrayTypeOf(16439, (uint)PgType.Float64), PgCodecs.Float64);
        byte[] payload = ArrayBinaryPayload((uint)PgType.Float64, [(2, 1)],
            PayloadOf(PgParameter.Float64(1.5)), PayloadOf(PgParameter.Float64(-2.25)));
        var binary = codec.DecodeBinary(payload);
        var oracle = codec.Decode("{\"1.5\",\"-2.25\"}");
        Assert.Equal(oracle.Dimensions, binary.Dimensions);
        Assert.Equal(oracle.GetValue(1).Value, binary.GetValue(1).Value);
        Assert.Equal(oracle.GetValue(2).Value, binary.GetValue(2).Value);
    }

    // --- ACT-F905-ROUTE-1: generic OID-1007 route + deferred range subtypes ---

    [Fact]
    public void BinaryRefusal_GenericArrayUnknownElementOid_F90_5()
    {
        byte[] payload = ArrayBinaryPayload(99999u, [(1, 1)], BinaryInt32(1));
        var result = BinaryResult(((uint)PgType.Int32Array, payload));
        Assert.Throws<NotSupportedException>(() => result.Get<int[]>(0, 0));
        Assert.Throws<NotSupportedException>(() => result.Get<PgArray<int>>(0, 0));
    }

    [Fact]
    public void BinaryRefusal_EnumRangeSubtype_F90_5()
    {
        var enumInfo = new PgTypeInfo(16400, "public", "mood", PgTypeKind.Enum, 0, 0, 0, ',', 0, 0, 0, 0);
        var rangeCodec = PgCodecs.Range(BinaryRangeTypeOf(16440, 16400u), PgCodecs.EnumLabel(enumInfo));
        byte[] payload = RangeBinaryPayload(0x06, Encoding.UTF8.GetBytes("happy"), Encoding.UTF8.GetBytes("ok"));
        Assert.Throws<NotSupportedException>(() => rangeCodec.DecodeBinary(payload));
        var result = BinaryResult((16440u, payload));
        Assert.Throws<NotSupportedException>(() => result.Get(0, 0, rangeCodec));
        // S4-sup conversion (step-4): same payload with a complete fake
        // enum mapping decodes the range bounds through the element codec.
        var catalog = new FakeBinaryCatalog();
        catalog.Enums[16400] = [new("happy"), new("ok")];
        var decoded = BinaryResultWithCatalog(catalog, (16440u, payload)).Get(0, 0, rangeCodec);
        Assert.Equal("happy", decoded.Lower.Value);
        Assert.Equal("ok", decoded.Upper.Value);
    }

    [Fact]
    public void BinaryRefusal_CustomRangeSubtype_F90_5()
    {
        var customCodec = new PgCodec<int>(99998, v => v.ToString(), int.Parse,
            encodeBinary: v => BinaryInt32(v));
        var rangeCodec = PgCodecs.Range(BinaryRangeTypeOf(16441, 99998u), customCodec);
        byte[] payload = RangeBinaryPayload(0x06, BinaryInt32(7), BinaryInt32(9));
        Assert.Throws<NotSupportedException>(() => rangeCodec.DecodeBinary(payload));
        var result = BinaryResult((16441u, payload));
        Assert.Throws<NotSupportedException>(() => result.Get(0, 0, rangeCodec));
    }
}
