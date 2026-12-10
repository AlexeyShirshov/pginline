using Xunit;

namespace PgInline.Tests;

/// <summary>Internal pure helpers exposed via InternalsVisibleTo for testability.</summary>
public sealed class InternalPureTests
{
    [Fact]
    public void PgSqlException_FieldAccessorsAndFallbacks()
    {
        var full = new PgSqlException(new Dictionary<char, string>
        {
            ['M'] = "boom",
            ['C'] = "42601",
            ['V'] = "ERROR",
            ['D'] = "detail",
            ['H'] = "hint",
            ['s'] = "public",
            ['t'] = "tbl",
            ['c'] = "col",
            ['d'] = "int4",
            ['n'] = "constraint",
            ['P'] = "17",
        });
        Assert.Equal("boom", full.Message);
        Assert.Equal("42601", full.SqlState);
        Assert.Equal("ERROR", full.Severity);
        Assert.Equal("detail", full.Detail);
        Assert.Equal("hint", full.Hint);
        Assert.Equal("public", full.SchemaName);
        Assert.Equal("tbl", full.TableName);
        Assert.Equal("col", full.ColumnName);
        Assert.Equal("int4", full.DataTypeName);
        Assert.Equal("constraint", full.ConstraintName);
        Assert.Equal(17, full.Position);

        var severityOnly = new PgSqlException(new Dictionary<char, string> { ['S'] = "FATAL" });
        Assert.Equal("FATAL", severityOnly.Severity);
        Assert.Equal("PostgreSQL query failed", severityOnly.Message);
        Assert.Null(severityOnly.SqlState);
        Assert.Null(severityOnly.Position);

        var badPosition = new PgSqlException(new Dictionary<char, string> { ['P'] = "abc" });
        Assert.Null(badPosition.Position);
    }

    [Fact]
    public void PgCommandOptions_ValidateTimeoutRange()
    {
        new PgCommandOptions(Timeout: TimeSpan.FromSeconds(5)).Validate();
        new PgCommandOptions().Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PgCommandOptions(Timeout: TimeSpan.Zero).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PgCommandOptions(Timeout: TimeSpan.FromSeconds(-1)).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PgCommandOptions(Timeout: TimeSpan.FromMilliseconds(uint.MaxValue)).Validate());
    }

    [Theory]
    [InlineData("share/postgresql/postgres.bki", true)]
    [InlineData("pginline-template.zip", true)]
    [InlineData("lib/postgresql/vector.so", true)]
    [InlineData("", false)]
    [InlineData("a\\b", false)]
    [InlineData("../escape", false)]
    [InlineData("a/../b", false)]
    [InlineData("a/./b", false)]
    [InlineData("a//b", false)]
    [InlineData("./a", false)]
    public void RuntimePackage_SafeRelativePathUniversalCases(string path, bool expected)
    {
        Assert.Equal(expected, RuntimePackage.IsSafeRelativePath(path));
    }

    [Fact]
    public void RuntimePackage_SafeRelativePathRejectsNul()
    {
        Assert.False(RuntimePackage.IsSafeRelativePath("a\0b"));
    }
}
