using Xunit;

namespace PgInline.Tests;

/// <summary>pgvector and bit codecs against synthetic catalog identities.</summary>
public sealed class VectorCodecTests
{
    private static PgTypeInfo VectorType(string name, uint oid = 9800) =>
        new(oid, "public", name, PgTypeKind.Base, 0, 0, 0, ',', 0, 0, 0, 0);

    [Fact]
    public void VectorFactory_ValidatesTypeIdentity()
    {
        Assert.Throws<ArgumentNullException>(() => PgCodecs.Vector(null!));
        Assert.Throws<ArgumentException>(() => PgCodecs.Vector(VectorType("halfvec")));
        Assert.Throws<ArgumentException>(() => PgCodecs.Vector(VectorType("vector", 0)));
        Assert.Throws<ArgumentException>(() =>
            PgCodecs.Vector(new PgTypeInfo(9800, "public", "vector", PgTypeKind.Array, 0, 0, 0, ',', 0, 0, 0, 0)));
        Assert.Throws<ArgumentException>(() => PgCodecs.HalfVector(VectorType("vector")));
        Assert.Throws<ArgumentException>(() => PgCodecs.SparseVector(VectorType("vector")));
    }

    [Fact]
    public void Vector_EncodeDecodeRoundTrip()
    {
        var codec = PgCodecs.Vector(VectorType("vector"));
        Assert.Equal("[1.5,-0.25,3]", codec.Encode([1.5f, -0.25f, 3f]));
        Assert.Equal(new[] { 1.5f, -0.25f, 3f }, codec.Decode("[1.5,-0.25,3]"));
    }

    [Fact]
    public void Vector_EncodeRejectsEmptyAndNonFinite()
    {
        var codec = PgCodecs.Vector(VectorType("vector"));
        Assert.Throws<ArgumentException>(() => codec.Encode([]));
        Assert.Throws<ArgumentException>(() => codec.Encode([1f, float.NaN]));
        Assert.Throws<ArgumentException>(() => codec.Encode([float.PositiveInfinity]));
    }

    [Fact]
    public void Vector_BindUsesBinaryFormat()
    {
        var bound = PgCodecs.Vector(VectorType("vector")).Bind([1f, 2f]);
        Assert.Equal(9800u, bound.TypeOid);
        Assert.Equal(PgFormat.Binary, bound.Format);
        Assert.False(bound.IsNull);
    }

    [Theory]
    [InlineData("1,2")]
    [InlineData("[NaN]")]
    [InlineData("[Infinity]")]
    [InlineData("[]")]
    public void VectorDecode_RejectsMalformedInput(string text)
    {
        var codec = PgCodecs.Vector(VectorType("vector"));
        Assert.ThrowsAny<FormatException>(() => codec.Decode(text));
    }

    [Fact]
    public void HalfVector_RoundTripsAndRejects()
    {
        var codec = PgCodecs.HalfVector(VectorType("halfvec", 9801));
        var values = new[] { (Half)1.5f, (Half)(-2f) };
        Assert.Equal(values, codec.Decode(codec.Encode(values)));
        Assert.Throws<ArgumentException>(() => codec.Encode([(Half)float.PositiveInfinity]));
        Assert.Throws<FormatException>(() => codec.Decode("[65520]"));
        Assert.False(codec.Bind(values).IsNull);
    }

    [Fact]
    public void SparseVector_EncodeDecodeRoundTrip()
    {
        var codec = PgCodecs.SparseVector(VectorType("sparsevec", 9802));
        var sparse = new PgSparseVector(5, [0, 2], [1.5f, -2f]);
        Assert.Equal("{1:1.5,3:-2}/5", codec.Encode(sparse));
        var decoded = codec.Decode("{1:1.5,3:-2}/5");
        Assert.Equal(5, decoded.Dimension);
        Assert.Equal(new[] { 0, 2 }, decoded.Indices);
        Assert.Equal(new[] { 1.5f, -2f }, decoded.Values);
        Assert.Equal(PgFormat.Binary, codec.Bind(sparse).Format);
    }

    [Fact]
    public void SparseVector_EmptyRoundTrips()
    {
        var codec = PgCodecs.SparseVector(VectorType("sparsevec", 9802));
        var decoded = codec.Decode("{}/3");
        Assert.Equal(3, decoded.Dimension);
        Assert.Empty(decoded.Indices);
        Assert.Equal("{}/3", codec.Encode(decoded));
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-braces/3")]
    [InlineData("{1:2.5}")]
    [InlineData("{1}/3")]
    public void SparseDecode_RejectsMalformedInput(string text)
    {
        var codec = PgCodecs.SparseVector(VectorType("sparsevec", 9802));
        Assert.ThrowsAny<Exception>(() => codec.Decode(text));
    }

    [Fact]
    public void SparseDecode_RejectsZeroIndexAndZeroValue()
    {
        var codec = PgCodecs.SparseVector(VectorType("sparsevec", 9802));
        Assert.Throws<ArgumentException>(() => codec.Decode("{0:1.5}/3"));
        Assert.Throws<ArgumentException>(() => codec.Decode("{1:0}/3"));
    }

    [Fact]
    public void SparseVectorConstructor_ValidatesDimensionIndicesAndValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PgSparseVector(0, [], []));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PgSparseVector(1_000_000_001, [], []));
        Assert.Throws<ArgumentNullException>(() => new PgSparseVector(3, null!, []));
        Assert.Throws<ArgumentException>(() => new PgSparseVector(3, [0, 1], [1f]));
        Assert.Throws<ArgumentException>(() => new PgSparseVector(3, [2, 1], [1f, 1f]));
        Assert.Throws<ArgumentException>(() => new PgSparseVector(3, [1, 1], [1f, 1f]));
        Assert.Throws<ArgumentException>(() => new PgSparseVector(3, [-1], [1f]));
        Assert.Throws<ArgumentException>(() => new PgSparseVector(3, [3], [1f]));
        Assert.Throws<ArgumentException>(() => new PgSparseVector(3, [0], [0f]));
        Assert.Throws<ArgumentException>(() => new PgSparseVector(3, [0], [float.NaN]));
    }

    [Fact]
    public void BitVector_ValidatesAndRoundTrips()
    {
        var codec = PgCodecs.BitVector(TestTypeInfo.Base((uint)PgType.Varbit, "varbit"));
        Assert.Equal("0101", codec.Encode("0101"));
        Assert.Equal("0101", codec.Decode("0101"));
        Assert.Equal("", codec.Decode(""));
        Assert.Throws<FormatException>(() => codec.Encode("0102"));
        Assert.Throws<FormatException>(() => codec.Decode("01a0"));
        var bound = codec.Bind("101");
        Assert.Equal(PgFormat.Binary, bound.Format);
        Assert.False(bound.IsNull);
    }

    [Fact]
    public void BitVectorFactory_ValidatesType()
    {
        Assert.Throws<ArgumentNullException>(() => PgCodecs.BitVector(null!));
        Assert.Throws<ArgumentException>(() =>
            PgCodecs.BitVector(TestTypeInfo.Base((uint)PgType.Int32, "int4")));
    }
}
