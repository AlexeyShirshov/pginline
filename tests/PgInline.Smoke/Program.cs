using System.Globalization;

namespace PgInline.Smoke;

internal static class Program
{
    private static void Main(string[] args)
    {
        var version = PgInlineRuntime.AbiVersion;
        Require(version == 2, $"Unexpected native ABI version: {version}");
        Console.WriteLine("PASS: abi-probe");

        if (args.Length == 0)
            return;

        // Preserve the original single-directory smoke invocation.
        var mode = args.Length == 1 ? "--write" : args[0];
        Require(args.Length is 1 or 2 && mode is "--write" or "--read" or "--bad-startup",
            "Usage: PgInline.Smoke [--write|--read] initialized-data-directory");

        var dataPath = Path.GetFullPath(args[^1]);
        if (mode == "--bad-startup")
        {
            try
            {
                using var bad = PgInline.Open(dataPath);
                throw new InvalidOperationException("Invalid cluster unexpectedly opened.");
            }
            catch (PgNativeException error)
            {
                Require(error.Status == 4 && error.Message.Contains("PostgreSQL", StringComparison.Ordinal),
                    $"Unexpected startup diagnostic: {error.Message}");
                Console.WriteLine($"Startup diagnostic: {error.Message}");
                Console.WriteLine("PASS: startup-error-contained");
            }
            return;
        }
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
            db.Execute("CREATE TABLE test (id int PRIMARY KEY)");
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

        var syntax = ExpectSqlError(db, "SELEC 1", "42601");
        Require(syntax.Position is > 0, "Syntax position was not preserved.");
        Require(db.Query("SELECT 1").Rows[0][0] == "1", "Recovery after syntax error failed.");
        var unique = ExpectSqlError(db, "INSERT INTO test VALUES (42)", "23505");
        Require(unique.ConstraintName == "test_pkey" && unique.TableName == "test" && unique.Detail is not null,
            "Constraint diagnostics were not preserved.");
        Require(db.Query("SELECT count(*) FROM test").Rows[0][0] == "1", "Recovery after constraint error failed.");
        for (int i = 0; i < 20; i++)
            Require(db.Query($"SELECT {i}").Rows[0][0] == i.ToString(CultureInfo.InvariantCulture), "Repeated exchange failed.");
        Require(syntax.SqlState == "42601" && unique.ConstraintName == "test_pkey", "Diagnostic lifetime corrupted.");
        Console.WriteLine("PASS: sql-error-recovery");
        Console.WriteLine("PASS: managed-diagnostic-lifetime");

        // A different managed task must continue relative I/O while the native
        // worker performs queries. The same opening thread also checks cwd.
        probe.CheckRelativeFile();
        Task.Run(probe.CheckRelativeFile).GetAwaiter().GetResult();
        var hostIo = Task.Run(() =>
        {
            for (int i = 0; i < 20; i++) probe.CheckRelativeFile();
        });
        db.Query("SELECT 1");
        hostIo.GetAwaiter().GetResult();
        probe.Capture("after-query");
        db.Dispose();
        probe.Capture("closed");
        probe.Report();
        Console.WriteLine("PASS: shutdown");
    }

    private static PgSqlException ExpectSqlError(PgInline db, string sql, string sqlState)
    {
        try
        {
            db.Execute(sql);
        }
        catch (PgSqlException error)
        {
            Require(error.SqlState == sqlState && error.Severity == "ERROR" && !string.IsNullOrWhiteSpace(error.Message),
                $"Expected SQLSTATE {sqlState}, received {error.SqlState}: {error.Message}");
            return error;
        }
        throw new InvalidOperationException($"Expected SQLSTATE {sqlState}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
