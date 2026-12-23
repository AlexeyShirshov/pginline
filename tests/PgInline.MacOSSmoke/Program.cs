using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PgInline.MacOSSmoke;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            Run(args);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Run(string[] args)
    {
        if (OperatingSystem.IsMacOS() && args.Length == 3 && args[0] == "--reference-parity")
        {
            global::PgInline.Smoke.RegressionSmoke.ReferenceParity(args[1], args[2]);
            return;
        }
        if (!OperatingSystem.IsMacOS() || args.Length is not (2 or 3) ||
            args[0] is not ("write" or "write-empty" or "read" or "bad-startup" or "crash-write" or "crash-reopen" or "crash-verify"))
            throw new ArgumentException("Usage: PgInline.MacOSSmoke mode data-directory [development-runtime-directory]");

        string mode = args[0];
        string data = Path.GetFullPath(args[1]);
        bool packaged = args.Length == 2;
        string? runtime = packaged ? null : Path.GetFullPath(args[2]);
        bool aot = !RuntimeFeature.IsDynamicCodeSupported && !RuntimeFeature.IsDynamicCodeCompiled;
        Require(aot == (Environment.GetEnvironmentVariable("PGINLINE_EXPECT_AOT") == "1"),
            "Wrong managed execution mode.");
        Console.WriteLine("EXECUTION_MODE=" + (aot ? "native-aot" : "jit"));
        string markerPrefix = aot ? "macos-managed-aot-" : "macos-managed-jit-";
        string rid = PgInlineRuntime.RuntimeIdentifier;
        Require(rid is "osx-arm64" or "osx-x64" && PgInlineRuntime.AbiVersion == 9,
            "Incorrect native macOS ABI/RID.");
        if (packaged)
        {
            Require(Environment.GetEnvironmentVariable("PGINLINE_NATIVE_PATH") is null &&
                    Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH") is null,
                "Installed package must not use development overrides.");
            Require(rid == Environment.GetEnvironmentVariable("PGINLINE_EXPECT_RID") &&
                    RuntimeInformation.ProcessArchitecture == (rid == "osx-x64" ? Architecture.X64 : Architecture.Arm64),
                "Wrong installed-package RID or process architecture.");
        }
        if (mode == "bad-startup")
        {
            try { using var bad = PgInline.Open(data, runtime); }
            catch (PgNativeException error) when (error.Status == 4)
            {
                Console.WriteLine("PASS: macos-managed-startup-error-contained");
                return;
            }
            throw new InvalidOperationException("Invalid configuration unexpectedly opened.");
        }
        bool writing = mode is "write" or "write-empty";

        if (mode is "crash-write" or "crash-reopen" or "crash-verify")
        {
            CrashRecovery(mode, data, runtime);
            return;
        }

        string cwd = Directory.GetCurrentDirectory();
        string sentinel = ".pginline-macos-host-" + Guid.NewGuid().ToString("N") + ".txt";
        File.WriteAllText(sentinel, "host-relative-io");
        string? previousUser = Environment.GetEnvironmentVariable("PGUSER");
        Environment.SetEnvironmentVariable("PGUSER", "managed-host-user");
        CultureInfo culture = CultureInfo.CurrentCulture;
        CultureInfo uiCulture = CultureInfo.CurrentUICulture;

        try
        {
            VerifyBootstrapRejections(data, runtime);
            if (mode == "write" && Directory.Exists(data))
                throw new InvalidOperationException("The write smoke must start with a nonexistent data directory.");
            if (mode == "write-empty")
                Require(Directory.Exists(data) && !Directory.EnumerateFileSystemEntries(data).Any(),
                    "The write-empty smoke requires an empty target.");
            if (mode == "read" && !File.Exists(Path.Combine(data, "PG_VERSION")))
                throw new InvalidOperationException("The reopen smoke requires an existing cluster.");

            string systemId;
            using (var db = Task.Factory.StartNew(() => PgInline.Open(data, runtime),
                       CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                   .GetAwaiter().GetResult())
            {
                var identity = db.Query(
                    "SELECT pg_backend_pid()::text, current_setting('server_version_num'), system_identifier::text FROM pg_control_system()");
                Require(identity.Rows.Count == 1 && identity.Rows[0][0] == Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                    "PostgreSQL backend PID does not match the managed host process.");
                Require(identity.Rows[0][1] == "170005", "Unexpected PostgreSQL version.");
                systemId = identity.Rows[0][2] ?? throw new InvalidDataException("Missing PostgreSQL system identifier.");
                Console.WriteLine("SYSTEM_ID=" + systemId);
                Console.WriteLine("PASS: " + markerPrefix + "same-pid");

                if (writing)
                {
                    db.Execute("CREATE TABLE macos_managed_probe(id integer PRIMARY KEY, payload text NOT NULL)");
                    db.Execute("INSERT INTO macos_managed_probe VALUES (42, 'Привет macOS')");
                    db.Execute("""
                        CREATE FUNCTION macos_managed_answer() RETURNS integer
                        LANGUAGE plpgsql AS $$ BEGIN RETURN 42; END $$
                        """);
                }

                var row = db.Query("SELECT payload FROM macos_managed_probe WHERE id = 42");
                Require(row.Rows.Count == 1 && row.Rows[0][0] == "Привет macOS",
                    "Managed JIT could not read the persisted PostgreSQL row.");
                Require(db.Query("SELECT macos_managed_answer()::text").Rows[0][0] == "42",
                    "Statically linked PL/pgSQL did not execute through the managed ABI.");
                Console.WriteLine("PASS: " + markerPrefix + "sql-plpgsql");

                // Reuse exactly the existing provider COPY/vector regression,
                // including managed codecs, arrays and real index plans.
                global::PgInline.Smoke.CopyVectorSmoke.RunAsync(db, writing).GetAwaiter().GetResult();
                Console.WriteLine("PASS: macos-managed-static-pgvector");

                if (packaged)
                {
                    global::PgInline.Smoke.ParameterSmoke.Run(db);
                    global::PgInline.Smoke.BatchAndTypeSmoke.RunAsync(db).GetAwaiter().GetResult();
                    global::PgInline.Smoke.LifecycleSmoke.RunAsync(db, writing).GetAwaiter().GetResult();
                    global::PgInline.Smoke.RegressionSmoke.VersionGates(db);
                    if (writing)
                        global::PgInline.Smoke.RegressionSmoke.Measure(db, aot ? "native-aot" : "jit");
                    // The bounded provider export set (issue #91, ABI 9)
                    // intentionally exports the PostgreSQL backend surface
                    // (error_context_stack, plpgsql_call_handler, vector_in
                    // included) so consumer extensions can link against it;
                    // those names are no longer an escape. What must still
                    // never reach the host global scope are the provider's
                    // internal host-side symbols: the darwin loader redirects
                    // and the worker isolate entry, excluded from the export
                    // fragment by the pginline_ prefix rule.
                    var host = NativeLibrary.GetMainProgramHandle();
                    Require(!NativeLibrary.TryGetExport(host, "pginline_darwin_redirect_dlopen", out _) &&
                            !NativeLibrary.TryGetExport(host, "pginline_darwin_redirect_dlsym", out _) &&
                            !NativeLibrary.TryGetExport(host, "pginline_worker_isolate", out _),
                        "Private provider-internal symbols escaped into the host.");
                    Console.WriteLine("PASS: macos-installed-managed-regressions");
                }

                db.Execute("SET statement_timeout = '200ms'");
                try
                {
                    db.Query("SELECT pg_sleep(3)");
                    throw new InvalidOperationException("The server statement_timeout did not interrupt pg_sleep.");
                }
                catch (PgSqlException error) when (
                    error.SqlState == "57014" &&
                    error.Message.Contains("statement timeout", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("PASS: " + markerPrefix + "server-statement-timeout");
                }
                db.Execute("SET statement_timeout = 0");

                try
                {
                    db.Query("SELECT pg_sleep(3)",
                        new PgCommandOptions(Timeout: TimeSpan.FromMilliseconds(200)));
                    throw new InvalidOperationException("The managed command timeout did not cancel pg_sleep.");
                }
                catch (TimeoutException error) when (
                    error.InnerException is PgSqlException sql &&
                    sql.SqlState == "57014" &&
                    sql.Message.Contains("user request", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("PASS: " + markerPrefix + "command-cancellation");
                }
                Require(db.Query("SELECT 42::text").Rows[0][0] == "42",
                    "The managed session did not recover after timeout/cancellation.");

                var hostIo = Task.Run(() =>
                {
                    for (int i = 0; i < 20; ++i)
                    {
                        Require(Directory.GetCurrentDirectory() == cwd, "PostgreSQL changed the host cwd.");
                        Require(File.ReadAllText(sentinel) == "host-relative-io",
                            "PostgreSQL changed host relative file I/O.");
                        Require(Environment.GetEnvironmentVariable("PGUSER") == "managed-host-user",
                            "PostgreSQL changed the host environment.");
                    }
                });
                db.Query("SELECT pg_sleep(0.25)");
                hostIo.GetAwaiter().GetResult();
                Require(CultureInfo.CurrentCulture == culture && CultureInfo.CurrentUICulture == uiCulture,
                    "PostgreSQL changed the managed thread cultures.");
                Console.WriteLine("PASS: " + markerPrefix + "host-isolation");
            }

            Require(File.Exists(Path.Combine(data, "PG_VERSION")) &&
                    !File.Exists(Path.Combine(data, ".pginline-seed-copy")) &&
                    !File.Exists(Path.Combine(data, "postmaster.pid")),
                "The initialized cluster is incomplete or was not cleanly shut down.");
            UnixFileMode dataMode = File.GetUnixFileMode(data);
            UnixFileMode controlMode = File.GetUnixFileMode(Path.Combine(data, "global", "pg_control"));
            Require((dataMode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                 UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0 &&
                    (controlMode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead |
                                    UnixFileMode.OtherWrite)) == 0,
                "The bootstrapped cluster permissions are not private.");
            Console.WriteLine("PASS: " + markerPrefix + (writing ? "in-process-bootstrap" : "persisted-reopen"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PGUSER", previousUser);
            File.Delete(sentinel);
        }
    }

    // Only the parent regression runner terminates its own disposable writer.
    // The writer remains alive with an open transaction after the marker.
    // A normal Dispose/exit is not evidence of crash recovery.
    private static void CrashRecovery(string mode, string data, string? runtime)
    {
        bool writing = mode == "crash-write";
        Require(writing ? !Directory.Exists(data) : File.Exists(Path.Combine(data, "PG_VERSION")),
            "Unexpected crash fixture state.");
        using (var db = PgInline.Open(data, runtime))
        {
            Require(db.Scalar<int>("SELECT pg_backend_pid()") == Environment.ProcessId,
                "Crash regression must use real in-process PostgreSQL.");
            Require(db.Scalar<string>("SHOW fsync") == "on" &&
                db.Scalar<string>("SHOW synchronous_commit") == "on" &&
                db.Scalar<string>("SHOW full_page_writes") == "on", "Durability disabled.");
            string identity = db.Scalar<string>("SELECT system_identifier::text FROM pg_control_system()");
            if (writing)
            {
                db.Execute("CREATE EXTENSION vector");
                db.Execute("CREATE TABLE crash_probe(id int PRIMARY KEY, value text, embedding vector(3))");
                db.Execute("INSERT INTO crash_probe VALUES (0, 'checkpoint baseline', '[0,1,0]')");
                db.Execute("CREATE INDEX crash_probe_hnsw ON crash_probe USING hnsw(embedding vector_l2_ops)");
                db.Execute("CREATE INDEX crash_probe_ivf ON crash_probe USING ivfflat(embedding vector_cosine_ops) WITH (lists=1)");
                db.Execute("CHECKPOINT");
                string checkpoint = db.Scalar<string>("SELECT checkpoint_lsn::text FROM pg_control_checkpoint()");
                db.Execute("BEGIN");
                db.Execute("INSERT INTO crash_probe VALUES (1, 'committed after checkpoint', '[1,2,3]')");
                db.Execute("COMMIT");
                Require(db.Scalar<bool>("SELECT pg_current_wal_flush_lsn() > checkpoint_lsn FROM pg_control_checkpoint()"),
                    "Committed changes did not advance flushed WAL beyond the checkpoint.");
                db.Execute("BEGIN");
                db.Execute("INSERT INTO crash_probe VALUES (2, 'uncommitted', '[4,5,6]')");
                Require(db.Scalar<long>("SELECT count(*) FROM crash_probe") == 3 &&
                    db.TransactionState == PgTransactionState.Active, "Crash transaction is not active.");
                Require(checkpoint == db.Scalar<string>("SELECT checkpoint_lsn::text FROM pg_control_checkpoint()"),
                    "Crash fixture unexpectedly checkpointed the post-checkpoint commit.");
                Console.WriteLine("CRASH_SYSTEM_ID=" + identity);
                Console.WriteLine("CRASH_CHECKPOINT=" + checkpoint);
                Console.WriteLine("CRASH_HOST_PID=" + Environment.ProcessId);
                Console.WriteLine("CRASH_READY=committed-and-uncommitted");
                Console.Out.Flush();
                Thread.Sleep(Timeout.Infinite);
                throw new InvalidOperationException("Crash writer was not terminated by its parent.");
            }

            Require(db.Scalar<string>("SELECT value FROM crash_probe WHERE id=0") == "checkpoint baseline" &&
                db.Scalar<string>("SELECT value FROM crash_probe WHERE id=1") == "committed after checkpoint" &&
                db.Scalar<long>("SELECT count(*) FROM crash_probe WHERE id=2") == 0,
                "WAL recovery lost committed data or retained an uncommitted row.");
            Require(db.Scalar<long>("SELECT count(*) FROM crash_probe") == (mode == "crash-verify" ? 3L : 2L),
                "Unexpected number of persisted rows after recovery.");
            db.Execute("SET enable_seqscan=off");
            try
            {
                foreach (var (op, index) in new[] { ("<->", "crash_probe_hnsw"), ("<=>", "crash_probe_ivf") })
                {
                    string sql = $"SELECT id FROM crash_probe ORDER BY embedding {op} '[1,2,3]'::vector LIMIT 1";
                    Require(db.Query("EXPLAIN (COSTS OFF) " + sql).Rows.Any(row =>
                            row[0]?.Contains(index, StringComparison.Ordinal) == true),
                        $"Recovery did not use {index}.");
                    Require(db.Scalar<int>(sql) == 1, $"Recovered index {index} returned the wrong row.");
                }
            }
            finally { db.Execute("RESET enable_seqscan"); }
            if (mode == "crash-reopen")
            {
                db.Execute("INSERT INTO crash_probe VALUES (3, 'after recovery', '[9,8,7]')");
                db.Execute("CHECKPOINT");
            }
            else
                Require(db.Scalar<string>("SELECT value FROM crash_probe WHERE id=3") == "after recovery",
                    "Post-recovery commit was not persisted.");
            Console.WriteLine("CRASH_SYSTEM_ID=" + identity);
        }
        Require(!File.Exists(Path.Combine(data, "postmaster.pid")), "Recovery host did not close cleanly.");
        Console.WriteLine(mode == "crash-reopen"
            ? "PASS: macos-crash-wal-and-index-recovery"
            : "PASS: macos-crash-persisted-recovery");
    }

    private static void VerifyBootstrapRejections(string data, string? runtime)
    {
        string nonempty = data + "-nonempty";
        Directory.CreateDirectory(nonempty);
        string keep = Path.Combine(nonempty, "keep.txt");
        File.WriteAllText(keep, "preserve");
        Expect<IOException>(() => PgInline.Open(nonempty, runtime));
        Require(File.ReadAllText(keep) == "preserve", "Bootstrap modified an unrelated nonempty directory.");
        Directory.Delete(nonempty, recursive: true);

        string incompatible = data + "-incompatible";
        Directory.CreateDirectory(incompatible);
        string version = Path.Combine(incompatible, "PG_VERSION");
        File.WriteAllText(version, "16\n");
        Expect<InvalidDataException>(() => PgInline.Open(incompatible, runtime));
        Require(File.ReadAllText(version) == "16\n", "Bootstrap modified an incompatible cluster.");
        Directory.Delete(incompatible, recursive: true);

        string link = data + "-symlink";
        Directory.CreateSymbolicLink(link, data + "-missing-target");
        try { Expect<IOException>(() => PgInline.Open(link, runtime)); }
        finally { File.Delete(link); }
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
