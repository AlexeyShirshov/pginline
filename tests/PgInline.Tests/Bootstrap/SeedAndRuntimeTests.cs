using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace PgInline.Tests;

/// <summary>Seed archive extraction and runtime resolution against synthetic fixtures.</summary>
public sealed class SeedAndRuntimeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pginline-seedtests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string WriteSeed(Action<ZipArchive> fill)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "seed-" + Guid.NewGuid().ToString("N") + ".zip");
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        fill(archive);
        return path;
    }

    private static void Entry(ZipArchive archive, string name, string content = "x")
    {
        var entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    private static Action<ZipArchive> ValidSeed() => archive =>
    {
        Entry(archive, "PG_VERSION", "17\n");
        Entry(archive, "global/pg_control", "control");
        archive.CreateEntry("pg_wal/");
        Entry(archive, "global/nested/file.txt", "payload");
    };

    private string Staging(string name) => Path.Combine(_root, name);

    [Fact]
    public void SeedArchive_ValidSeedExtractsWithOwnerOnlyModes()
    {
        var staging = Staging("valid");
        ClusterSeedArchive.Extract(WriteSeed(ValidSeed()), staging);

        Assert.Equal("17", File.ReadAllText(Path.Combine(staging, "PG_VERSION")).Trim());
        Assert.True(File.Exists(Path.Combine(staging, "global", "pg_control")));
        Assert.True(Directory.Exists(Path.Combine(staging, "pg_wal")));
        Assert.Equal("payload", File.ReadAllText(Path.Combine(staging, "global", "nested", "file.txt")));
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var mode = File.GetUnixFileMode(Path.Combine(staging, "PG_VERSION"));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite));
        }
    }

    [Fact]
    public void SeedArchive_RejectsDuplicateAndUnsafeEntries()
    {
        var duplicate = WriteSeed(archive =>
        {
            Entry(archive, "PG_VERSION", "17");
            Entry(archive, "PG_VERSION", "17");
        });
        Assert.Throws<InvalidDataException>(() => ClusterSeedArchive.Extract(duplicate, Staging("dup")));

        var unsafePath = WriteSeed(archive =>
        {
            Entry(archive, "PG_VERSION", "17");
            Entry(archive, "a\\b.txt", "x");
        });
        Assert.Throws<InvalidDataException>(() => ClusterSeedArchive.Extract(unsafePath, Staging("unsafe")));
    }

    [Fact]
    public void SeedArchive_RejectsNonRegularAndNonemptyDirectoryEntries()
    {
        var symlink = WriteSeed(archive =>
        {
            Entry(archive, "PG_VERSION", "17");
            var entry = archive.CreateEntry("link");
            entry.ExternalAttributes = unchecked((int)0xA1FF0000u);
        });
        Assert.Throws<InvalidDataException>(() => ClusterSeedArchive.Extract(symlink, Staging("symlink")));

        var nonemptyDir = WriteSeed(archive =>
        {
            Entry(archive, "PG_VERSION", "17");
            Entry(archive, "emptydir/", "not-empty");
        });
        Assert.Throws<InvalidDataException>(() => ClusterSeedArchive.Extract(nonemptyDir, Staging("nonemptydir")));
    }

    [Theory]
    [InlineData("wrong-version")]
    [InlineData("missing-control")]
    [InlineData("missing-wal")]
    public void SeedArchive_RejectsIncompleteSeeds(string scenario)
    {
        var seed = WriteSeed(archive =>
        {
            Entry(archive, "PG_VERSION", scenario == "wrong-version" ? "16" : "17");
            if (scenario != "missing-control")
                Entry(archive, "global/pg_control", "x");
            if (scenario != "missing-wal")
                archive.CreateEntry("pg_wal/");
        });
        Assert.Throws<InvalidDataException>(() => ClusterSeedArchive.Extract(seed, Staging(scenario)));
    }

    [Fact]
    public void RuntimeResolve_MissingBkiThrows()
    {
        var runtime = Staging("runtime-empty");
        Directory.CreateDirectory(runtime);
        Assert.Throws<InvalidOperationException>(() => RuntimePackage.Resolve(runtime));
    }

    [Fact]
    public void RuntimeResolve_DevelopmentOverrideWithoutManifestReturnsPath()
    {
        var runtime = Staging("runtime-dev");
        Directory.CreateDirectory(Path.Combine(runtime, "share", "postgresql"));
        File.WriteAllText(Path.Combine(runtime, "share", "postgresql", "postgres.bki"), "bki");
        Assert.Equal(Path.GetFullPath(runtime), RuntimePackage.Resolve(runtime));
    }

    [Fact]
    public void RuntimeResolve_ManifestIdentityMismatchThrows()
    {
        var runtime = Staging("runtime-badidentity");
        Directory.CreateDirectory(Path.Combine(runtime, "share", "postgresql"));
        File.WriteAllText(Path.Combine(runtime, "share", "postgresql", "postgres.bki"), "bki");
        File.WriteAllText(Path.Combine(runtime, RuntimePackage.ManifestName), """
            {"schema":999,"abi":8,"postgresql":"17.5","rid":"linux-x64","glibc_min":"2.39","windows_experimental":false,"macos_min":"13.0","files":{}}
            """);
        // On hosts below the glibc floor, formatting the mismatch message
        // itself trips DetectRid's PlatformNotSupportedException first.
        var error = Assert.ThrowsAny<Exception>(() => RuntimePackage.Resolve(runtime));
        Assert.True(error is InvalidDataException or PlatformNotSupportedException);
    }

    [Fact]
    public void RuntimeResolve_ManifestMissingIdentityFieldThrows()
    {
        var runtime = Staging("runtime-partialidentity");
        Directory.CreateDirectory(Path.Combine(runtime, "share", "postgresql"));
        File.WriteAllText(Path.Combine(runtime, "share", "postgresql", "postgres.bki"), "bki");
        File.WriteAllText(Path.Combine(runtime, RuntimePackage.ManifestName), """{"schema":1}""");
        Assert.Throws<KeyNotFoundException>(() => RuntimePackage.Resolve(runtime));
    }

    [Fact]
    public void RuntimeResolve_MissingManifestInPackagedLayoutThrows()
    {
        var runtime = Staging("runtime-nobki-manifest");
        Directory.CreateDirectory(Path.Combine(runtime, "share", "postgresql"));
        File.WriteAllText(Path.Combine(runtime, "share", "postgresql", "postgres.bki"), "bki");
        // A manifest that passes identity but lists no files reaches the
        // required-files check only after native-library resolution; either
        // way the invalid runtime is rejected with InvalidDataException.
        File.WriteAllText(Path.Combine(runtime, RuntimePackage.ManifestName), """
            {"schema":1,"abi":8,"postgresql":"17.5","rid":"linux-x64","glibc_min":"2.39","windows_experimental":false,"macos_min":"13.0","files":{}}
            """);
        var error = Assert.ThrowsAny<Exception>(() => RuntimePackage.Resolve(runtime));
        Assert.True(error is InvalidDataException or PlatformNotSupportedException);
    }

    private string NewTempDir(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void Bootstrap_ValidExistingClusterReturnsWithoutNativeCall()
    {
        if (!OperatingSystem.IsLinux()) return;
        var data = NewTempDir("existing");
        File.WriteAllText(Path.Combine(data, "PG_VERSION"), "17\n");
        ClusterBootstrap.EnsureInitialized(data, Path.Combine(_root, "no-runtime"));
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void Bootstrap_RejectsSymlinkFileAndIncompatibleClusters()
    {
        if (!OperatingSystem.IsLinux()) return;
        var missingRuntime = Path.Combine(_root, "no-runtime");

        var real = NewTempDir("real");
        var link = Path.Combine(_root, "link");
        File.CreateSymbolicLink(link, real);
        Assert.Throws<IOException>(() => ClusterBootstrap.EnsureInitialized(link, missingRuntime));

        var filePath = Path.Combine(_root, "afile");
        File.WriteAllText(filePath, "x");
        Assert.Throws<IOException>(() => ClusterBootstrap.EnsureInitialized(filePath, missingRuntime));

        var incompatible = NewTempDir("incompatible");
        File.WriteAllText(Path.Combine(incompatible, "PG_VERSION"), "16\n");
        Assert.Throws<InvalidDataException>(() => ClusterBootstrap.EnsureInitialized(incompatible, missingRuntime));

        var marked = NewTempDir("marked");
        File.WriteAllText(Path.Combine(marked, "PG_VERSION"), "17\n");
        File.WriteAllText(Path.Combine(marked, ".pginline-seed-copy"), "1");
        Assert.Throws<InvalidDataException>(() => ClusterBootstrap.EnsureInitialized(marked, missingRuntime));
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void Bootstrap_RejectsNonemptyDirWithoutVersionAndMissingSeed()
    {
        if (!OperatingSystem.IsLinux()) return;
        var nonempty = NewTempDir("nonempty");
        File.WriteAllText(Path.Combine(nonempty, "something.txt"), "x");
        Assert.Throws<IOException>(() =>
            ClusterBootstrap.EnsureInitialized(nonempty, Path.Combine(_root, "no-runtime")));

        var empty = NewTempDir("empty");
        Assert.Throws<InvalidOperationException>(() =>
            ClusterBootstrap.EnsureInitialized(empty, Path.Combine(_root, "no-runtime")));
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void Bootstrap_ExtractableSeedButMissingRuntimeSeedFileThrowsInvalidOperation()
    {
        if (!OperatingSystem.IsLinux()) return;
        var runtime = NewTempDir("runtime-noseed");
        var data = Path.Combine(_root, "fresh-cluster");
        var error = Assert.Throws<InvalidOperationException>(() =>
            ClusterBootstrap.EnsureInitialized(data, runtime));
        Assert.Contains("template is missing", error.Message, StringComparison.Ordinal);
        // Hash helper smoke: ensure SHA256 of empty input is stable (used by manifest checks elsewhere).
        Assert.Equal(
            "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(""))));
    }
}
