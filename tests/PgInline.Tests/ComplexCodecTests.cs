using Xunit;

namespace PgInline.Tests;

/// <summary>Array/range/multirange/composite text codecs against synthetic catalog identities.</summary>
public sealed class ComplexCodecTests
{
    private static PgCodec<PgArray<int>> IntArray(char delimiter = ',') =>
        PgCodecs.Array(TestTypeInfo.ArrayOf((uint)PgType.Int32, delimiter), PgCodecs.Int32);

    private static PgCodec<PgArray<string>> TextArray() =>
        PgCodecs.Array(TestTypeInfo.ArrayOf((uint)PgType.Text), PgCodecs.Text);

    [Fact]
    public void ArrayFactory_ValidatesKindElementAndDelimiter()
    {
        Assert.Throws<ArgumentException>(() =>
            PgCodecs.Array(TestTypeInfo.Base((uint)PgType.Int32, "int4"), PgCodecs.Int32));
        Assert.Throws<ArgumentNullException>(() =>
            PgCodecs.Array<int>(TestTypeInfo.ArrayOf((uint)PgType.Int32), null!));
        Assert.Throws<ArgumentException>(() =>
            PgCodecs.Array(TestTypeInfo.ArrayOf((uint)PgType.Int64), PgCodecs.Int32));
        Assert.Throws<NotSupportedException>(() => IntArray('{'));
        Assert.Throws<NotSupportedException>(() => IntArray(' '));
        Assert.Throws<NotSupportedException>(() => IntArray('"'));
        Assert.Throws<NotSupportedException>(() => IntArray('\\'));
        Assert.Throws<NotSupportedException>(() => IntArray('\0'));
    }

    [Fact]
    public void ArrayEncode_QuotesElementsAndNulls()
    {
        var text = IntArray().Encode(PgArray<int>.Vector(1, 2, PgValue<int>.Null));
        Assert.Equal("{\"1\",\"2\",NULL}", text);
    }

    [Fact]
    public void ArrayEncode_EmptyRankZeroIsEmptyBraces()
    {
        Assert.Equal("{}", IntArray().Encode(PgArray<int>.Vector()));
        var decoded = IntArray().Decode("{}");
        Assert.Equal(0, decoded.Rank);
        Assert.Equal(0, decoded.Count);
    }

    [Fact]
    public void ArrayText_RoundTripsSpecialCharacters()
    {
        var codec = TextArray();
        var values = new[] { "a,b", "c\"d", "e\\f", "NULL", "", " plain " };
        var array = PgArray<string>.FromValues(values);
        var decoded = codec.Decode(codec.Encode(array));

        Assert.Equal(values.Length, decoded.Count);
        for (var i = 0; i < values.Length; i++)
            Assert.Equal(values[i], decoded.GetValue(i + 1).Value);
    }

    [Fact]
    public void ArrayText_UnquotedNullLiteralIsSqlNullQuotedIsText()
    {
        var decoded = TextArray().Decode("{NULL,\"NULL\",null}");
        Assert.False(decoded.GetValue(1).HasValue);
        Assert.Equal("NULL", decoded.GetValue(2).Value);
        Assert.False(decoded.GetValue(3).HasValue);
    }

    [Fact]
    public void ArrayMultiDimension_RoundTrips()
    {
        var codec = IntArray();
        var array = new PgArray<int>(
            [new PgArrayDimension(2), new PgArrayDimension(2)],
            PgArray<int>.FromValues([1, 2, 3, 4]).Values);
        var decoded = codec.Decode(codec.Encode(array));

        Assert.Equal(2, decoded.Rank);
        Assert.Equal(1, decoded.GetValue(1, 1).Value);
        Assert.Equal(2, decoded.GetValue(1, 2).Value);
        Assert.Equal(3, decoded.GetValue(2, 1).Value);
        Assert.Equal(4, decoded.GetValue(2, 2).Value);
    }

    [Fact]
    public void ArrayDeclaredBounds_RoundTripAndIndexByLowerBound()
    {
        var codec = IntArray();
        var array = new PgArray<int>([new PgArrayDimension(3, 0)], PgArray<int>.FromValues([7, 8, 9]).Values);
        var text = codec.Encode(array);
        Assert.StartsWith("[0:2]=", text, StringComparison.Ordinal);

        var decoded = codec.Decode(text);
        Assert.Equal(0, decoded.Dimensions[0].LowerBound);
        Assert.Equal(7, decoded.GetValue(0).Value);
        Assert.Equal(9, decoded.GetValue(2).Value);
    }

    [Fact]
    public void ArrayCustomDelimiter_RoundTrips()
    {
        var codec = IntArray(';');
        var decoded = codec.Decode(codec.Encode(PgArray<int>.FromValues([1, 2])));
        Assert.Equal(2, decoded.GetValue(2).Value);
    }

    [Theory]
    [InlineData("not-an-array")]
    [InlineData("{1,2")]
    [InlineData("{1,2}x")]
    [InlineData("{,}")]
    [InlineData("{{1},{2,3}}")]
    [InlineData("{1,{2}}")]
    [InlineData("{{}}")]
    [InlineData("[1:5]={1,2}")]
    [InlineData("[5:1]={1}")]
    public void ArrayDecode_RejectsMalformedInput(string text)
    {
        Assert.Throws<FormatException>(() => IntArray().Decode(text));
    }

    [Fact]
    public void ArrayDecode_RejectsRankAboveSix()
    {
        var declared = "[1:1][1:1][1:1][1:1][1:1][1:1][1:1]={{{{{{{1}}}}}}}";
        Assert.Throws<FormatException>(() => IntArray().Decode(declared));
    }

    [Fact]
    public void ArrayEncode_RejectsNulInElementText()
    {
        var array = PgArray<string>.FromValues(["a\0b"]);
        Assert.Throws<FormatException>(() => TextArray().Encode(array));
    }

    private static PgCodec<PgRange<int>> IntRange() =>
        PgCodecs.Range(TestTypeInfo.RangeOf((uint)PgType.Int32), PgCodecs.Int32);

    [Fact]
    public void RangeFactory_ValidatesKindAndSubtype()
    {
        Assert.Throws<ArgumentException>(() =>
            PgCodecs.Range(TestTypeInfo.Base((uint)PgType.Int32, "int4"), PgCodecs.Int32));
        Assert.Throws<ArgumentException>(() =>
            PgCodecs.Range(TestTypeInfo.RangeOf((uint)PgType.Int64), PgCodecs.Int32));
        Assert.Throws<ArgumentNullException>(() =>
            PgCodecs.Range<int>(TestTypeInfo.RangeOf((uint)PgType.Int32), null!));
    }

    [Fact]
    public void RangeEncode_BoundsAndEmpty()
    {
        Assert.Equal("empty", IntRange().Encode(PgRange<int>.Empty));
        Assert.Equal("[\"1\",\"5\")", IntRange().Encode(new PgRange<int>(1, true, 5, false)));
        Assert.Equal("(,\"5\"]", IntRange().Encode(new PgRange<int>(PgValue<int>.Null, false, 5, true)));
        Assert.Equal("[\"1\",)", IntRange().Encode(new PgRange<int>(1, true, PgValue<int>.Null, false)));
    }

    [Fact]
    public void RangeDecode_BoundsUnboundedAndEmpty()
    {
        var bounded = IntRange().Decode("[1,5)");
        Assert.Equal(1, bounded.Lower.Value);
        Assert.True(bounded.LowerInclusive);
        Assert.False(bounded.UpperInclusive);

        var unbounded = IntRange().Decode("(,5]");
        Assert.False(unbounded.Lower.HasValue);
        Assert.True(unbounded.UpperInclusive);

        Assert.True(IntRange().Decode("empty").IsEmpty);
    }

    [Fact]
    public void RangeText_RoundTrips_quotedBoundaries()
    {
        var codec = PgCodecs.Range(TestTypeInfo.RangeOf((uint)PgType.Text), PgCodecs.Text);
        var range = new PgRange<string>("a,b", true, "c", true);
        var decoded = codec.Decode(codec.Encode(range));
        Assert.Equal("a,b", decoded.Lower.Value);
        Assert.Equal("c", decoded.Upper.Value);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("[1,2")]
    [InlineData("[1,2}x")]
    [InlineData("[x,2]")]
    public void RangeDecode_RejectsMalformedInput(string text)
    {
        Assert.Throws<FormatException>(() => IntRange().Decode(text));
    }

    [Fact]
    public void Multirange_RoundTripsAndEmptyInput()
    {
        var codec = PgCodecs.Multirange(TestTypeInfo.MultirangeOf((uint)PgType.Int32), PgCodecs.Int32);
        var multirange = new PgMultirange<int>(
            new PgRange<int>(1, true, 2, false), new PgRange<int>(5, true, 6, true));
        var decoded = codec.Decode(codec.Encode(multirange));

        Assert.Equal(2, decoded.Ranges.Count);
        Assert.Equal(2, decoded.Ranges[0].Upper.Value);
        Assert.Equal(6, decoded.Ranges[1].Upper.Value);
        Assert.Empty(codec.Decode("{}").Ranges);
        Assert.Single(codec.Decode("{empty}").Ranges);
        Assert.True(codec.Decode("{empty}").Ranges[0].IsEmpty);
    }

    [Fact]
    public void Multirange_DecodeRejectsTrailingData()
    {
        var codec = PgCodecs.Multirange(TestTypeInfo.MultirangeOf((uint)PgType.Int32), PgCodecs.Int32);
        Assert.Throws<FormatException>(() => codec.Decode("{[1,2)}tail"));
        Assert.Throws<FormatException>(() => codec.Decode(""));
    }

    private static PgCompositeField[] TwoFields() =>
    [
        new PgCompositeField(1, "id", (uint)PgType.Int32, -1, true),
        new PgCompositeField(2, "label", (uint)PgType.Text, -1, false),
    ];

    [Fact]
    public void CompositeCodec_RoundTripsNullsAndQuoting()
    {
        var codec = PgCodecs.Record(TwoFields());
        var composite = new PgComposite(TwoFields(), "7", null);
        var decoded = codec.Decode(codec.Encode(composite));
        Assert.Equal("7", decoded.GetText(0));
        Assert.True(decoded.IsNull(1));

        var quoted = new PgComposite(TwoFields(), "1", "a\"b\\c,d");
        var roundTripped = codec.Decode(codec.Encode(quoted));
        Assert.Equal("a\"b\\c,d", roundTripped.GetText(1));
    }

    [Fact]
    public void CompositeCodec_DoubledQuotesDecode()
    {
        var codec = PgCodecs.Record(TwoFields());
        var decoded = codec.Decode("(\"a\"\"b\",plain)");
        Assert.Equal("a\"b", decoded.GetText(0));
        Assert.Equal("plain", decoded.GetText(1));
    }

    [Fact]
    public void CompositeCodec_EmptyRecordRoundTrips()
    {
        var codec = PgCodecs.Record(Array.Empty<PgCompositeField>());
        var decoded = codec.Decode(codec.Encode(new PgComposite(Array.Empty<PgCompositeField>())));
        Assert.Empty(decoded.Values);
    }

    [Fact]
    public void CompositeFactory_ValidatesKindAndShape()
    {
        Assert.Throws<ArgumentException>(() =>
            PgCodecs.Composite(TestTypeInfo.Base((uint)PgType.Record, "record"), TwoFields()));
        Assert.Throws<ArgumentNullException>(() => PgCodecs.Record(null!));
        Assert.Throws<ArgumentNullException>(() =>
            PgCodecs.Record(new PgCompositeField[] { TwoFields()[0], null! }));
        var codec = PgCodecs.Record(TwoFields());
        var otherShape = new PgComposite(
            [new PgCompositeField(1, "other", (uint)PgType.Int32, -1, true), TwoFields()[1]], "1", "x");
        Assert.Throws<ArgumentException>(() => codec.Encode(otherShape));
        Assert.Throws<FormatException>(() => codec.Decode("only-one-field-no-parens"));
        Assert.Throws<FormatException>(() => codec.Decode("(1,2)trailing"));
        Assert.Throws<FormatException>(() => codec.Decode("(1)"));
        var typed = PgCodecs.Composite(TestTypeInfo.CompositeOf(), TwoFields());
        Assert.Equal((uint)PgType.Record, PgCodecs.Record(TwoFields()).TypeOid);
        Assert.Equal(1004u, typed.TypeOid);
    }

    private static PgResult Int32ArrayResult(string? text, uint oid = 1007u) => new(
        ["?column?"], [new string?[] { text }])
    {
        Fields = [new PgField("?column?", oid, 0, 0, -1, -1, PgFormat.Text)],
    };

    [Fact]
    public void Int32Array_BoundValueReadsBackThroughTypedResultAccessor()
    {
        // Bind through the public parameter factory, then read the same text
        // representation through PgResult.Get/GetValue with the codec.
        var bound = PgParameter.Int32Array([4, 5, -6]);
        Assert.Equal("{\"4\",\"5\",\"-6\"}", PgCodecs.Int32Array.Encode([4, 5, -6]));
        string text = PgCodecs.Int32Array.Encode([4, 5, -6]);
        var result = Int32ArrayResult(text);
        Assert.Equal(text, EncodingTextOf(bound));
        Assert.Equal(new[] { 4, 5, -6 }, result.Get<int[]>(0, 0, PgCodecs.Int32Array));

        var value = result.GetValue(0, 0, PgCodecs.Int32Array);
        Assert.True(value.HasValue);
        Assert.Equal(new[] { 4, 5, -6 }, value.Value);
    }

    private static string EncodingTextOf(PgParameter parameter) =>
        System.Text.Encoding.UTF8.GetString(parameter.Payload!);

    [Fact]
    public void Int32Array_ReadsOrdinaryAndEmptyResults()
    {
        Assert.Equal(new[] { 1, 2, 3 }, Int32ArrayResult("{\"1\",\"2\",\"3\"}").Get<int[]>(0, 0, PgCodecs.Int32Array));
        Assert.Equal(new[] { 7, 8, 9 }, Int32ArrayResult("[0:2]={7,8,9}").Get<int[]>(0, 0, PgCodecs.Int32Array));

        var empty = Int32ArrayResult("{}");
        Assert.False(empty.IsNull(0, 0));
        Assert.Empty(empty.Get<int[]>(0, 0, PgCodecs.Int32Array));
        var emptyValue = empty.GetValue(0, 0, PgCodecs.Int32Array);
        Assert.True(emptyValue.HasValue);
        Assert.Empty(emptyValue.Value);
    }

    [Fact]
    public void Int32Array_SqlNullFollowsExistingPgValueContract()
    {
        var result = Int32ArrayResult(null);

        Assert.True(result.IsNull(0, 0));
        var value = result.GetValue(0, 0, PgCodecs.Int32Array);
        Assert.False(value.HasValue);
        Assert.Throws<InvalidOperationException>(() => _ = value.Value);
        Assert.Throws<InvalidOperationException>(() => result.Get<int[]>(0, 0, PgCodecs.Int32Array));
    }

    [Fact]
    public void Int32Array_NullElementFailsInsteadOfDroppingOrSubstituting()
    {
        var result = Int32ArrayResult("{\"1\",NULL,\"3\"}");

        Assert.Throws<InvalidOperationException>(() => result.Get<int[]>(0, 0, PgCodecs.Int32Array));
        Assert.Throws<InvalidOperationException>(() => result.GetValue(0, 0, PgCodecs.Int32Array));
        Assert.Throws<InvalidOperationException>(() => PgCodecs.Int32Array.Decode("{1,NULL,3}"));
    }

    [Fact]
    public void Int32Array_MultidimensionalResultFailsInsteadOfFlattening()
    {
        Assert.Throws<InvalidOperationException>(() =>
            Int32ArrayResult("{{1,2},{3,4}}").Get<int[]>(0, 0, PgCodecs.Int32Array));
        Assert.Throws<InvalidOperationException>(() => PgCodecs.Int32Array.Decode("{{1,2},{3,4}}"));
    }

    [Fact]
    public void Int32Array_TypedResultAccessorRejectsWrongOid()
    {
        var result = Int32ArrayResult("{\"1\"}", oid: (uint)PgType.Int64);
        Assert.Throws<InvalidCastException>(() => result.Get<int[]>(0, 0, PgCodecs.Int32Array));
    }
}
