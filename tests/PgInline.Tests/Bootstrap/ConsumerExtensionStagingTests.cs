using System.Security.Cryptography;
using Xunit;

namespace PgInline.Tests;

/// <summary>Consumer extension set acceptance, integrity, staging, managed config, and legacy
/// surface tests for the r2 increment (C1-C4, C6). Internal staging is exercised without an engine.</summary>
public sealed class ConsumerExtensionStagingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pginline-consumertests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record Layout(string SourceDir, string RuntimeDir, string DataDir);

    private Layout NewLayout(string name)
    {
        string baseDir = Path.Combine(_root, name);
        string sourceDir = Path.Combine(baseDir, "src");
        string runtimeDir = Path.Combine(baseDir, "runtime");
        string dataDir = Path.Combine(baseDir, "data");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(Path.Combine(runtimeDir, "lib", "postgresql"));
        Directory.CreateDirectory(Path.Combine(runtimeDir, "share", "postgresql", "extension"));
        Directory.CreateDirectory(dataDir);
        return new Layout(sourceDir, runtimeDir, dataDir);
    }

    private static string Sha256Hex(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string WriteSource(Layout layout, string fileName, string content)
    {
        string path = Path.Combine(layout.SourceDir, fileName);
        File.WriteAllText(path, content);
        return path;
    }

    private static PgConsumerExtensionFile FileDecl(string source, string fileName, PgConsumerExtensionFileKind kind, string? expected = null) =>
        new(source, fileName, kind, expected ?? Sha256Hex(source));

    private static string LibDest(Layout layout, string fileName) =>
        Path.Combine(layout.RuntimeDir, "lib", "postgresql", fileName);

    private static string ExtDest(Layout layout, string fileName) =>
        Path.Combine(layout.RuntimeDir, "share", "postgresql", "extension", fileName);

    private PgConsumerExtensionSet ValidSet(Layout layout)
    {
        string lib = WriteSource(layout, "libsrc.so", "fake-library-bytes");
        string control = WriteSource(layout, "myext.control", "comment = 'test'\ndefault_version = '1.0'\nmodule_pathname = '$libdir/libsrc'\n");
        string sql = WriteSource(layout, "myext--1.0.sql", "create table myext_t (id int);\n");
        return new PgConsumerExtensionSet([
            FileDecl(lib, "libsrc.so", PgConsumerExtensionFileKind.Library),
            FileDecl(control, "myext.control", PgConsumerExtensionFileKind.Control),
            FileDecl(sql, "myext--1.0.sql", PgConsumerExtensionFileKind.Sql),
        ]);
    }

    [Fact]
    public void C1_ValidSet_AcceptedByInternalStaging()
    {
        var layout = NewLayout("valid");
        var set = ValidSet(layout);

        ConsumerExtensionStaging.Stage(set, layout.RuntimeDir, layout.DataDir);

        Assert.Equal("fake-library-bytes", File.ReadAllText(LibDest(layout, "libsrc.so")));
        Assert.True(File.Exists(ExtDest(layout, "myext.control")));
        Assert.True(File.Exists(ExtDest(layout, "myext--1.0.sql")));
        Assert.True(File.Exists(Path.Combine(layout.DataDir, ConsumerExtensionStaging.TrackingFileName)));
    }

    [Fact]
    public void C1_MissingSource_RejectedBeforePlacement()
    {
        var layout = NewLayout("missing-source");
        var set = new PgConsumerExtensionSet([
            FileDecl(Path.Combine(layout.SourceDir, "absent.so"), "absent.so", PgConsumerExtensionFileKind.Library, new string('0', 64)),
        ]);

        Assert.Throws<FileNotFoundException>(() => ConsumerExtensionStaging.Stage(set, layout.RuntimeDir, layout.DataDir));
        Assert.False(File.Exists(LibDest(layout, "absent.so")));
        Assert.False(File.Exists(Path.Combine(layout.DataDir, ConsumerExtensionStaging.TrackingFileName)));
    }

    [Fact]
    public void C1_UnknownKind_Rejected()
    {
        var layout = NewLayout("unknown-kind");
        string source = WriteSource(layout, "x.so", "bytes");

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PgConsumerExtensionFile(source, "x.so", (PgConsumerExtensionFileKind)99, Sha256Hex(source)));
    }

    [Fact]
    public void C1_FileNameSuffixMismatch_Rejected()
    {
        var layout = NewLayout("suffix-mismatch");
        string source = WriteSource(layout, "x.control", "bytes");

        Assert.Throws<ArgumentException>(() =>
            new PgConsumerExtensionFile(source, "x.control", PgConsumerExtensionFileKind.Library, Sha256Hex(source)));
        Assert.Throws<ArgumentException>(() =>
            new PgConsumerExtensionFile(source, "x.so", PgConsumerExtensionFileKind.Sql, Sha256Hex(source)));
    }

    [Fact]
    public void C1_DuplicateDestination_Rejected()
    {
        var layout = NewLayout("duplicate-dest");
        string first = WriteSource(layout, "one.so", "one");
        string second = WriteSource(layout, "two.so", "two");

        Assert.Throws<ArgumentException>(() => new PgConsumerExtensionSet([
            FileDecl(first, "dup.so", PgConsumerExtensionFileKind.Library),
            FileDecl(second, "dup.so", PgConsumerExtensionFileKind.Library),
        ]));
    }

    [Fact]
    public void C2_HashMismatch_RejectedAndPreviousSetUntouched()
    {
        var layout = NewLayout("hash-mismatch");
        string v1 = WriteSource(layout, "v1.so", "version-one");
        ConsumerExtensionStaging.Stage(
            new PgConsumerExtensionSet([FileDecl(v1, "libsrc.so", PgConsumerExtensionFileKind.Library)]),
            layout.RuntimeDir, layout.DataDir);

        string v2 = WriteSource(layout, "v2.so", "version-two-different");
        string control = WriteSource(layout, "new.control", "default_version = '2.0'\n");
        var badSet = new PgConsumerExtensionSet([
            // Expected hash intentionally belongs to v1 bytes, not to the v2 source.
            FileDecl(v2, "libsrc.so", PgConsumerExtensionFileKind.Library, Sha256Hex(v1)),
            FileDecl(control, "new.control", PgConsumerExtensionFileKind.Control),
        ]);

        Assert.Throws<InvalidDataException>(() => ConsumerExtensionStaging.Stage(badSet, layout.RuntimeDir, layout.DataDir));
        Assert.Equal("version-one", File.ReadAllText(LibDest(layout, "libsrc.so")));
        Assert.False(File.Exists(ExtDest(layout, "new.control")));
    }

    [Theory]
    [InlineData("../evil.so")]
    [InlineData("sub/evil.so")]
    [InlineData("..\\evil.so")]
    public void C2_TraversalDestination_Rejected(string badName)
    {
        var layout = NewLayout("traversal");
        string source = WriteSource(layout, "evil.so", "bytes");

        Assert.Throws<ArgumentException>(() =>
            new PgConsumerExtensionFile(source, badName, PgConsumerExtensionFileKind.Library, Sha256Hex(source)));
        Assert.False(File.Exists(Path.Combine(layout.RuntimeDir, "evil.so")));
    }

    [Fact]
    public void C2_HashAfterPlacement_MatchesExpectedForEveryKind()
    {
        var layout = NewLayout("hash-after");
        var set = ValidSet(layout);

        ConsumerExtensionStaging.Stage(set, layout.RuntimeDir, layout.DataDir);

        Assert.Equal(set.Files[0].ExpectedSha256, Sha256Hex(LibDest(layout, "libsrc.so")));
        Assert.Equal(set.Files[1].ExpectedSha256, Sha256Hex(ExtDest(layout, "myext.control")));
        Assert.Equal(set.Files[2].ExpectedSha256, Sha256Hex(ExtDest(layout, "myext--1.0.sql")));
        // Hash normalization: uppercase/whitespace-padded expectations are equivalent at the source gate.
        string lib = WriteSource(layout, "upper.so", "upper-bytes");
        var upper = new PgConsumerExtensionFile(lib, "upper.so", PgConsumerExtensionFileKind.Library,
            "  " + Sha256Hex(lib).ToUpperInvariant() + "  ");
        Assert.Equal(Sha256Hex(lib), upper.ExpectedSha256);
    }

    [Fact]
    public void C3_RepeatStageSameSet_IsIdempotent()
    {
        var layout = NewLayout("idempotent");
        var set = ValidSet(layout);

        ConsumerExtensionStaging.Stage(set, layout.RuntimeDir, layout.DataDir);
        string trackingFirst = File.ReadAllText(Path.Combine(layout.DataDir, ConsumerExtensionStaging.TrackingFileName));
        string libFirst = File.ReadAllText(LibDest(layout, "libsrc.so"));

        ConsumerExtensionStaging.Stage(set, layout.RuntimeDir, layout.DataDir);

        Assert.Equal(libFirst, File.ReadAllText(LibDest(layout, "libsrc.so")));
        Assert.Equal(Sha256Hex(LibDest(layout, "libsrc.so")), set.Files[0].ExpectedSha256);
        Assert.Equal(trackingFirst, File.ReadAllText(Path.Combine(layout.DataDir, ConsumerExtensionStaging.TrackingFileName)));
        Assert.Empty(Directory.GetFiles(Path.Combine(layout.RuntimeDir, "lib", "postgresql"), "*.tmp"));
        Assert.Empty(Directory.GetFiles(Path.Combine(layout.RuntimeDir, "share", "postgresql", "extension"), "*.tmp"));
    }

    [Fact]
    public void C3_SetChange_RemovesStaleStagedButPreservesForeignFile()
    {
        var layout = NewLayout("set-change");
        string libA = WriteSource(layout, "a.so", "a-bytes");
        string controlA = WriteSource(layout, "a_ext.control", "default_version = '1.0'\n");
        ConsumerExtensionStaging.Stage(new PgConsumerExtensionSet([
            FileDecl(libA, "a_ext.so", PgConsumerExtensionFileKind.Library),
            FileDecl(controlA, "a_ext.control", PgConsumerExtensionFileKind.Control),
        ]), layout.RuntimeDir, layout.DataDir);

        File.WriteAllText(ExtDest(layout, "foreign.control"), "foreign");
        File.WriteAllText(LibDest(layout, "foreign.so"), "foreign-lib");

        string libB = WriteSource(layout, "b.so", "b-bytes");
        ConsumerExtensionStaging.Stage(new PgConsumerExtensionSet([
            FileDecl(libB, "b_ext.so", PgConsumerExtensionFileKind.Library),
            FileDecl(controlA, "a_ext.control", PgConsumerExtensionFileKind.Control),
        ]), layout.RuntimeDir, layout.DataDir);

        Assert.False(File.Exists(LibDest(layout, "a_ext.so")));
        Assert.Equal("b-bytes", File.ReadAllText(LibDest(layout, "b_ext.so")));
        Assert.True(File.Exists(ExtDest(layout, "a_ext.control")));
        Assert.Equal("foreign", File.ReadAllText(ExtDest(layout, "foreign.control")));
        Assert.Equal("foreign-lib", File.ReadAllText(LibDest(layout, "foreign.so")));
    }

    [Fact]
    public void C3_BundledNamedDestination_Rejected()
    {
        var layout = NewLayout("bundled-name");
        string source = WriteSource(layout, "src.so", "bytes");

        Assert.Throws<ArgumentException>(() =>
            new PgConsumerExtensionFile(source, "vector.so", PgConsumerExtensionFileKind.Library, Sha256Hex(source)));
        Assert.Throws<ArgumentException>(() =>
            new PgConsumerExtensionFile(source, "plpgsql.control", PgConsumerExtensionFileKind.Control, Sha256Hex(source)));
        Assert.Throws<ArgumentException>(() =>
            new PgConsumerExtensionFile(source, "vector--0.8.2.sql", PgConsumerExtensionFileKind.Sql, Sha256Hex(source)));
    }

    [Fact]
    public void C3_UnwritableTarget_FailsClosed()
    {
        var layout = NewLayout("unwritable");
        // lib/postgresql as a regular file makes the library target unwritable as a directory on any user.
        string libDir = Path.Combine(layout.RuntimeDir, "lib", "postgresql");
        Directory.Delete(libDir);
        File.WriteAllText(libDir, "not a directory");
        string source = WriteSource(layout, "target.so", "bytes");
        var set = new PgConsumerExtensionSet([FileDecl(source, "target.so", PgConsumerExtensionFileKind.Library)]);

        Assert.ThrowsAny<IOException>(() => ConsumerExtensionStaging.Stage(set, layout.RuntimeDir, layout.DataDir));
        Assert.False(File.Exists(Path.Combine(layout.DataDir, ConsumerExtensionStaging.TrackingFileName)));
    }

    [Fact]
    public void C3_MalformedTracking_FailsClosedAndDeletesNothing()
    {
        foreach (string scenario in new[] { "garbage", "traversal" })
        {
            var layout = NewLayout("malformed-" + scenario);
            string evilPath = Path.Combine(layout.RuntimeDir, "..", "evil.so");
            string evilFull = Path.GetFullPath(evilPath);
            File.WriteAllText(evilFull, "sentinel");
            string tracking = scenario == "garbage"
                ? "{not json"
                : "{\"schema\":1,\"files\":[{\"path\":\"../evil.so\",\"sha256\":\"" + new string('0', 64) + "\"}]}";
            File.WriteAllText(Path.Combine(layout.DataDir, ConsumerExtensionStaging.TrackingFileName), tracking);
            string source = WriteSource(layout, "ok.so", "ok-bytes");
            var set = new PgConsumerExtensionSet([FileDecl(source, "ok.so", PgConsumerExtensionFileKind.Library)]);

            Assert.Throws<InvalidDataException>(() => ConsumerExtensionStaging.Stage(set, layout.RuntimeDir, layout.DataDir));
            Assert.Equal("sentinel", File.ReadAllText(evilFull));
            Assert.False(File.Exists(LibDest(layout, "ok.so")));
        }
    }

    [Fact]
    public void C3_EmptySet_RemovesStagedFilesAndManagedDirective()
    {
        var layout = NewLayout("empty-cleanup");
        ConsumerExtensionStaging.Stage(ValidSet(layout), layout.RuntimeDir, layout.DataDir);
        File.WriteAllText(ExtDest(layout, "foreign.keep"), "keep");

        ConsumerExtensionStaging.Stage(PgConsumerExtensionSet.Empty, layout.RuntimeDir, layout.DataDir);

        Assert.False(File.Exists(LibDest(layout, "libsrc.so")));
        Assert.False(File.Exists(ExtDest(layout, "myext.control")));
        Assert.False(File.Exists(Path.Combine(layout.DataDir, ConsumerExtensionStaging.TrackingFileName)));
        Assert.Equal("keep", File.ReadAllText(ExtDest(layout, "foreign.keep")));
        string conf = File.ReadAllText(Path.Combine(layout.DataDir, "postgresql.conf"));
        Assert.DoesNotContain("dynamic_library_path", conf, StringComparison.Ordinal);
    }

    private static string[] DirectiveLines(string confText) =>
        confText.Split('\n')
            .Where(line => line.TrimStart().StartsWith("dynamic_library_path", StringComparison.Ordinal))
            .ToArray();

    [Fact]
    public void C4_ManagedConfig_DeterministicAndPreservesOtherSettings()
    {
        var layout = NewLayout("config");
        string confPath = Path.Combine(layout.DataDir, "postgresql.conf");
        string pkglib = Path.GetFullPath(Path.Combine(layout.RuntimeDir, "lib", "postgresql"));
        string separator = OperatingSystem.IsWindows() ? ";" : ":";
        File.WriteAllText(confPath, string.Join("\n", [
            "# test cluster",
            "shared_buffers = 128MB",
            "#dynamic_library_path = ''",
            "max_connections = 10",
            "dynamic_library_path = '/usr/lib/postgresql/17/lib'",
            "port = 5433",
            "",
        ]));

        ConsumerExtensionStaging.ApplyManagedConfig(layout.DataDir, layout.RuntimeDir);

        string text = File.ReadAllText(confPath);
        string[] directives = DirectiveLines(text);
        Assert.Single(directives);
        string expectedValue = string.Join(separator, "$libdir", pkglib, "/usr/lib/postgresql/17/lib");
        Assert.Equal($"dynamic_library_path = '{expectedValue}' # pginline-managed-consumer-extensions", directives[0].TrimEnd('\r'));
        Assert.Equal(1, directives[0].Split(pkglib).Length - 1);
        Assert.Contains("shared_buffers = 128MB", text, StringComparison.Ordinal);
        Assert.Contains("#dynamic_library_path = ''", text, StringComparison.Ordinal);
        Assert.Contains("max_connections = 10", text, StringComparison.Ordinal);
        Assert.Contains("port = 5433", text, StringComparison.Ordinal);
    }

    [Fact]
    public void C4_RepeatApply_NoDuplicatesAndStableLine()
    {
        var layout = NewLayout("config-repeat");
        string confPath = Path.Combine(layout.DataDir, "postgresql.conf");
        File.WriteAllText(confPath, "shared_buffers = 128MB\n");

        ConsumerExtensionStaging.ApplyManagedConfig(layout.DataDir, layout.RuntimeDir);
        string first = File.ReadAllText(confPath);
        ConsumerExtensionStaging.ApplyManagedConfig(layout.DataDir, layout.RuntimeDir);
        string second = File.ReadAllText(confPath);

        Assert.Equal(first, second);
        Assert.Single(DirectiveLines(second));
        Assert.Contains("shared_buffers = 128MB", second, StringComparison.Ordinal);
    }

    [Fact]
    public void C6_LegacyOpenSignaturesPreserved_AndEmptySetIsDefault()
    {
        var legacy = typeof(PgInline).GetMethod("Open", [typeof(string), typeof(string)]);
        Assert.NotNull(legacy);
        var legacyParams = legacy.GetParameters();
        Assert.Equal(2, legacyParams.Length);
        Assert.True(legacyParams[1].IsOptional);
        Assert.Null(legacyParams[1].DefaultValue);
        Assert.False(legacyParams[1].ParameterType.IsByRef);

        var consumer = typeof(PgInline).GetMethod("Open", [typeof(string), typeof(string), typeof(PgConsumerExtensionSet)]);
        Assert.NotNull(consumer);
        var consumerParams = consumer.GetParameters();
        Assert.Equal(3, consumerParams.Length);
        Assert.False(consumerParams[2].IsOptional);

        Assert.Empty(PgConsumerExtensionSet.Empty.Files);
        Assert.Empty(new PgConsumerExtensionSet([]).Files);
    }
}
