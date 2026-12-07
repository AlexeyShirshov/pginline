using System.Globalization;

namespace PgInline.Smoke;

internal static class Program
{
    private static void Main(string[] args)
    {
        var version = PgInlineRuntime.AbiVersion;
        Require(version == 1, $"Unexpected native ABI version: {version}");
        Console.WriteLine("PASS: abi-probe");

        if (args.Length == 0)
            return;

        // Preserve the original single-directory smoke invocation.
        var mode = args.Length == 1 ? "--write" : args[0];
        Require(args.Length is 1 or 2 && mode is "--write" or "--read",
            "Usage: PgInline.Smoke [--write|--read] initialized-data-directory");

        var dataPath = Path.GetFullPath(args[^1]);
        var probe = new HostStateProbe();
        probe.Capture("before");

        using var db = PgInline.Open(dataPath);
        probe.Capture("active");

        var engine = db.Query("SELECT version(), pg_backend_pid(), current_setting('server_version_num')");
        Require(engine.Rows.Count == 1 && engine.Rows[0].Length == 3 &&
            engine.Rows[0][0]?.StartsWith("PostgreSQL ", StringComparison.Ordinal) == true,
            "Unexpected PostgreSQL version response.");
        Require(engine.Rows[0][1] == Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            "PostgreSQL backend PID does not match the .NET process.");
        Require(engine.Rows[0][2] == "170005", "Unexpected pinned PostgreSQL version.");
        Console.WriteLine($"Engine: {engine.Rows[0][0]}");
        Console.WriteLine($"Backend and .NET PID: {Environment.ProcessId}");
        Console.WriteLine("PASS: engine-identity");

        if (mode == "--write")
        {
            db.Execute("CREATE TABLE test (id int)");
            db.Execute("INSERT INTO test VALUES (42)");
        }

        var result = db.Query("SELECT * FROM test");
        Require(result.Columns.Count == 1 && result.Columns[0] == "id" &&
            result.Rows.Count == 1 && result.Rows[0].Length == 1 && result.Rows[0][0] == "42",
            "Unexpected SELECT result.");
        Console.WriteLine($"SELECT result: {result.Columns[0]} = {result.Rows[0][0]}");
        Console.WriteLine(mode == "--write" ? "PASS: create-insert-select" : "PASS: persisted-row");

        var text = db.Query("SELECT 'Привет'::text AS greeting, NULL::text AS missing, TRUE AS truth");
        Require(text.Columns.SequenceEqual(new[] { "greeting", "missing", "truth" }) &&
            text.Rows.Count == 1 &&
            text.Rows[0].SequenceEqual(new string?[] { "Привет", null, "t" }),
            "Unexpected text, NULL or boolean result.");
        var empty = db.Query("SELECT id FROM test WHERE FALSE");
        Require(empty.Columns.SequenceEqual(new[] { "id" }) && empty.Rows.Count == 0,
            "Unexpected empty row set.");
        Console.WriteLine("PASS: text-null-empty-results");

        probe.Capture("after-query");
        db.Dispose();
        probe.Capture("closed");
        probe.Report();
        Console.WriteLine("PASS: shutdown");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
