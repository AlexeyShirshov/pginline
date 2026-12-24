using Xunit;
using Engine = PgInline.PgInline;

namespace PgInline.IntegrationTests;

// pr-102 corrective (n=2/3): named EMBEDDED-runtime evidence for the
// dfmgr staged-identity guard, complementing the gated named evidence in
// PgSessionBaselineTimelineTests. Runs in its own serialized collection
// (same pattern as ReopenSameDirTests: own lifetime, never parallel with
// the Engine collection) and opens one embedded lifetime by clearing
// PGINLINE_SPAWN_CHILD_PROTOTYPE only for the duration of the Open call
// (the gate is decided at native open; the variable is restored
// immediately after). Baseline tests are unchanged; this file only adds
// named evidence markers to the shared timeline evidence file.
[CollectionDefinition("Pr102StagedGuard", DisableParallelization = true)]
public sealed class Pr102StagedGuardCollection;

[Collection("Pr102StagedGuard")]
public sealed class Pr102StagedGuardEvidenceTests(ITestOutputHelper output)
{
    [Fact]
    public void EmbeddedStagedVectorLoadAndUnstagedGuardRejection_NamedEvidence()
    {
        string? runtimeDir = Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH");
        string? fixtureDir = Environment.GetEnvironmentVariable("PGINLINE_CONSUMER_FIXTURE_DIR");
        if (string.IsNullOrWhiteSpace(runtimeDir) || string.IsNullOrWhiteSpace(fixtureDir) ||
            !File.Exists(Path.Combine(fixtureDir, "consumer_fixture.so")))
        {
            Assert.Skip("pr-102 embedded named evidence requires PGINLINE_RUNTIME_PATH and the consumer fixture.");
        }

        void Evidence(string label)
        {
            var line = $"ISSUE98-BASELINE-TIMELINE-EVIDENCE {label}";
            output.WriteLine(line);
            Console.WriteLine(line);
            var timelinePath = Environment.GetEnvironmentVariable("ISSUE98_BASELINE_TIMELINE_FILE");
            if (string.IsNullOrWhiteSpace(timelinePath))
                timelinePath = Path.Combine(AppContext.BaseDirectory, "baseline-timeline.txt");
            try
            {
                File.AppendAllText(timelinePath, line + "\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort evidence export: never fail the scenario on IO.
            }
        }

        string dataDirectory = Path.Combine(
            Path.GetTempPath(), "pginline-pr102-embedded-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDirectory);
        string pkglib = Path.Combine(runtimeDir, "lib", "postgresql");
        string unstagedName = "consumer_fixture_unstaged_embedded";
        string unstagedPath = Path.Combine(pkglib, unstagedName + ".so");
        try
        {
            string? savedGate = Environment.GetEnvironmentVariable("PGINLINE_SPAWN_CHILD_PROTOTYPE");
            Engine engine;
            Environment.SetEnvironmentVariable("PGINLINE_SPAWN_CHILD_PROTOTYPE", null);
            try
            {
                engine = Engine.Open(dataDirectory, runtimeDir);
            }
            finally
            {
                Environment.SetEnvironmentVariable("PGINLINE_SPAWN_CHILD_PROTOTYPE", savedGate);
            }

            using (engine)
            {
                // Bundled staged dependency loads in the embedded backend.
                engine.Execute("LOAD '$libdir/vector'");
                Evidence("PR102-EMBEDDED-STAGED-VECTOR-LOAD-OK");

                // Unstaged library (placed, never tracked) is rejected by
                // the guard itself, not by a loader dependency error.
                File.Copy(Path.Combine(fixtureDir, "consumer_fixture.so"), unstagedPath, overwrite: true);
                var error = Assert.Throws<PgSqlException>(
                    () => engine.Execute($"LOAD '$libdir/{unstagedName}'"));
                Assert.Contains("staged identity not established", error.Message);
                Evidence("PR102-EMBEDDED-UNSTAGED-REJECTED-GUARD");
                Assert.Equal(42, engine.Scalar<int>("SELECT 42"));
            }
        }
        finally
        {
            if (File.Exists(unstagedPath)) File.Delete(unstagedPath);
            try { Directory.Delete(dataDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
