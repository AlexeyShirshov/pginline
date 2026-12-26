using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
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

/// <summary>
/// Managed lifetime-latch transitions (issue #87, L-87-1) exercised without an
/// engine: ReleaseLifetime is pure managed state logic under s_openGate.
/// Open itself is not called here: the Active/Poisoned refusal precedes the
/// native ABI probe in PgInline.Open, but reaching it in a unit host depends
/// on the glibc/native ordering, so live overlap refusal stays with the
/// integration/smoke lane (S-87). The process-wide static state is saved and
/// restored around every test; tests in this class run sequentially.
/// </summary>
public sealed class LifetimeStateTransitionTests
{
    [DynamicallyAccessedMembers(
        DynamicallyAccessedMemberTypes.NonPublicNestedTypes
        | DynamicallyAccessedMemberTypes.NonPublicFields
        | DynamicallyAccessedMemberTypes.NonPublicMethods
        | DynamicallyAccessedMemberTypes.PublicConstructors
        | DynamicallyAccessedMemberTypes.NonPublicConstructors)]
    private static readonly Type s_engineType = typeof(global::PgInline.PgInline);
    private static readonly Type s_lifetimeStateType =
        s_engineType.GetNestedType("LifetimeState", BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_stateField =
        s_engineType.GetField("s_lifetimeState", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly FieldInfo s_closeCleanField =
        s_engineType.GetField("_closeClean", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo s_releaseLifetime =
        s_engineType.GetMethod("ReleaseLifetime", BindingFlags.NonPublic | BindingFlags.Instance)!;

    [Fact]
    public void ReleaseLifetime_CleanCloseFromActive_BecomesCleanlyClosed()
    {
        var original = s_stateField.GetValue(null);
        try
        {
            SetState(nameof(State.Active));
            ReleaseLifetime(closeClean: true);
            Assert.Equal(nameof(State.CleanlyClosed), StateName());
        }
        finally { s_stateField.SetValue(null, original); }
    }

    [Fact]
    public void ReleaseLifetime_UncleanCloseFromActive_BecomesPoisoned()
    {
        var original = s_stateField.GetValue(null);
        try
        {
            SetState(nameof(State.Active));
            ReleaseLifetime(closeClean: false);
            Assert.Equal(nameof(State.Poisoned), StateName());
        }
        finally { s_stateField.SetValue(null, original); }
    }

    [Fact]
    public void ReleaseLifetime_WhenNeverStarted_DoesNotChangeState()
    {
        var original = s_stateField.GetValue(null);
        try
        {
            SetState(nameof(State.NeverStarted));
            ReleaseLifetime(closeClean: true);
            Assert.Equal(nameof(State.NeverStarted), StateName());
            ReleaseLifetime(closeClean: false);
            Assert.Equal(nameof(State.NeverStarted), StateName());
        }
        finally { s_stateField.SetValue(null, original); }
    }

    [Fact]
    public void ReleaseLifetime_WhenCleanlyClosed_StaysCleanlyClosed()
    {
        var original = s_stateField.GetValue(null);
        try
        {
            SetState(nameof(State.CleanlyClosed));
            ReleaseLifetime(closeClean: false);
            Assert.Equal(nameof(State.CleanlyClosed), StateName());
        }
        finally { s_stateField.SetValue(null, original); }
    }

    private enum State { NeverStarted, Active, CleanlyClosed, Poisoned }

    private static void SetState(string name) =>
        s_stateField.SetValue(null, Enum.Parse(s_lifetimeStateType, name));

    private static string StateName() => s_stateField.GetValue(null)!.ToString()!;

    private static void ReleaseLifetime(bool closeClean)
    {
        // Uninitialized instance: ReleaseLifetime touches only _closeClean and
        // the static gate/state, so no dispatcher thread or engine is started.
        var engine = RuntimeHelpers.GetUninitializedObject(s_engineType);
        s_closeCleanField.SetValue(engine, closeClean);
        s_releaseLifetime.Invoke(engine, null);
    }
}

/// <summary>
/// Pure gated-COPY shape parse (<c>ParseGatedCopySql</c>): PostgreSQL 17
/// COPY syntax equivalence for the managed gated guard — the
/// <c>[WITH] (option [, ...])</c> modern form, the pre-9.0 legacy
/// trailing <c>BINARY</c>/<c>CSV</c> forms (with or without
/// <c>WITH</c>), the pre-7.3 leading <c>BINARY</c> and
/// <c>[USING] DELIMITERS</c> forms, and PostgreSQL identifier folding
/// (unquoted names lower-cased, quoted names preserved verbatim).
/// Rejection semantics stay the guard's: wrong direction/target is
/// 0A000 matching-API, extra statements are 0A000 exactly-one.
/// </summary>
public sealed class GatedCopyParseTests
{
    private static global::PgInline.PgInline.GatedCopyParse Parse(string sql, bool import = true) =>
        global::PgInline.PgInline.ParseGatedCopySql(sql, import);

    private static void AssertGuardCode(string sqlState, Action action)
    {
        var error = Assert.Throws<PgSqlException>(action);
        Assert.Equal(sqlState, error.SqlState);
    }

    [Theory]
    // Modern parenthesized options, WITH optional (PG 17 synopsis).
    [InlineData("COPY t FROM STDIN (FORMAT binary)", true, true)]
    [InlineData("COPY t FROM STDIN WITH (FORMAT binary)", true, true)]
    [InlineData("COPY t FROM STDIN WITH (FORMAT binary);", true, true)]
    [InlineData("copy t from stdin with (format binary)", true, true)]
    [InlineData("COPY t FROM STDIN WITH (FORMAT csv, HEADER true)", true, false)]
    [InlineData("COPY t FROM STDIN (FORMAT text)", true, false)]
    [InlineData("COPY t TO STDOUT WITH (FORMAT binary)", false, true)]
    // Legacy trailing forms (still supported since before PG 9.0):
    // [WITH] BINARY / CSV as independent keywords, with their sequels.
    [InlineData("COPY t FROM STDIN WITH BINARY", true, true)]
    [InlineData("COPY t FROM STDIN BINARY", true, true)]
    [InlineData("COPY t TO STDOUT WITH BINARY", false, true)]
    [InlineData("COPY t FROM STDIN WITH CSV", true, false)]
    [InlineData("COPY t FROM STDIN WITH CSV HEADER", true, false)]
    [InlineData("COPY t FROM STDIN WITH CSV FORCE NOT NULL Id, Label", true, false)]
    [InlineData("COPY t TO STDOUT WITH CSV FORCE QUOTE Id, Label", false, false)]
    [InlineData("COPY t FROM STDIN CSV HEADER", true, false)]
    [InlineData("COPY t FROM STDIN WITH DELIMITER ',' NULL '\\N' CSV HEADER", true, false)]
    [InlineData("COPY t FROM STDIN WITH NULL AS '\\N'", true, false)]
    [InlineData("COPY t FROM STDIN WITH FREEZE", true, false)]
    // Pre-7.3 forms, also still supported.
    [InlineData("COPY BINARY t FROM STDIN", true, true)]
    [InlineData("COPY t FROM STDIN USING DELIMITERS ','", true, false)]
    [InlineData("COPY t FROM STDIN DELIMITERS ',' WITH NULL AS '\\N'", true, false)]
    public void ValidOptionForms_ParseWithBinaryDetection(string sql, bool import, bool expectedBinary)
    {
        var parsed = Parse(sql, import);
        Assert.Equal(import, parsed.From);
        Assert.Equal(expectedBinary, parsed.FormatBinary);
    }

    [Fact]
    public void UnquotedMixedCaseIdentifiers_FoldToLowerCase()
    {
        var parsed = Parse("COPY MySchema.MyTable (MyId, MyLabel) FROM STDIN WITH (FORMAT binary)");
        Assert.Equal(new[] { "myschema", "mytable" }, parsed.QualifiedName);
        Assert.Equal(new[] { "myid", "mylabel" }, parsed.Columns);
        Assert.True(parsed.FormatBinary);
    }

    [Fact]
    public void UnquotedUtf8Identifiers_OnlyFoldAsciiLetters()
    {
        var parsed = Parse("COPY MyÄTable (ÄId) FROM STDIN WITH (FORMAT binary)");
        Assert.Equal(new[] { "myÄtable" }, parsed.QualifiedName);
        Assert.Equal(new[] { "Äid" }, parsed.Columns);
    }

    [Fact]
    public void QuotedIdentifiers_PreservedVerbatim()
    {
        var parsed = Parse("COPY \"MySchema\".\"MyTable\" (\"MyId\", label) FROM STDIN USING DELIMITERS ','");
        Assert.Equal(new[] { "MySchema", "MyTable" }, parsed.QualifiedName);
        Assert.Equal(new[] { "MyId", "label" }, parsed.Columns);
    }

    [Fact]
    public void QuotedIdentifierWithEscapedQuote_PreservedVerbatim()
    {
        var parsed = Parse("COPY \"a\"\"b\" FROM STDIN");
        Assert.Equal(new[] { "a\"b" }, parsed.QualifiedName);
    }

    [Fact]
    public void SubqueryToStdout_WithParens_Accepted()
    {
        var parsed = Parse("COPY (SELECT Id FROM T) TO STDOUT WITH (FORMAT binary)", import: false);
        Assert.True(parsed.Subquery);
        Assert.False(parsed.From);
        Assert.True(parsed.FormatBinary);
        Assert.Null(parsed.Columns);
    }

    [Theory]
    [InlineData("COPY t FROM STDIN (FORMAT binary); SELECT 1")]
    [InlineData("COPY t FROM STDIN (FORMAT binary) SELECT 1")]
    [InlineData("COPY t FROM STDIN WITH BINARY; DELETE FROM t")]
    public void ExtraStatements_RejectedExactlyOne(string sql)
    {
        AssertGuardCode("0A000", () => Parse(sql));
    }

    [Theory]
    [InlineData("DELETE FROM t")]
    [InlineData("COPY t FROM 'file.csv'")]
    [InlineData("COPY t TO STDOUT")]
    [InlineData("COPY (SELECT 1) FROM STDIN")]
    public void WrongShapeOrDirection_RejectedMatching(string sql)
    {
        // "COPY t TO STDOUT" under the FROM API is a direction mismatch.
        AssertGuardCode("0A000", () => Parse(sql));
    }

    [Fact]
    public void WrongDirectionToApi_RejectedMatching()
    {
        AssertGuardCode("0A000", () => Parse("COPY t FROM STDIN WITH (FORMAT binary)", import: false));
    }

    [Fact]
    public void TypedColumns_NoListOrExactCount_Accepted()
    {
        global::PgInline.PgInline.ValidateGatedTypedCopyColumns(null, 2);
        global::PgInline.PgInline.ValidateGatedTypedCopyColumns(new[] { "id", "label" }, 2);
    }

    [Theory]
    [InlineData(new[] { "id", "label" }, 1)]
    [InlineData(new[] { "id" }, 2)]
    [InlineData(new[] { "id", "id" }, 1)]
    [InlineData(new[] { "id", "label", "id" }, 3)]
    public void TypedColumns_CountMismatchOrDuplicate_Rejected42804(string[] columns, int typeCount)
    {
        // Duplicates must not false-count through the IN-based OID
        // lookup (distinct-name count): a duplicated listed column is
        // a typed-binary count mismatch, rejected before any lookup.
        AssertGuardCode("42804", () =>
            global::PgInline.PgInline.ValidateGatedTypedCopyColumns(columns, typeCount));
    }

    [Fact]
    public void TypedColumns_DuplicateAfterFolding_Rejected42804()
    {
        // Unquoted Id/id fold to the same stored name "id".
        var parsed = Parse("COPY t (Id, iD) FROM STDIN WITH (FORMAT binary)");
        AssertGuardCode("42804", () =>
            global::PgInline.PgInline.ValidateGatedTypedCopyColumns(parsed.Columns, 2));
        // Quoted "Id" and unquoted id are distinct stored columns.
        var distinct = Parse("COPY t (\"Id\", id) FROM STDIN WITH (FORMAT binary)");
        global::PgInline.PgInline.ValidateGatedTypedCopyColumns(distinct.Columns, 2);
    }
}
