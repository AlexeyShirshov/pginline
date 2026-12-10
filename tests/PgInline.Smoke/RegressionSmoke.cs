using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace PgInline.Smoke;

internal static class RegressionSmoke
{
    internal static void VersionGates(PgInline db)
    {
        if (db.Scalar<int>("SELECT current_setting('server_version_num')::integer") != 170005)
            throw new InvalidOperationException("Review the feature gates before upgrading the embedded PostgreSQL version.");
        // Representative later-version syntax/functions must NOT be advertised
        // on the pinned 17.5 engine. These probes test actual SQLSTATE values.
        Missing("42883", "SELECT pg_catalog.array_sort(ARRAY[2,1])");
        Missing("42883", "SELECT pg_catalog.uuidv7()");
        Missing("42883", "SELECT pg_catalog.casefold('a')");
        Missing("42601", "SELECT last_value(1) IGNORE NULLS OVER ()");
        if (db.Scalar<int>("SELECT 42") != 42)
            throw new InvalidOperationException("Version-gated error poisoned the session.");
        Console.WriteLine("PASS: pg17-version-gates");

        void Missing(string state, string sql)
        {
            try { db.Query(sql); }
            catch (PgSqlException ex) when (ex.SqlState == state) { return; }
            throw new InvalidOperationException($"Expected SQLSTATE {state} for unsupported SQL: {sql}");
        }
    }

    // Public API benchmark, no fake native implementation and no performance
    // claim. GC.GetTotalAllocatedBytes includes work on the managed dispatcher.
    // These measurements include thread handoff, protocol and native execution;
    // only managed allocations are counted, not PostgreSQL malloc/palloc.
    internal static void Measure(PgInline db, string mode)
    {
        const int iterations = 300;
        var parameter = PgParameter.Int32(42);
        using var prepared = db.Prepare("SELECT $1::integer + 1", PgType.Int32);

        Run("simple-select", iterations, () => Check(db.Query("SELECT 43").Get<int>(0, 0), 43));
        Run("parse-bind-execute", iterations, () => Check(db.Query("SELECT $1::integer + 1", parameter).Get<int>(0, 0), 43));
        Run("prepared-rebind", iterations, () => Check(prepared.Scalar<int>(parameter), 43));
        Run("buffered-100-rows", 100, () =>
        {
            var result = db.Query("SELECT i FROM generate_series(1,100) i");
            int sum = 0;
            for (int i = 0; i < result.Rows.Count; ++i) sum += result.Get<int>(i, 0);
            Check(sum, 5050);
        });
        Run("streamed-100-rows", 100, () =>
        {
            using var reader = db.OpenReader("SELECT i FROM generate_series(1,100) i");
            int sum = 0;
            while (reader.Read()) sum += reader.Get<int>(0);
            if (reader.NextResult()) throw new InvalidOperationException("Unexpected extra result set.");
            Check(sum, 5050);
        });
        Console.WriteLine("PASS: performance-baseline");

        void Run(string name, int count, Action operation)
        {
            for (int i = 0; i < 20; ++i) operation();
            // Report three independent warmed samples rather than selecting
            // the fastest. No forced collections inside the measurement.
            for (int sample = 1; sample <= 3; ++sample)
            {
                long before = GC.GetTotalAllocatedBytes(precise: true);
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; ++i) operation();
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
                Console.WriteLine(FormattableString.Invariant(
                    $"BENCH {PgInlineRuntime.RuntimeIdentifier} {mode} {name} sample={sample} iterations={count} ns/op={elapsed * 1_000_000 / count:F2} managed-bytes/op={(double)bytes / count:F2}"));
            }
        }
        static void Check(int actual, int expected)
        {
            if (actual != expected) throw new InvalidOperationException("Benchmark returned an incorrect result.");
        }
    }

    internal static void ReferenceParity(string data, string sqlFile)
    {
        // A fresh process must execute only the installed package, in the
        // explicitly requested runtime mode, not a development build.
        if (Directory.Exists(data) || File.Exists(data) ||
            Environment.GetEnvironmentVariable("PGINLINE_NATIVE_PATH") is not null ||
            Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH") is not null ||
            Environment.GetEnvironmentVariable("PGINLINE_EXPERIMENTAL_WINDOWS") is not null)
            throw new InvalidOperationException("Reference parity requires a fresh installed-package fixture.");
        bool aot = !RuntimeFeature.IsDynamicCodeSupported && !RuntimeFeature.IsDynamicCodeCompiled;
        string expectedAot = Environment.GetEnvironmentVariable("PGINLINE_EXPECT_AOT") ?? "";
        string rid = PgInlineRuntime.RuntimeIdentifier;
        if (expectedAot != (aot ? "1" : "0") ||
            rid != Environment.GetEnvironmentVariable("PGINLINE_EXPECT_RID") ||
            PgInlineRuntime.AbiVersion != 8)
            throw new InvalidOperationException("Unexpected reference parity runtime mode/RID/ABI.");
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.WriteLine("PARITY_RID=" + rid);
        Console.WriteLine("PARITY_MODE=" + (aot ? "native-aot" : "jit"));
        using (var db = PgInline.Open(data))
        {
            if (db.Scalar<int>("SELECT pg_backend_pid()") != Environment.ProcessId)
                throw new InvalidOperationException("Reference parity host did not execute PostgreSQL in-process.");
            // Fixture convention: one complete SQL statement per noncomment line.
            // Every returned row is one JSON array with a stable case identifier.
            // Never split arbitrary SQL by semicolons.
            foreach (string line in File.ReadLines(sqlFile))
            {
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("--", StringComparison.Ordinal))
                    continue;
                var result = db.Query(line);
                foreach (var row in result.Rows)
                {
                    if (row.Length != 1 || row[0] is not string value)
                        throw new InvalidDataException("Differential fixture must return one non-null JSON column.");
                    using var document = JsonDocument.Parse(value);
                    if (document.RootElement.ValueKind != JsonValueKind.Array)
                        throw new InvalidDataException("Differential fixture must return a JSON array.");
                    Console.WriteLine("PARITY " + value);
                }
            }
        }
        if (File.Exists(Path.Combine(data, "postmaster.pid")))
            throw new InvalidOperationException("Reference parity did not close its cluster.");
        Console.WriteLine("PASS: embedded-reference-fixture");
    }
}
