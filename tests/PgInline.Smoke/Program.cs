using System.Globalization;

namespace PgInline.Smoke;

internal static class Program
{
    private static void Main(string[] args)
    {
        var version = PgInlineRuntime.AbiVersion;
        if (version != 1)
            throw new InvalidOperationException($"Unexpected native ABI version: {version}");

        Console.WriteLine($"PgInline native ABI {version} loaded successfully.");

        if (args.Length == 0)
            return;
        if (args.Length != 1)
            throw new ArgumentException("Usage: PgInline.Smoke [initialized-data-directory]");

        using var db = PgInline.Open(args[0]);

        db.Execute("CREATE TABLE test (id int)");
        db.Execute("INSERT INTO test VALUES (42)");

        var result = db.Query("SELECT * FROM test");
        if (result.Columns.Count != 1 || result.Columns[0] != "id" ||
            result.Rows.Count != 1 || result.Rows[0].Length != 1 || result.Rows[0][0] != "42")
            throw new InvalidOperationException("Unexpected SELECT result.");

        var engine = db.Query("SELECT version(), pg_backend_pid()");
        if (engine.Rows.Count != 1 || engine.Rows[0].Length != 2 ||
            engine.Rows[0][0]?.StartsWith("PostgreSQL ", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Unexpected PostgreSQL version response.");
        if (engine.Rows[0][1] != Environment.ProcessId.ToString(CultureInfo.InvariantCulture))
            throw new InvalidOperationException("PostgreSQL backend PID does not match the .NET process.");

        Console.WriteLine($"Engine: {engine.Rows[0][0]}");
        Console.WriteLine($"Backend and .NET PID: {Environment.ProcessId}");
        Console.WriteLine($"SELECT result: {result.Columns[0]} = {result.Rows[0][0]}");
        db.Dispose();
        Console.WriteLine("PASS: native in-process PostgreSQL CREATE / INSERT / SELECT / shutdown.");
    }
}
