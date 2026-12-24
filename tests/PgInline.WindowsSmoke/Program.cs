using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using PgInline.Smoke;

namespace PgInline.WindowsSmoke;

internal static partial class Program
{
    private static async Task Main(string[] args)
    {
        TraceHostMode("process-entry");
        Require(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64,
            "Expected actual Windows x64 runtime.");
        bool packaged = Environment.GetEnvironmentVariable("PGINLINE_EXPECT_PACKAGED") == "1";
        if (packaged)
            Require(Environment.GetEnvironmentVariable("PGINLINE_EXPERIMENTAL_WINDOWS") is null &&
                Environment.GetEnvironmentVariable("PGINLINE_NATIVE_PATH") is null &&
                Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH") is null,
                "Installed package must not use development overrides.");
        string runtime = Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH") ??
            Path.Combine(AppContext.BaseDirectory, "pginline-runtime", "win-x64");
        bool aot = !RuntimeFeature.IsDynamicCodeSupported && !RuntimeFeature.IsDynamicCodeCompiled;
        Require(aot == (Environment.GetEnvironmentVariable("PGINLINE_EXPECT_AOT") == "1"), "Wrong execution mode.");
        Console.WriteLine("EXECUTION_MODE=" + (aot ? "native-aot" : "jit"));
        Require(PgInlineRuntime.RuntimeIdentifier == "win-x64" && PgInlineRuntime.AbiVersion == 9, "Incorrect native ABI/RID.");
        if (args.Length == 3 && args[0] == "--reference-parity")
        {
            RegressionSmoke.ReferenceParity(args[1], args[2]);
            return;
        }
        Require(args.Length == 2 && args[0] is "write" or "write-empty" or "read" or "bad-startup" or "crash-write" or "crash-reopen", "Expected mode and data path.");
        string mode = args[0], data = Path.GetFullPath(args[1]);
        if (mode is "crash-write" or "crash-reopen")
        {
            await CrashRecoveryAsync(mode, data);
            return;
        }
        if (mode == "bad-startup")
        {
            try { using var bad = PgInline.Open(data); }
            catch (PgNativeException error) when (error.Status == 4)
            {
                Console.WriteLine("PASS: windows-dll-startup-error-contained");
                return;
            }
            throw new InvalidOperationException("Bad configuration did not produce a startup diagnostic.");
        }
        bool writing = mode != "read";
        if (writing)
        {
            string invalid = data + "-nonempty";
            Directory.CreateDirectory(invalid);
            File.WriteAllText(Path.Combine(invalid, "keep.txt"), "preserve");
            Expect<IOException>(() => PgInline.Open(invalid));
            Require(File.ReadAllText(Path.Combine(invalid, "keep.txt")) == "preserve", "Bootstrap modified unrelated files.");
            Directory.Delete(invalid, true);
            Require(mode == "write-empty" ? Directory.Exists(data) && !Directory.EnumerateFileSystemEntries(data).Any() :
                !Directory.Exists(data), "Unexpected fresh bootstrap fixture.");
        }

        string host = Directory.GetCurrentDirectory();
        const string sentinel = "managed-host-sentinel.txt";
        File.WriteAllText(sentinel, "H");
        using var held = new FileStream(sentinel, FileMode.Open, FileAccess.Read, FileShare.Read);
        Environment.SetEnvironmentVariable("PGUSER", "managed-host-user");
        uint errorMode = GetErrorMode();
        int observations = 0;
        using var monitorStop = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task monitor = Task.Factory.StartNew(() =>
        {
            ready.SetResult();
            while (!monitorStop.IsCancellationRequested)
            {
                Require(Directory.GetCurrentDirectory() == host && File.ReadAllText(sentinel) == "H",
                    "Native engine changed managed host cwd or relative I/O.");
                string? pguser = Environment.GetEnvironmentVariable("PGUSER");
                Require(pguser == "managed-host-user",
                    $"Native engine modified host environment (PGUSER='{pguser}').");
                uint modeNow = GetErrorMode();
                if (modeNow != errorMode)
                    Console.WriteLine($"HOSTMODE-TRACE phase=monitor-mismatch mode=0x{modeNow:x8} expected=0x{errorMode:x8} pid={Environment.ProcessId}");
                Require(modeNow == errorMode,
                    $"Native engine modified host error mode (mode=0x{modeNow:x}, expected=0x{errorMode:x}).");
                Interlocked.Increment(ref observations);
                Thread.Sleep(1);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await ready.Task;
        string identity;
        try
        {
            TraceHostMode("before-first-open");
            using var db = PgInline.Open(data);
            TraceHostMode("after-first-open");
            Require(db.Scalar<int>("SELECT pg_backend_pid()") == Environment.ProcessId, "Backend is not in the CLR process.");
            Require(db.Scalar<int>("SELECT current_setting('server_version_num')::int") == 170005, "Wrong PostgreSQL version.");
            identity = db.Scalar<string>("SELECT system_identifier::text FROM pg_control_system()");
            Require(File.Exists(Path.Combine(data, "PG_VERSION")) &&
                !File.Exists(Path.Combine(data, ".pginline-seed-copy")), "Incomplete bootstrap.");
            if (writing)
            {
                db.Execute("CREATE TABLE windows_durable(id int PRIMARY KEY)");
                db.Execute("INSERT INTO windows_durable VALUES($1)", PgParameter.Int32(42));
            }
            Require(db.Scalar<int>("SELECT id FROM windows_durable") == 42, "Persistence/parameter binding failed.");
            Require(db.Scalar<string>("SELECT current_user::text") == "postgres", "Wrong private engine user.");
            // A filesystem entry, not just Unicode SQL text: prove UTF-8
            // names round-trip through PostgreSQL's actual directory and
            // file primitives without process ANSI codepage substitution.
            const string unicodeFile = "данные-東京-🌍.txt";
            const string unicodeContent = "Привет 世界";
            File.WriteAllText(Path.Combine(data, unicodeFile), unicodeContent, new UTF8Encoding(false));
            Require(db.Scalar<string>("SELECT pg_read_file($1)", PgParameter.Text(unicodeFile)) == unicodeContent,
                "Unicode relative file read failed.");
            Require(db.Scalar<long>("SELECT count(*) FROM pg_ls_dir('.') AS x(name) WHERE name=$1",
                PgParameter.Text(unicodeFile)) == 1, "Unicode directory enumeration failed.");
            Require(db.Scalar<long>("SELECT (pg_stat_file($1)).size", PgParameter.Text(unicodeFile)) ==
                Encoding.UTF8.GetByteCount(unicodeContent), "Unicode file stat failed.");
            File.Delete(Path.Combine(data, unicodeFile));
            if (data.Any(c => c > 127) &&
                runtime.Any(c => c > 127))
                Console.WriteLine("PASS: windows-dll-unicode-paths");
            if (data.Length > 260 &&
                runtime.Length > 260)
                Console.WriteLine("PASS: windows-dll-long-paths");
            db.Execute("DO $$ BEGIN IF 1 <> 1 THEN RAISE EXCEPTION 'unexpected'; END IF; END $$");
            ParameterSmoke.Run(db);
            await BatchAndTypeSmoke.RunAsync(db);
            await LifecycleSmoke.RunAsync(db, writing);
            await CopyVectorSmoke.RunAsync(db, writing);
            // LOAD cannot use a real, unrelated system DLL as a PostgreSQL
            // extension. The restricted static loader must reject it before
            // attempting OS module loading, and leave the session usable.
            string systemModule = Path.Combine(Environment.SystemDirectory, "kernel32.dll").Replace('\\', '/');
            Require(File.Exists(systemModule), "Expected system DLL for restricted-loader test.");
            try
            {
                db.Execute("LOAD '" + systemModule.Replace("'", "''") + "'");
                throw new InvalidOperationException("Unreviewed extension unexpectedly loaded.");
            }
            catch (PgSqlException error)
            {
                Require(error.Message.Contains("reviewed static registry", StringComparison.Ordinal),
                    "Unreviewed library did not reach the restricted static loader: " + error.Message);
            }
            Require(db.Scalar<int>("SELECT 42") == 42, "Extension-load error poisoned the session.");
            Console.WriteLine("PASS: windows-dll-static-pgvector");
            Expect<InvalidOperationException>(() => PgInline.Open(data + "-second"));
            Require(!Directory.Exists(data + "-second"), "Second engine attempt changed filesystem.");
            Console.WriteLine("PASS: windows-dll-managed-regressions");
            TraceHostMode("after-managed-regressions");
        }
        finally
        {
            monitorStop.Cancel();
            await monitor;
        }
        Require(observations > 1 && held.ReadByte() == 'H', "Host file resource not usable after engine shutdown.");
        string? pguserAfter = Environment.GetEnvironmentVariable("PGUSER");
        uint modeAfter = GetErrorMode();
        TraceHostMode("after-disposal");
        Require(Directory.GetCurrentDirectory() == host && modeAfter == errorMode &&
            pguserAfter == "managed-host-user",
            $"Host state changed after disposal (PGUSER='{pguserAfter}', mode=0x{modeAfter:x}, expected mode=0x{errorMode:x}).");
        TraceHostMode("before-sequential-lifetimes");
        string sequential = data + "-sequential-" + mode;
        try
        {
            using (var reopened = PgInline.Open(sequential))
            {
                reopened.Execute("CREATE TABLE windows_sequential_reopen (id int)");
                reopened.Execute("INSERT INTO windows_sequential_reopen VALUES (7)");
                Require(reopened.Query("SELECT id FROM windows_sequential_reopen").Rows[0][0] == "7",
                    "Sequential second lifetime did not serve its own database.");
            }
        }
        finally
        {
            if (Directory.Exists(sequential)) Directory.Delete(sequential, true);
        }
        Console.WriteLine("PASS: windows-dll-sequential-lifetimes");
        TraceHostMode("after-sequential-lifetimes");
        // pr-102 corrective (n=2/3): a gated attempt on Windows must be
        // rejected at startup with no fallback to the default backend.
        // The gated lifetime can never become active here (the spawn
        // prototype is Linux-only and its stub fails closed), which is
        // also what makes the native gated-streaming stub unreachable
        // through public entries on Windows. This runs last: a failed
        // startup poisons the process lifetime by design.
        {
            TraceHostMode("before-gated-attempt");
            string gatedData = data + "-gated-attempt";
            Environment.SetEnvironmentVariable("PGINLINE_SPAWN_CHILD_PROTOTYPE", "1");
            try
            {
                try
                {
                    using var gated = PgInline.Open(gatedData);
                    throw new InvalidOperationException("Gated attempt unexpectedly opened an engine on Windows.");
                }
                catch (PgNativeException error)
                {
                    Require(error.Status == 4,
                        $"Windows gated attempt status={error.Status}, want STARTUP_FAILED(4): {error.Message}");
                    Require(error.Message.Contains("gated off on this platform", StringComparison.Ordinal),
                        "Windows gated attempt did not reach the platform stub: " + error.Message);
                    Require(error.Message.Contains("refusing to fall back", StringComparison.Ordinal),
                        "Windows gated attempt did not refuse fallback: " + error.Message);
                    Console.WriteLine($"PASS: windows-gated-attempt-rejected-no-fallback status={error.Status}");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("PGINLINE_SPAWN_CHILD_PROTOTYPE", null);
            }
        }
        TraceHostMode("after-gated-attempt");
        Console.WriteLine("SYSTEM_ID=" + identity);
        Console.WriteLine(writing ? "PASS: windows-dll-in-process-bootstrap" : "PASS: windows-dll-persisted-reopen");
        Console.WriteLine("PASS: windows-dll-managed-host-isolation");
        Console.WriteLine("PASS: windows-dll-shutdown");
    }

    // The parent test runner terminates ONLY its own disposable crash-write
    // host after this marker. Do not simulate a crash with Dispose or a
    // normal exit, and never claim power-loss durability from this test.
    private static async Task CrashRecoveryAsync(string mode, string data)
    {
        if (mode == "crash-write")
        {
            Require(!Directory.Exists(data), "Crash fixture must be new.");
            using var db = PgInline.Open(data);
            Require(db.Scalar<int>("SELECT pg_backend_pid()") == Environment.ProcessId, "Not in-process.");
            Require(db.Scalar<string>("SHOW fsync") == "on" &&
                db.Scalar<string>("SHOW synchronous_commit") == "on", "Durability disabled.");
            db.Execute("CREATE TABLE crash_probe(id int PRIMARY KEY, value text)");
            db.Execute("CHECKPOINT");
            string before = db.Scalar<string>("SELECT checkpoint_lsn::text FROM pg_control_checkpoint()");
            db.Execute("INSERT INTO crash_probe VALUES (1, 'committed after checkpoint')");
            db.Execute("BEGIN");
            db.Execute("INSERT INTO crash_probe VALUES (2, 'uncommitted')");
            Require(db.Scalar<long>("SELECT count(*) FROM crash_probe") == 2, "Uncommitted row not visible in transaction.");
            string after = db.Scalar<string>("SELECT checkpoint_lsn::text FROM pg_control_checkpoint()");
            Require(before == after, "Crash fixture unexpectedly checkpointed the committed row.");
            string identity = db.Scalar<string>("SELECT system_identifier::text FROM pg_control_system()");
            Console.WriteLine("CRASH_SYSTEM_ID=" + identity);
            Console.WriteLine("CRASH_HOST_PID=" + Environment.ProcessId);
            Console.WriteLine("CRASH_READY=committed-and-uncommitted");
            Console.Out.Flush();
            await Task.Delay(Timeout.InfiniteTimeSpan);
            throw new InvalidOperationException("Crash-write host was not terminated by its parent.");
        }
        else
        {
            Require(File.Exists(Path.Combine(data, "PG_VERSION")), "Recovery fixture not initialized.");
            using (var db = PgInline.Open(data))
            {
                Require(db.Scalar<int>("SELECT pg_backend_pid()") == Environment.ProcessId, "Recovery not in-process.");
                Require(db.Scalar<long>("SELECT count(*) FROM crash_probe") == 1 &&
                    db.Scalar<string>("SELECT value FROM crash_probe WHERE id=1") == "committed after checkpoint",
                    "WAL recovery lost committed data or retained uncommitted data.");
                Require(db.Scalar<long>("SELECT count(*) FROM crash_probe WHERE id=2") == 0, "Uncommitted row survived.");
                Console.WriteLine("CRASH_SYSTEM_ID=" + db.Scalar<string>("SELECT system_identifier::text FROM pg_control_system()"));
                db.Execute("INSERT INTO crash_probe VALUES (3, 'after recovery')");
                Require(db.Scalar<long>("SELECT count(*) FROM crash_probe") == 2, "Recovery did not restore usable session.");
                db.Execute("CHECKPOINT");
            }
            Console.WriteLine("PASS: windows-dll-crash-wal-recovery");
        }
    }

    // Diagnostic trace (issue #98 S2-fix n=2/3): read-only GetErrorMode
    // sampling for host-isolation attribution. Never sets/restores mode.
    private static void TraceHostMode(string phase)
    {
        Console.WriteLine($"HOSTMODE-TRACE phase={phase} mode=0x{GetErrorMode():x8} pid={Environment.ProcessId}");
        Console.Out.Flush();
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

    [LibraryImport("kernel32.dll")]
    private static partial uint GetErrorMode();
}
