using System.Security.Cryptography;
using Xunit;
using Engine = PgInline.PgInline;

namespace PgInline.IntegrationTests;

// Issue #91 step A (Linux native acceptance) + step B (macOS staged
// acceptance) + step C (Windows staged acceptance): authored live
// coverage for a hand-written consumer extension fixture
// (tests/native/consumer_fixture/) staged through the managed
// PgConsumerExtensionSet API. These tests deliberately do NOT use
// EngineFixture (it holds one engine opened without a consumer set for
// the whole testhost): they run in their own serialized collection
// (pattern of the issue-#87 reopen tests), opening their own engine on
// their own temporary data directory. The fixture artifact is built by
// the CI native/test build and located via PGINLINE_CONSUMER_FIXTURE_DIR;
// steps A/B/C author and compile these tests only — live execution is the
// CI remainder, not a local proof. Linux keeps the step-A fail-closed
// behavior when the fixture directory is unset; on macOS and Windows the
// tests skip with an explicit reason while CI live activation is pending
// (step D authored the bounded provider export gate at ABI 9; live
// activation in the macOS/Windows integration steps is the CI restaging
// remainder), so the existing macOS/Windows integration gates stay
// honest instead of going red for an unrun live leg.
[CollectionDefinition("ConsumerExtensionLive", DisableParallelization = true)]
public sealed class ConsumerExtensionLiveCollection;

[Collection("ConsumerExtensionLive")]
public sealed class ConsumerExtensionLiveTests
{
    private const string FixtureDirVariable = "PGINLINE_CONSUMER_FIXTURE_DIR";
    private const string FixtureValue = "pginline-consumer-fixture";

    [Fact]
    public void StagedFixture_CreateExtensionAndFunction_Works()
    {
        string dataDirectory = NewDataDirectory();
        try
        {
            using var engine = OpenStaged(dataDirectory, FixtureSet(FixtureDir()));
            engine.Execute("CREATE EXTENSION consumer_fixture");
            Assert.Equal(FixtureValue, engine.Scalar<string>("SELECT consumer_fixture_value()"));
            // The reviewed bundled path is unchanged in the same lifetime.
            engine.Execute("CREATE EXTENSION IF NOT EXISTS vector");
        }
        finally { DeleteTree(dataDirectory); CleanupRuntimeFixtureFiles(LibraryFileName); }
    }

    [Fact]
    public void StagedFixture_DisposeReopen_PreservesExtensionAndState()
    {
        string dataDirectory = NewDataDirectory();
        try
        {
            var set = FixtureSet(FixtureDir());
            using (var engine = OpenStaged(dataDirectory, set))
            {
                engine.Execute("CREATE EXTENSION consumer_fixture");
                engine.Execute("CREATE TABLE fixture_marker (id int PRIMARY KEY, note text)");
                Assert.Equal(1, engine.ExecuteNonQuery(
                    "INSERT INTO fixture_marker VALUES ($1, $2)",
                    PgParameter.Int32(91), PgParameter.Text("committed-before-dispose")));
            }

            using (var reopened = OpenStaged(dataDirectory, set))
            {
                reopened.Execute("CREATE EXTENSION IF NOT EXISTS consumer_fixture");
                Assert.Equal(FixtureValue, reopened.Scalar<string>("SELECT consumer_fixture_value()"));
                Assert.Equal("committed-before-dispose",
                    reopened.Scalar<string>("SELECT note FROM fixture_marker WHERE id = 91"));
            }
        }
        finally { DeleteTree(dataDirectory); CleanupRuntimeFixtureFiles(LibraryFileName); }
    }

    [Fact]
    public void UnstagedLoads_RejectedBeforeLoading()
    {
        string dataDirectory = NewDataDirectory();
        string fixtureDir = FixtureDir();
        try
        {
            // A manually placed pkglib file (bytes present in the runtime
            // library directory but never staged for this data directory)
            // must be rejected by staged identity, not loaded. When the
            // runtime path is known from the environment, place the file
            // first; without it the $libdir load below still proves the
            // unstaged form fails (absent file or identity rejection).
            //
            // The placed copy uses a distinct module name that no earlier
            // test in this testhost has loaded: PostgreSQL's dfmgr keeps a
            // process-wide list of already-loaded libraries and returns the
            // existing handle WITHOUT calling dlopen (hence without reaching
            // the staged-identity wrap), and sequential engine lifetimes in
            // one process share that list. Live CI evidence (run
            // 51129683375, linux-x64/arm64): LOAD of the previously staged
            // 'consumer_fixture' name succeeded in this unstaged lifetime
            // with no exception, while the identity rule itself is enforced
            // at first load by __wrap_dlopen (Linux) / the platform loaders.
            // A never-loaded name exercises exactly that first-load rule.
            string unstagedLibraryName = LibraryFileName.Replace(
                "consumer_fixture", "consumer_fixture_unstaged", StringComparison.Ordinal);
            string? runtimeDir = Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH");
            if (!string.IsNullOrWhiteSpace(runtimeDir))
            {
                string pkglib = Path.Combine(runtimeDir, "lib", "postgresql");
                Directory.CreateDirectory(pkglib);
                File.Copy(
                    Path.Combine(fixtureDir, LibraryFileName),
                    Path.Combine(pkglib, unstagedLibraryName),
                    overwrite: true);
            }

            string outsideExtension = OperatingSystem.IsMacOS() ? ".dylib"
                : OperatingSystem.IsWindows() ? ".dll" : ".so";
            string outsidePath = Path.Combine(
                Path.GetTempPath(), "pginline-consumer-fixture-outside-" + Guid.NewGuid().ToString("N") + outsideExtension);
            File.Copy(
                Path.Combine(fixtureDir, LibraryFileName),
                outsidePath);

            try
            {
                using var engine = Engine.Open(dataDirectory, runtimeDir);
                Assert.Throws<PgSqlException>(() => engine.Execute("LOAD '$libdir/consumer_fixture_unstaged'"));
                string escaped = outsidePath.Replace("'", "''");
                Assert.Throws<PgSqlException>(() => engine.Execute($"LOAD '{escaped}'"));
                Assert.Equal(42, engine.Scalar<int>("SELECT 42"));
            }
            finally { File.Delete(outsidePath); CleanupRuntimeFixtureFiles(unstagedLibraryName); }
        }
        finally { DeleteTree(dataDirectory); }
    }

    [Fact]
    public void MacOSStagedIncompatibleLibrary_FailsClosedAndSessionRecovers()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Skip("macOS staged-incompatible coverage (issue #91 step B) is macOS-gated.");
        string dataDirectory = NewDataDirectory();
        string fixtureDir = FixtureDir();
        string bogusSource = Path.Combine(
            Path.GetTempPath(), "pginline-consumer-fixture-bogus-" + Guid.NewGuid().ToString("N") + ".dylib");
        try
        {
            // Staged identity passes (hash-pinned bytes in tracking) but the
            // bytes are not a Mach-O library: the real dlopen must fail
            // closed as a load error, never load, and the session must
            // recover with the bundled path intact.
            File.WriteAllText(bogusSource, "not a Mach-O dylib\n");
            var set = new PgConsumerExtensionSet([
                Decl(bogusSource, "consumer_fixture.dylib", PgConsumerExtensionFileKind.Library),
                Decl(Path.Combine(fixtureDir, "consumer_fixture.control"), "consumer_fixture.control", PgConsumerExtensionFileKind.Control),
                Decl(Path.Combine(fixtureDir, "consumer_fixture--1.0.sql"), "consumer_fixture--1.0.sql", PgConsumerExtensionFileKind.Sql),
            ]);
            using var engine = OpenStaged(dataDirectory, set);
            Assert.Throws<PgSqlException>(() => engine.Execute("CREATE EXTENSION consumer_fixture"));
            Assert.Equal(42, engine.Scalar<int>("SELECT 42"));
            engine.Execute("CREATE EXTENSION IF NOT EXISTS vector");
        }
        finally
        {
            File.Delete(bogusSource);
            DeleteTree(dataDirectory);
            CleanupRuntimeFixtureFiles(LibraryFileName);
        }
    }

    [Fact]
    public void WindowsStagedIncompatibleLibrary_FailsClosedAndSessionRecovers()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Windows staged-incompatible coverage (issue #91 step C) is Windows-gated.");
        string dataDirectory = NewDataDirectory();
        string fixtureDir = FixtureDir();
        string bogusSource = Path.Combine(
            Path.GetTempPath(), "pginline-consumer-fixture-bogus-" + Guid.NewGuid().ToString("N") + ".dll");
        try
        {
            // Staged identity passes (hash-pinned bytes in tracking) but the
            // bytes are not a PE library: the real LoadLibraryW must fail
            // closed as a load error, never load, and the session must
            // recover with the bundled path intact.
            File.WriteAllText(bogusSource, "not a PE dll\n");
            var set = new PgConsumerExtensionSet([
                Decl(bogusSource, "consumer_fixture.dll", PgConsumerExtensionFileKind.Library),
                Decl(Path.Combine(fixtureDir, "consumer_fixture.control"), "consumer_fixture.control", PgConsumerExtensionFileKind.Control),
                Decl(Path.Combine(fixtureDir, "consumer_fixture--1.0.sql"), "consumer_fixture--1.0.sql", PgConsumerExtensionFileKind.Sql),
            ]);
            using var engine = OpenStaged(dataDirectory, set);
            Assert.Throws<PgSqlException>(() => engine.Execute("CREATE EXTENSION consumer_fixture"));
            Assert.Equal(42, engine.Scalar<int>("SELECT 42"));
            engine.Execute("CREATE EXTENSION IF NOT EXISTS vector");
        }
        finally
        {
            File.Delete(bogusSource);
            DeleteTree(dataDirectory);
            CleanupRuntimeFixtureFiles(LibraryFileName);
        }
    }

    // Staging copies fixture files INTO the shared runtime directory (the
    // same tree the candidate job later tars as the stage payload and
    // packs). Delete them again so the staged payload stays byte-identical
    // to its pre-test manifest inventory; leftovers fail the package
    // manifest/file inventory verification (live CI evidence: run
    // 51143742719 package job, linux-x64 inventory mismatch from
    // consumer_fixture* files the tests had copied into pkglib).
    private static void CleanupRuntimeFixtureFiles(string libraryName)
    {
        string? runtimeDir = Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH");
        if (string.IsNullOrWhiteSpace(runtimeDir)) return;
        string[] paths =
        [
            Path.Combine(runtimeDir, "lib", "postgresql", libraryName),
            Path.Combine(runtimeDir, "share", "postgresql", "extension", "consumer_fixture.control"),
            Path.Combine(runtimeDir, "share", "postgresql", "extension", "consumer_fixture--1.0.sql"),
        ];
        foreach (string path in paths)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static Engine OpenStaged(string dataDirectory, PgConsumerExtensionSet set)
    {
        string? runtimeDir = Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH");
        return Engine.Open(dataDirectory, string.IsNullOrWhiteSpace(runtimeDir) ? null : runtimeDir, set);
    }

    private static string LibraryFileName =>
        OperatingSystem.IsMacOS() ? "consumer_fixture.dylib"
        : OperatingSystem.IsWindows() ? "consumer_fixture.dll" : "consumer_fixture.so";

    private static string FixtureDir()
    {
        bool macos = OperatingSystem.IsMacOS();
        bool windows = OperatingSystem.IsWindows();
        if (!OperatingSystem.IsLinux() && !macos && !windows)
            Assert.Skip("Consumer extension live fixture is Linux/macOS/Windows-only (issue #91 steps A/B/C).");
        string? dir = Environment.GetEnvironmentVariable(FixtureDirVariable);
        if (string.IsNullOrWhiteSpace(dir))
        {
            if (macos)
                Assert.Skip("macOS consumer fixture directory is not wired for live runs yet (issue #91 steps B/D): CI builds the test-only .dylib linked against the provider bounded PG export set (ABI 9), but live activation is the CI restaging remainder.");
            if (windows)
                Assert.Skip("Windows consumer fixture directory is not wired for live runs yet (issue #91 steps C/D): CI builds the test-only .dll linked against the provider import library (ABI 9), but live activation is the CI restaging remainder.");
            throw new InvalidOperationException(
                $"Consumer fixture directory is not set: assign {FixtureDirVariable} to the CI-built fixture directory " +
                "(consumer_fixture.so/.control/--1.0.sql; see tests/native/consumer_fixture/README.md).");
        }
        foreach (string file in new[] { LibraryFileName, "consumer_fixture.control", "consumer_fixture--1.0.sql" })
        {
            if (!File.Exists(Path.Combine(dir, file)))
                throw new InvalidOperationException(
                    $"Consumer fixture file '{file}' not found in {FixtureDirVariable}='{dir}'.");
        }
        return dir;
    }

    private static PgConsumerExtensionSet FixtureSet(string fixtureDir) => new([
        Decl(Path.Combine(fixtureDir, LibraryFileName), LibraryFileName, PgConsumerExtensionFileKind.Library),
        Decl(Path.Combine(fixtureDir, "consumer_fixture.control"), "consumer_fixture.control", PgConsumerExtensionFileKind.Control),
        Decl(Path.Combine(fixtureDir, "consumer_fixture--1.0.sql"), "consumer_fixture--1.0.sql", PgConsumerExtensionFileKind.Sql),
    ]);

    private static PgConsumerExtensionFile Decl(string source, string fileName, PgConsumerExtensionFileKind kind) =>
        new(source, fileName, kind, Sha256Hex(source));

    private static string Sha256Hex(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static string NewDataDirectory()
    {
        var dataDirectory = Path.Combine(
            Path.GetTempPath(), "pginline-consumer-live-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDirectory);
        return dataDirectory;
    }

    private static void DeleteTree(string dataDirectory)
    {
        try
        {
            Directory.Delete(dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the disposable data directory.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
