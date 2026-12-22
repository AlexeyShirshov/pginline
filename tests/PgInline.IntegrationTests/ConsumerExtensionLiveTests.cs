using System.Security.Cryptography;
using Xunit;
using Engine = PgInline.PgInline;

namespace PgInline.IntegrationTests;

// Issue #91 step A (Linux native acceptance): authored live coverage for a
// hand-written consumer extension fixture (tests/native/consumer_fixture/)
// staged through the managed PgConsumerExtensionSet API. These tests
// deliberately do NOT use EngineFixture (it holds one engine opened without
// a consumer set for the whole testhost): they run in their own serialized
// collection (pattern of the issue-#87 reopen tests), opening their own
// engine on their own temporary data directory. The fixture artifact is
// built by the CI native/test build and located via
// PGINLINE_CONSUMER_FIXTURE_DIR; step A authors and compiles these tests
// only — live execution is the CI remainder, not a local proof.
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
        finally { DeleteTree(dataDirectory); }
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
        finally { DeleteTree(dataDirectory); }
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
            string? runtimeDir = Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH");
            if (!string.IsNullOrWhiteSpace(runtimeDir))
            {
                string pkglib = Path.Combine(runtimeDir, "lib", "postgresql");
                Directory.CreateDirectory(pkglib);
                File.Copy(
                    Path.Combine(fixtureDir, "consumer_fixture.so"),
                    Path.Combine(pkglib, "consumer_fixture.so"),
                    overwrite: true);
            }

            string outsidePath = Path.Combine(
                Path.GetTempPath(), "pginline-consumer-fixture-outside-" + Guid.NewGuid().ToString("N") + ".so");
            File.Copy(
                Path.Combine(fixtureDir, "consumer_fixture.so"),
                outsidePath);

            try
            {
                using var engine = Engine.Open(dataDirectory, runtimeDir);
                Assert.Throws<PgSqlException>(() => engine.Execute("LOAD '$libdir/consumer_fixture'"));
                string escaped = outsidePath.Replace("'", "''");
                Assert.Throws<PgSqlException>(() => engine.Execute($"LOAD '{escaped}'"));
                Assert.Equal(42, engine.Scalar<int>("SELECT 42"));
            }
            finally { File.Delete(outsidePath); }
        }
        finally { DeleteTree(dataDirectory); }
    }

    private static Engine OpenStaged(string dataDirectory, PgConsumerExtensionSet set)
    {
        string? runtimeDir = Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH");
        return Engine.Open(dataDirectory, string.IsNullOrWhiteSpace(runtimeDir) ? null : runtimeDir, set);
    }

    private static string FixtureDir()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Skip("Consumer extension live fixture is Linux-only in step A (issue #91); macOS/Windows acceptance are later campaign boundaries.");
        string? dir = Environment.GetEnvironmentVariable(FixtureDirVariable);
        if (string.IsNullOrWhiteSpace(dir))
            throw new InvalidOperationException(
                $"Consumer fixture directory is not set: assign {FixtureDirVariable} to the CI-built fixture directory " +
                "(consumer_fixture.so/.control/--1.0.sql; see tests/native/consumer_fixture/README.md).");
        foreach (string file in new[] { "consumer_fixture.so", "consumer_fixture.control", "consumer_fixture--1.0.sql" })
        {
            if (!File.Exists(Path.Combine(dir, file)))
                throw new InvalidOperationException(
                    $"Consumer fixture file '{file}' not found in {FixtureDirVariable}='{dir}'.");
        }
        return dir;
    }

    private static PgConsumerExtensionSet FixtureSet(string fixtureDir) => new([
        Decl(Path.Combine(fixtureDir, "consumer_fixture.so"), "consumer_fixture.so", PgConsumerExtensionFileKind.Library),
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
