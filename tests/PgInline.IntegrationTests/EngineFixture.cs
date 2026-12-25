using Xunit;
using Engine = PgInline.PgInline;

namespace PgInline.IntegrationTests;

/// <summary>
/// One engine lifetime for the whole testhost process. PgInline allows at
/// most one active native engine per process, so every
/// integration test class shares this fixture and runs sequentially in the
/// "Engine" collection. Cross-process scenarios (persistence across
/// processes, disposable bad-startup/parity hosts) stay in the smoke
/// scripts on purpose.
/// </summary>
public sealed class EngineFixture : IDisposable
{
    private static int s_tableCounter;

    public EngineFixture()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PGINLINE_NATIVE_PATH")))
            throw new InvalidOperationException(
                "Integration tests require a staged native payload: set PGINLINE_NATIVE_PATH " +
                "(and PGINLINE_RUNTIME_PATH where applicable) as scripts/smoke-linux.sh does, " +
                "then run via dotnet test. See AGENTS.md ## Tests.");

        DataDirectory = Path.Combine(Path.GetTempPath(), "pginline-integration-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DataDirectory);
        Db = Engine.Open(DataDirectory);
    }

    public Engine Db { get; }

    public string DataDirectory { get; }

    /// <summary>Unique table name so tests sharing one session cannot collide.</summary>
    public string NewTable(string prefix = "it")
    {
        var suffix = Interlocked.Increment(ref s_tableCounter).ToString();
        return $"{prefix}_{suffix}_{Guid.NewGuid().ToString("N")[..8]}";
    }

    public void Dispose()
    {
        // DIAGNOSTIC (round 14, revert after diagnosis): shutdown-phase
        // markers localizing the deterministic testhost abort after
        // green suites (fixture dispose vs post-fixture runtime exit).
        Console.WriteLine("S14-FIXTURE-BEFORE-DISPOSE");
        Console.Out.Flush();
        Db.Dispose();
        Console.WriteLine("S14-FIXTURE-AFTER-DB-DISPOSE");
        Console.Out.Flush();
        try
        {
            Directory.Delete(DataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the disposable data directory.
        }
        catch (UnauthorizedAccessException)
        {
        }
        Console.WriteLine("S14-FIXTURE-AFTER-DISPOSE");
        Console.Out.Flush();
    }
}

[CollectionDefinition("Engine", DisableParallelization = true)]
public sealed class EngineCollection : ICollectionFixture<EngineFixture>;

[Collection("Engine")]
public abstract class EngineTestBase
{
    protected EngineTestBase(EngineFixture fixture) => Fixture = fixture;

    protected EngineFixture Fixture { get; }

    protected Engine Db => Fixture.Db;
}
