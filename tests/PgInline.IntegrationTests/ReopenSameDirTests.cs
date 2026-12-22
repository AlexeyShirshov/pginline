using Xunit;
using Engine = PgInline.PgInline;

namespace PgInline.IntegrationTests;

// Issue #87 (L-87-4): same-process reopen of the same data directory after a
// clean Dispose / DisposeAsync. These tests deliberately do NOT use
// EngineFixture: that fixture holds one active engine for the whole testhost,
// so a second lifetime cannot start while it is alive. They run in their own
// serialized collection (never parallel with the Engine collection, which is
// likewise DisableParallelization), opening their own engine on their own
// temporary data directory. Locally this file is compile-only evidence (the
// dev host cannot load the staged payload); the live run is the per-RID CI
// gate (S-87), not a local proof.
[CollectionDefinition("ReopenSameDir", DisableParallelization = true)]
public sealed class ReopenSameDirCollection;

[Collection("ReopenSameDir")]
public sealed class ReopenSameDirTests
{
    // TEMPORARY diagnostic markers (issue #87 osx-x64 segfault isolation):
    // appended to a plain file so the last completed step survives a native
    // crash; removed once the faulting close is identified.
    private static void Mark(string label)
    {
        try
        {
            string path = Environment.GetEnvironmentVariable("PGINLINE_REOPEN_MARKERS")
                ?? Path.Combine(Path.GetTempPath(), "pginline-reopen-markers.log");
            File.AppendAllText(path, label + "\n");
        }
        catch { }
    }

    [Fact]
    public void Dispose_ThenOpenSameDir_ReadsCommittedMarker()
    {
        var dataDirectory = NewDataDirectory();
        try
        {
            Mark("t1-before-open1");
            using (var engine = Engine.Open(dataDirectory))
            {
                Mark("t1-after-open1");
                engine.Execute("CREATE TABLE reopen_marker (id int PRIMARY KEY, note text)");
                Assert.Equal(1, engine.ExecuteNonQuery(
                    "INSERT INTO reopen_marker VALUES ($1, $2)",
                    PgParameter.Int32(87), PgParameter.Text("committed-before-dispose")));
            }
            Mark("t1-after-dispose1");

            Mark("t1-before-open2");
            using (var reopened = Engine.Open(dataDirectory))
            {
                Mark("t1-after-open2");
                // At most one engine may be active: a concurrent open is refused.
                Assert.Throws<InvalidOperationException>(() => Engine.Open(dataDirectory));
                Assert.Equal("committed-before-dispose",
                    reopened.Scalar<string>("SELECT note FROM reopen_marker WHERE id = 87"));
            }
            Mark("t1-after-dispose2");
        }
        finally { DeleteTree(dataDirectory); }
    }

    [Fact]
    public async Task DisposeAsync_ThenOpenSameDir_ReadsCommittedMarker()
    {
        var dataDirectory = NewDataDirectory();
        try
        {
            Mark("t2-before-open1");
            await using (var engine = Engine.Open(dataDirectory))
            {
                Mark("t2-after-open1");
                engine.Execute("CREATE TABLE reopen_marker (id int PRIMARY KEY, note text)");
                Assert.Equal(1, engine.ExecuteNonQuery(
                    "INSERT INTO reopen_marker VALUES ($1, $2)",
                    PgParameter.Int32(87), PgParameter.Text("committed-before-dispose-async")));
            }
            Mark("t2-after-dispose1");

            Mark("t2-before-open2");
            using (var reopened = Engine.Open(dataDirectory))
            {
                Mark("t2-after-open2");
                Assert.Equal("committed-before-dispose-async",
                    reopened.Scalar<string>("SELECT note FROM reopen_marker WHERE id = 87"));
            }
            Mark("t2-after-dispose2");
        }
        finally { DeleteTree(dataDirectory); }
    }

    private static string NewDataDirectory()
    {
        var dataDirectory = Path.Combine(
            Path.GetTempPath(), "pginline-reopen-tests", Guid.NewGuid().ToString("N"));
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
