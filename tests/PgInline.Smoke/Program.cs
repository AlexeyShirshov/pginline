using System.Globalization;
using System.Runtime.CompilerServices;

namespace PgInline.Smoke;

internal static class Program
{
    private static void Main(string[] args)
    {
        bool aot = !RuntimeFeature.IsDynamicCodeSupported && !RuntimeFeature.IsDynamicCodeCompiled;
        if (Environment.GetEnvironmentVariable("PGINLINE_EXPECT_AOT") == "1" && !aot)
            throw new InvalidOperationException("The Native AOT test was executed with a dynamic-code runtime.");
        Console.WriteLine("EXECUTION_MODE=" + (aot ? "native-aot" : "jit"));
        if (aot) Console.WriteLine("PASS: native-aot-execution");
        var version = PgInlineRuntime.AbiVersion;
        Require(version == 9, $"Unexpected native ABI version: {version}");
        Console.WriteLine("PASS: abi-probe");

        if (args.Length == 0)
            return;

        // Differential SQL mode is a separate disposable host, not a second
        // engine lifetime inside an ordinary regression process.
        if (args.Length == 3 && args[0] == "--reference-parity")
        {
            RegressionSmoke.ReferenceParity(args[1], args[2]);
            return;
        }

        // Preserve the original single-directory smoke invocation.
        var mode = args.Length == 1 ? "--write" : args[0];
        Require(args.Length is 1 or 2 && mode is "--write" or "--read" or "--bad-startup" or "--control",
            "Usage: PgInline.Smoke [--write|--read|--bad-startup|--control] data-directory");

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
        probe.Capture("warmup");
        Task.Run(probe.CheckRelativeFile).GetAwaiter().GetResult();
        probe.Capture("before");
        if (mode == "--control")
        {
            probe.Capture("active");
            for (int i = 0; i < 20; i++)
                Task.Run(probe.CheckRelativeFile).GetAwaiter().GetResult();
            probe.Capture("after-query");
            probe.Capture("closed");
            probe.Report();
            Console.WriteLine("PASS: warmed-host-control");
            return;
        }

        if (mode == "--write")
        {
            // Invalid paths must not consume the native engine lifetime or
            // overwrite unrelated content.
            var invalid = dataPath + "-nonempty";
            Directory.CreateDirectory(invalid);
            File.WriteAllText(Path.Combine(invalid, "keep.txt"), "preserve");
            ExpectFailure<IOException>(() => PgInline.Open(invalid));
            Require(File.ReadAllText(Path.Combine(invalid, "keep.txt")) == "preserve", "Unrelated content was modified.");
            Directory.Delete(invalid, true);
            var incompatible = dataPath + "-incompatible";
            Directory.CreateDirectory(incompatible);
            File.WriteAllText(Path.Combine(incompatible, "PG_VERSION"), "16\n");
            ExpectFailure<InvalidDataException>(() => PgInline.Open(incompatible));
            Require(File.ReadAllText(Path.Combine(incompatible, "PG_VERSION")) == "16\n", "Incompatible cluster was modified.");
            Directory.Delete(incompatible, true);
            var linked = dataPath + "-symlink";
            Directory.CreateSymbolicLink(linked, dataPath + "-absent");
            ExpectFailure<IOException>(() => PgInline.Open(linked));
            File.Delete(linked);
            Require(!Directory.Exists(dataPath), "New-cluster smoke must start with an absent destination.");
            Console.WriteLine("PASS: bootstrap-rejections");
        }

        // Open on a different managed thread than the caller doing queries.
        using var db = Task.Factory.StartNew(() => PgInline.Open(dataPath),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
        if (mode == "--write")
        {
            Require(File.Exists(Path.Combine(dataPath, "PG_VERSION")), "Missing initialized cluster.");
            Require(!File.Exists(Path.Combine(dataPath, ".pginline-seed-copy")), "Incomplete template was published.");
            Console.WriteLine("PASS: bootstrap-in-process");
        }
        string blockedPath = dataPath + "-second-engine";
        ExpectFailure<InvalidOperationException>(() => PgInline.Open(blockedPath));
        Require(!Directory.Exists(blockedPath), "Rejected second engine changed the filesystem.");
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

        ParameterSmoke.Run(db);
        BatchAndTypeSmoke.RunAsync(db).GetAwaiter().GetResult();
        CopyVectorSmoke.RunAsync(db, mode == "--write").GetAwaiter().GetResult();
        LifecycleSmoke.RunAsync(db, mode == "--write").GetAwaiter().GetResult();
        RegressionSmoke.VersionGates(db);
        // Benchmark only once per execution mode/architecture, after warming.
        if (mode == "--write") RegressionSmoke.Measure(db, aot ? "native-aot" : "jit");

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
        using (var barrier = new Barrier(4))
        {
            var threads = Enumerable.Range(0, 4).Select(worker => Task.Factory.StartNew(() =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(15));
                for (int i = 0; i < 20; i++)
                {
                    int value = worker * 100 + i;
                    Require(db.Scalar<int>("SELECT $1", PgParameter.Int32(value)) == value,
                        "Cross-thread query result was corrupted.");
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            Task.WhenAll(threads).GetAwaiter().GetResult();
        }
        Console.WriteLine("PASS: cross-thread-serialization");

        if (mode == "--write")
        {
            db.Execute("BEGIN");
            db.Execute("INSERT INTO test VALUES (99)");
        }
        else
        {
            Require(db.Query("SELECT count(*) FROM test WHERE id=99").Rows[0][0] == "0",
                "Uncommitted transaction survived independent process reopen.");
            Console.WriteLine("PASS: transaction-rollback");
        }

        probe.Capture("after-query");
        ExpectFailure<InvalidOperationException>(() => PgInline.Open(blockedPath));
        Require(!Directory.Exists(blockedPath), "Rejected overlapping open changed the filesystem.");
        Console.WriteLine("PASS: single-active-lifetime");
        // Dispose with an outstanding reader (backpressured producer) and
        // accepted buffered work. The native lifetime must close without hanging.
        var accepted = db.QueryAsync("SELECT 17", CancellationToken.None);
        var abandoned = db.OpenReader("SELECT generate_series(1, 2000000)");
        Require(abandoned.Read(), "Expected an active reader before shutdown.");
        Task.Factory.StartNew(db.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning,
            TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        Require(accepted.GetAwaiter().GetResult().Get<int>(0, 0) == 17, "Accepted queued work was lost.");
        abandoned.Dispose();
        Console.WriteLine("PASS: pending-disposal");
        Require(result.Rows[0][0] == "42" && result.Get<int>(0, 0) == 42, "Buffered result lifetime was lost during disposal.");
        db.Dispose();
        ExpectFailure<ObjectDisposedException>(() => db.Query("SELECT 1"));
        // A real sequential lifetime initializes its own directory, so keep
        // it distinct from the rejected-overlap probe and from other modes.
        string sequentialPath = dataPath + "-sequential-" + mode.TrimStart('-');
        try
        {
            using (var reopened = PgInline.Open(sequentialPath))
            {
                reopened.Execute("CREATE TABLE sequential_reopen (id int)");
                reopened.Execute("INSERT INTO sequential_reopen VALUES (7)");
                Require(reopened.Query("SELECT id FROM sequential_reopen").Rows[0][0] == "7",
                    "Sequential second lifetime did not serve its own database.");
            }
        }
        finally
        {
            if (Directory.Exists(sequentialPath)) Directory.Delete(sequentialPath, true);
        }
        Console.WriteLine("PASS: sequential-lifetimes");
        probe.Capture("closed");
        probe.Report();
        Console.WriteLine("PASS: shutdown");
    }

    private static void ExpectFailure<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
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
