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
