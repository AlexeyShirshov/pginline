using System.Globalization;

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
        if (!OperatingSystem.IsMacOS() || args.Length != 3 ||
            args[0] is not ("write" or "read"))
            throw new ArgumentException("Usage: PgInline.MacOSSmoke write|read data-directory runtime-directory");

        string mode = args[0];
        string data = Path.GetFullPath(args[1]);
        string runtime = Path.GetFullPath(args[2]);
        if (PgInlineRuntime.RuntimeIdentifier is not ("osx-arm64" or "osx-x64"))
            throw new InvalidOperationException("The managed runtime did not detect a supported native macOS RID.");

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
                Console.WriteLine("PASS: macos-managed-jit-same-pid");

                if (mode == "write")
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
                Console.WriteLine("PASS: macos-managed-jit-sql-plpgsql");

                // Reuse exactly the existing provider COPY/vector regression,
                // including managed codecs, arrays and real index plans.
                global::PgInline.Smoke.CopyVectorSmoke.RunAsync(db, mode == "write").GetAwaiter().GetResult();
                Console.WriteLine("PASS: macos-managed-static-pgvector");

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
                    Console.WriteLine("PASS: macos-managed-jit-server-statement-timeout");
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
                    Console.WriteLine("PASS: macos-managed-jit-command-cancellation");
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
                Console.WriteLine("PASS: macos-managed-jit-host-isolation");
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
            Console.WriteLine(mode == "write"
                ? "PASS: macos-managed-jit-in-process-bootstrap"
                : "PASS: macos-managed-jit-persisted-reopen");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PGUSER", previousUser);
            File.Delete(sentinel);
        }
    }

    private static void VerifyBootstrapRejections(string data, string runtime)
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
