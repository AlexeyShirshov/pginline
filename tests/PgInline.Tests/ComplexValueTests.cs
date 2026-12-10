using Xunit;

namespace PgInline.Tests;

/// <summary>Pure managed value types: arrays, ranges, composites, batch commands.</summary>
public sealed class ComplexValueTests
{
    [Theory]
    [InlineData(PgType.Unknown, 0u)]
    [InlineData(PgType.Boolean, 16u)]
    [InlineData(PgType.Int32, 23u)]
    [InlineData(PgType.Text, 25u)]
    [InlineData(PgType.Jsonb, 3802u)]
    [InlineData(PgType.Numeric, 1700u)]
    [InlineData(PgType.Uuid, 2950u)]
    [InlineData(PgType.Xid8, 5069u)]
    public void PgType_StableOids(PgType type, uint expected)
    {
        Assert.Equal(expected, (uint)type);
    }

    [Fact]
    public void PgFormat_Values()
    {
        Assert.Equal(0, (short)PgFormat.Text);
        Assert.Equal(1, (short)PgFormat.Binary);
    }

    [Fact]
    public void ArrayDimension_UpperBoundUsesLowerBound()
    {
        Assert.Equal(1, new PgArrayDimension(5).LowerBound);
        Assert.Equal(5, new PgArrayDimension(5).UpperBound);
        Assert.Equal(2, new PgArrayDimension(5, -2).UpperBound);
    }

    [Fact]
    public void PgArray_VectorIndexedByLowerBound()
    {
        var array = PgArray<int>.Vector(10, 20, PgValue<int>.Null);

        Assert.Equal(1, array.Rank);
        Assert.Equal(3, array.Count);
        Assert.Equal(10, array.GetValue(1).Value);
        Assert.Equal(20, array.GetValue(2).Value);
        Assert.False(array.GetValue(3).HasValue);
        Assert.Throws<IndexOutOfRangeException>(() => array.GetValue(0));
        Assert.Throws<IndexOutOfRangeException>(() => array.GetValue(4));
        Assert.Throws<ArgumentException>(() => array.GetValue());
    }

    [Fact]
    public void PgArray_EmptyVectorHasNoDimensions()
    {
        var empty = PgArray<int>.Vector();
        Assert.Equal(0, empty.Rank);
        Assert.Equal(0, empty.Count);
        Assert.Throws<ArgumentException>(() => empty.GetValue(1));
    }

    [Fact]
    public void PgArray_FromValues()
    {
        var array = PgArray<string>.FromValues(["a", "b"]);
        Assert.Equal(2, array.Count);
        Assert.Equal("b", array.GetValue(2).Value);
    }

    [Fact]
    public void PgArray_RejectsShapeMismatch()
    {
        Assert.Throws<ArgumentException>(() => new PgArray<int>(
            [new PgArrayDimension(2)], [new PgValue<int>(1)]));
        Assert.Throws<ArgumentException>(() => new PgArray<int>(
            [new PgArrayDimension(0)], []));
        Assert.Throws<ArgumentNullException>(() => PgArray<int>.Vector(null!));
    }

    [Fact]
    public void PgRange_BoundsAndEmpty()
    {
        var range = new PgRange<int>(1, true, 5, false);
        Assert.False(range.IsEmpty);
        Assert.Equal(1, range.Lower.Value);
        Assert.True(range.LowerInclusive);
        Assert.Equal(5, range.Upper.Value);
        Assert.False(range.UpperInclusive);

        Assert.True(PgRange<int>.Empty.IsEmpty);
        Assert.False(default(PgRange<int>).IsEmpty);
        Assert.False(default(PgRange<int>).Lower.HasValue);
    }

    [Fact]
    public void PgRange_NullBoundIsNeverInclusive()
    {
        var range = new PgRange<int>(PgValue<int>.Null, true, 5, true);
        Assert.False(range.LowerInclusive);
        Assert.True(range.UpperInclusive);
    }

    [Fact]
    public void PgMultirange_CopiesInputArray()
    {
        var ranges = new[] { PgRange<int>.Empty };
        var multirange = new PgMultirange<int>(ranges);
        ranges[0] = default;
        Assert.True(multirange.Ranges[0].IsEmpty);
    }

    [Fact]
    public void PgComposite_OrdinalTextAndNull()
    {
        var fields = new[]
        {
            new PgCompositeField(1, "id", (uint)PgType.Int32, -1, true),
            new PgCompositeField(2, "label", (uint)PgType.Text, -1, false),
        };
        var composite = new PgComposite(fields, "7", null);

        Assert.Equal(0, composite.GetOrdinal("id"));
        Assert.Equal(1, composite.GetOrdinal("label"));
        Assert.Throws<IndexOutOfRangeException>(() => composite.GetOrdinal("missing"));
        Assert.Equal("7", composite.GetText(0));
        Assert.True(composite.IsNull(1));
        Assert.Throws<ArgumentException>(() => new PgComposite(fields, "only-one"));
    }

    [Fact]
    public void PgBatchCommand_CopiesParametersAndValidatesSql()
    {
        var parameters = new[] { PgParameter.Int32(1) };
        var command = new PgBatchCommand("SELECT $1", parameters);
        parameters[0] = PgParameter.Int32(99);

        Assert.Equal("SELECT $1", command.Sql);
        Assert.Single(command.Parameters);
        Assert.ThrowsAny<ArgumentException>(() => new PgBatchCommand(" "));
        Assert.Throws<ArgumentNullException>(() => new PgBatchCommand("SELECT 1", null!));
        Assert.Throws<ArgumentNullException>(() => new PgBatchCommand("SELECT 1", PgParameter.Int32(1), null!));
    }

    [Fact]
    public void PgCommandOptions_DefaultsAndEquality()
    {
        var token = TestContext.Current.CancellationToken;
        var defaults = new PgCommandOptions();
        Assert.Null(defaults.Timeout);
        Assert.Equal(CancellationToken.None, defaults.CancellationToken);
        Assert.Equal(new PgCommandOptions(token, TimeSpan.FromSeconds(5)),
            new PgCommandOptions(token, TimeSpan.FromSeconds(5)));
        Assert.NotEqual(defaults, new PgCommandOptions(token, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void TemporalAndTid_StructEquality()
    {
        Assert.Equal(new PgInterval(1, 2, 3), new PgInterval(1, 2, 3));
        Assert.NotEqual(new PgInterval(1, 2, 3), new PgInterval(1, 2, 4));
        var (months, days, microseconds) = new PgInterval(1, 2, 3);
        Assert.Equal((1, 2, 3L), (months, days, microseconds));
        Assert.Equal(new PgTid(4, 5), new PgTid(4, 5));
        Assert.Equal(new PgTimeTz(new TimeOnly(1, 2, 3), TimeSpan.FromHours(1)),
            new PgTimeTz(new TimeOnly(1, 2, 3), TimeSpan.FromHours(1)));
    }

    [Fact]
    public void TransactionState_UsesPostgreSqlStatusBytes()
    {
        Assert.Equal((byte)'I', (byte)PgTransactionState.Idle);
        Assert.Equal((byte)'T', (byte)PgTransactionState.Active);
        Assert.Equal((byte)'E', (byte)PgTransactionState.Failed);
        Assert.Equal((byte)0, (byte)PgTransactionState.Unavailable);
    }
}
