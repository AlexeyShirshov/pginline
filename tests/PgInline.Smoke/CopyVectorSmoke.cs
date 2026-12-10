using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PgInline.Smoke;

internal static class CopyVectorSmoke
{
    internal static async Task RunAsync(PgInline db, bool writing)
    {
        await CopyAsync(db);
        await VectorAsync(db, writing);
    }

    internal static async Task CopyAsync(PgInline db)
    {
        db.Execute("""
            CREATE TEMP TABLE copy_probe(id int PRIMARY KEY, label text, flag bool, small int2,
                big int8, f4 float4, f8 float8, amount numeric, guid uuid, data bytea,
                d date, ts timestamp, iv interval, doc jsonb)
            """);
        uint[] types = [23, 25, 16, 21, 20, 700, 701, 1700, 2950, 17, 1082, 1114, 1186, 3802];
        Guid uuid = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        DateOnly date = new(1969, 7, 20);
        DateTime timestamp = new(2025, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
        var interval = new PgInterval(-14, 3, -1234567);
        using var json = JsonDocument.Parse("""{"message":"Привет"}""");
        var rows = new PgParameter[][]
        {
            [PgParameter.Int32(1), PgParameter.Text("Привет 🌍, \"quoted\""), PgParameter.Boolean(true),
                PgParameter.Int16(short.MinValue), PgParameter.Int64(long.MaxValue), PgParameter.Float32(1.25f),
                PgParameter.Float64(-0.125), PgParameter.Numeric(-12345.006700m), PgParameter.Uuid(uuid),
                PgParameter.Bytea([0,255,92]), PgParameter.Date(date), PgParameter.Timestamp(timestamp),
                PgParameter.Interval(interval), PgParameter.Jsonb(json.RootElement)],
            [PgParameter.Int32(2), PgParameter.Text(null), PgParameter.Boolean(null), PgParameter.Int16(null),
                PgParameter.Int64(null), PgParameter.Float32(null), PgParameter.Float64(null), PgParameter.Numeric(0.0000000000000000000000000001m),
                PgParameter.Uuid(null), PgParameter.Bytea([]), PgParameter.Date(null), PgParameter.Timestamp(null),
                PgParameter.Interval(null), PgParameter.Jsonb(null)]
        };
        var first = await db.CopyBinaryAsync("COPY copy_probe FROM STDIN (FORMAT binary)", types, rows);
        Require(first.Rows == 2 && first.ColumnCount == types.Length && first.Format == PgFormat.Binary && first.BytesTransferred > 19,
            "Binary COPY completion metadata failed.");
        var r = db.Query("SELECT * FROM copy_probe ORDER BY id");
        Require(r.Rows.Count == 2 && r.Get<string>(0, 1) == "Привет 🌍, \"quoted\"" && r.Get<bool>(0, 2) &&
            r.Get<short>(0, 3) == short.MinValue && r.Get<long>(0, 4) == long.MaxValue && r.Get<float>(0, 5) == 1.25f &&
            r.Get<double>(0, 6) == -0.125 && r.Get<decimal>(0, 7) == -12345.006700m &&
            r.Get<Guid>(0, 8) == uuid && r.Get<byte[]>(0, 9).SequenceEqual(new byte[] { 0, 255, 92 }) &&
            r.Get<DateOnly>(0, 10) == date && r.Get<DateTime>(0, 11) == timestamp && r.Get<PgInterval>(0, 12) == interval &&
            r.Get<JsonElement>(0, 13).GetProperty("message").GetString() == "Привет", "Binary scalar COPY round-trip failed.");
        Require(r.IsNull(1, 1) && r.IsNull(1, 2) && r.Get<decimal>(1, 7) == 0.0000000000000000000000000001m &&
            r.Get<byte[]>(1, 9).Length == 0 && r.IsNull(1, 13), "Binary NULL/empty/decimal scale failed.");

        db.Execute("CREATE TEMP TABLE copy_clone (LIKE copy_probe INCLUDING ALL)");
        using (var raw = new MemoryStream())
        {
            var output = await db.CopyToAsync("COPY (SELECT * FROM copy_probe ORDER BY id) TO STDOUT (FORMAT binary)", raw);
            Require(output.Rows == 2 && output.Format == PgFormat.Binary && output.BytesTransferred == raw.Length,
                "Binary COPY TO metadata failed.");
            raw.Position = 0;
            var input = await db.CopyFromAsync("COPY copy_clone FROM STDIN (FORMAT binary)", raw);
            Require(input.Rows == 2 && db.Scalar<long>("SELECT count(*) FROM (SELECT * FROM copy_clone EXCEPT SELECT * FROM copy_probe) x") == 0,
                "Raw binary COPY transfer failed.");
        }
        Console.WriteLine("PASS: binary-copy-scalar");

        db.Execute("CREATE TEMP TABLE bulk_probe (id int PRIMARY KEY, payload text)");
        var payload = PgParameter.Text(new string('x', 1024));
        var progress = new ProgressProbe();
        var bulk = await db.CopyBinaryAsync("COPY bulk_probe FROM STDIN (FORMAT binary)", new uint[] { 23, 25 },
            Enumerable.Range(1, 20000).Select(i => new[] { PgParameter.Int32(i), payload }), progress: progress);
        Require(bulk.Rows == 20000 && bulk.BytesTransferred > 16L * 1024 * 1024 && progress.Bytes == bulk.BytesTransferred &&
            db.Scalar<long>("SELECT count(*) FROM bulk_probe") == 20000, "Large bounded binary import failed.");
        using (var sink = new CountingStream())
        {
            var large = await db.CopyToAsync("COPY bulk_probe TO STDOUT", sink);
            Require(large.Rows == 20000 && large.BytesTransferred == sink.Bytes && sink.Bytes > 16L * 1024 * 1024,
                "Large streamed COPY TO failed.");
        }
        Console.WriteLine("PASS: copy-large-stream");

        db.Execute("CREATE TEMP TABLE csv_probe(id int PRIMARY KEY, label text)");
        using (var csv = new MemoryStream(Encoding.UTF8.GetBytes("id,label\n1,\"a,b\"\n2,\\N\n3,\"\"\n4,\"Привет \"\"quote\"\"\"\n")))
        {
            var input = await db.CopyFromAsync("COPY csv_probe FROM STDIN (FORMAT csv, HEADER MATCH, NULL '\\N')", csv);
            Require(input.Rows == 4 && input.Format == PgFormat.Text, "CSV import with header failed.");
        }
        var values = db.Query("SELECT * FROM csv_probe ORDER BY id");
        Require(values.Get<string>(0, 1) == "a,b" && values.IsNull(1, 1) && values.Get<string>(2, 1) == "" &&
            values.Get<string>(3, 1) == "Привет \"quote\"", "CSV quoting/nulls failed.");
        using (var csv = new MemoryStream())
        {
            var output = await db.CopyToAsync("COPY (SELECT * FROM csv_probe ORDER BY id) TO STDOUT (FORMAT csv, HEADER true, NULL '\\N')", csv);
            string text = Encoding.UTF8.GetString(csv.ToArray());
            Require(output.Rows == 4 && text.StartsWith("id,label\n", StringComparison.Ordinal) && text.Contains("\"a,b\"", StringComparison.Ordinal) &&
                text.Contains("2,\\N\n", StringComparison.Ordinal), "CSV export failed.");
        }
        using (var ignored = new MemoryStream(Encoding.UTF8.GetBytes("5\tok\nbad\tignored\n6\tok\n")))
        {
            var input = await db.CopyFromAsync("COPY csv_probe FROM STDIN (ON_ERROR ignore)", ignored);
            Require(input.Rows == 2 && db.Scalar<long>("SELECT count(*) FROM csv_probe") == 6, "PostgreSQL 17 ON_ERROR ignore failed.");
        }
        Console.WriteLine("PASS: copy-text-csv");

        // The native guard validates direction and exact target OIDs before
        // asking the application to enumerate binary rows.
        await ExpectSqlAsync("42804", () => db.CopyBinaryAsync("COPY csv_probe FROM STDIN (FORMAT binary)",
            new uint[] { 20, 25 }, MustNotRead()));
        await ExpectSqlAsync("42804", () => db.CopyBinaryAsync("COPY csv_probe FROM STDIN (FORMAT csv)",
            new uint[] { 23, 25 }, MustNotRead()));
        await ExpectSqlAsync("0A000", () => db.CopyToAsync("COPY csv_probe FROM STDIN", Stream.Null));
        await ExpectSqlAsync("0A000", () => db.CopyToAsync("DELETE FROM csv_probe; COPY csv_probe TO STDOUT", Stream.Null));
        await ExpectSqlAsync("0A000", () => db.QueryAsync("COPY csv_probe TO STDOUT", CancellationToken.None));
        Require(db.Scalar<long>("SELECT count(*) FROM csv_probe") == 6, "Invalid COPY executed unrelated SQL.");
        await ExpectSqlAsync("23505", () => db.CopyBinaryAsync("COPY csv_probe FROM STDIN (FORMAT binary)",
            new uint[] { 23, 25 }, new PgParameter[][] {
                [PgParameter.Int32(7),PgParameter.Text("first")],
                [PgParameter.Int32(1),PgParameter.Text("duplicate")]
            }));
        Require(db.Scalar<long>("SELECT count(*) FROM csv_probe WHERE id=7") == 0, "Failed binary COPY partially committed.");
        await ExpectAsync<InvalidOperationException>(() => db.CopyBinaryAsync("COPY csv_probe FROM STDIN (FORMAT binary)",
            new uint[] { 23, 25 }, BrokenRows()));
        Require(db.Scalar<long>("SELECT count(*) FROM csv_probe WHERE id=8") == 0, "Source enumeration failure committed data.");
        await using (var tx = await db.BeginTransactionAsync())
        {
            await tx.SavepointAsync("before_copy");
            await ExpectSqlAsync("23505", () => tx.CopyBinaryAsync("COPY csv_probe FROM STDIN (FORMAT binary)",
                new uint[] { 23, 25 }, new PgParameter[][] { [PgParameter.Int32(1), PgParameter.Text("duplicate")] }));
            Require(tx.State == PgTransactionState.Failed, "Failed COPY did not expose aborted transaction.");
            await tx.RollbackToAsync("before_copy");
            await tx.CopyBinaryAsync("COPY csv_probe FROM STDIN (FORMAT binary)", new uint[] { 23, 25 },
                new PgParameter[][] { [PgParameter.Int32(9), PgParameter.Text("rolled back")] });
            await tx.RollbackAsync();
        }
        Require(db.Scalar<long>("SELECT count(*) FROM csv_probe WHERE id=9") == 0, "Transaction rollback lost COPY semantics.");
        using (var cancel = new CancellationTokenSource())
        {
            var operation = db.CopyToAsync("COPY (SELECT i, pg_sleep(0.01) FROM generate_series(1,10000) i) TO STDOUT",
                Stream.Null, new PgCommandOptions(cancel.Token));
            cancel.CancelAfter(200);
            await ExpectAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(8)));
        }
        // A cancelled queued COPY must never enter or consume the source.
        using (var queuedSource = new MemoryStream(Encoding.UTF8.GetBytes("10\tqueued\n")))
        using (var cancel = new CancellationTokenSource())
        {
            var blocker = db.QueryAsync("SELECT pg_sleep(0.3)", CancellationToken.None);
            var queued = db.CopyFromAsync("COPY csv_probe FROM STDIN", queuedSource, new PgCommandOptions(cancel.Token));
            cancel.Cancel();
            await ExpectAsync<OperationCanceledException>(() => queued);
            await blocker;
            Require(queuedSource.Position == 0 && db.Scalar<long>("SELECT count(*) FROM csv_probe WHERE id=10") == 0,
                "Queued cancelled COPY consumed its source or executed SQL.");
        }
        using (var blocked = new CancelableSource())
        using (var cancel = new CancellationTokenSource())
        {
            var operation = db.CopyFromAsync("COPY csv_probe FROM STDIN", blocked, new PgCommandOptions(cancel.Token));
            await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await ExpectAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(8)));
        }
        using (var broken = new BrokenSink())
            await ExpectAsync<IOException>(() => db.CopyToAsync("COPY bulk_probe TO STDOUT", broken).WaitAsync(TimeSpan.FromSeconds(8)));
        Require(db.TransactionState == PgTransactionState.Idle && db.Scalar<int>("SELECT 42") == 42,
            "COPY cancellation/I/O failure did not recover.");
        Console.WriteLine("PASS: copy-error-cancel");
    }

    private static IEnumerable<PgParameter[]> MustNotRead()
    {
        // This method is an iterator: the exception occurs on first MoveNext.
        yield return ThrowRow();
        static PgParameter[] ThrowRow() => throw new InvalidOperationException("COPY consumed input before native type validation.");
    }

    private static IEnumerable<PgParameter[]> BrokenRows()
    {
        yield return [PgParameter.Int32(8), PgParameter.Text("first")];
        throw new InvalidOperationException("Application source failed.");
    }

    private static async Task VectorAsync(PgInline db, bool writing)
    {
        Console.WriteLine("VECTOR_STAGE: extension-discovery");
        var extensions = await db.GetExtensionsAsync();
        var available = extensions.Single(x => x.Name == "vector");
        Require(available.DefaultVersion == "0.8.2" && available.Reviewed, "Reviewed vector extension unavailable.");
        if (writing)
        {
            Require(available.InstalledVersion is null, "Seed must not preinstall pgvector.");
            Console.WriteLine("VECTOR_STAGE: create-extension");
            db.Execute("CREATE EXTENSION vector");
            Console.WriteLine("VECTOR_STAGE: create-table");
            db.Execute("CREATE TABLE vector_m6(id int PRIMARY KEY, embedding vector(3))");
        }
        Require(db.GetExtensions().Single(x => x.Name == "vector").InstalledVersion == "0.8.2",
            "pgvector installed version not detected.");
        Console.WriteLine("VECTOR_STAGE: catalog-types");
        var type = db.GetTypeInfo("vector");
        var vector = PgCodecs.Vector(type);
        var half = PgCodecs.HalfVector(db.GetTypeInfo("halfvec"));
        var sparse = PgCodecs.SparseVector(db.GetTypeInfo("sparsevec"));
        var bit = PgCodecs.BitVector(db.GetTypeInfo("bit"));
        var sparseValue = new PgSparseVector(7, new int[] { 0, 6 }, new float[] { 1.5f, -2f });
        var halfValue = new Half[] { (Half)1.25f, (Half)(-2), (Half)0.03125f };
        Console.WriteLine("VECTOR_STAGE: binary-vector-bind");
        var r = db.Query("SELECT $1,$2,$3,$4",
            vector.Bind([1.25f, -2f, 3f]), half.Bind(halfValue), sparse.Bind(sparseValue), bit.Bind("001011001"));
        Require(r.Get(0, 0, vector).SequenceEqual(new float[] { 1.25f, -2f, 3f }) &&
            r.Get(0, 1, half).SequenceEqual(halfValue) &&
            r.Get(0, 2, sparse).Dimension == 7 && r.Get(0, 2, sparse).Indices.SequenceEqual(sparseValue.Indices) &&
            r.Get(0, 2, sparse).Values.SequenceEqual(sparseValue.Values) &&
            r.Get(0, 3, bit) == "001011001", "Binary vector/halfvec/sparsevec/bit codec failed.");
        Require(db.Query("SELECT $1", sparse.Bind(new PgSparseVector(3, Array.Empty<int>(), Array.Empty<float>()))).Get(0, 0, sparse).NonzeroCount == 0,
            "Empty sparse vector failed.");
        Expect<ArgumentException>(() => vector.Bind([float.NaN]));
        Expect<ArgumentException>(() => half.Bind([Half.PositiveInfinity]));
        Expect<ArgumentException>(() => new PgSparseVector(3, new int[] { 1, 1 }, new float[] { 1, 2 }));
        Expect<FormatException>(() => bit.Bind("012"));
        Console.WriteLine("VECTOR_STAGE: arrays");
        var vecArray = PgCodecs.Array(db.GetTypeInfo(type.ArrayOid), vector);
        var vectors = db.Query("SELECT $1", vecArray.Bind(PgArray<float[]>.Vector(new float[] { 1, 2, 3 }, PgValue<float[]>.Null, new float[] { 4, 5, 6 }))).Get(0, 0, vecArray);
        Require(vectors.GetValue(1).Value.SequenceEqual(new float[] { 1, 2, 3 }) && !vectors.GetValue(2).HasValue &&
            vectors.GetValue(3).Value.SequenceEqual(new float[] { 4, 5, 6 }), "Vector array failed.");
        var halfArray = PgCodecs.Array(db.GetTypeInfo(db.GetTypeInfo("halfvec").ArrayOid), half);
        Require(db.Query("SELECT $1", halfArray.Bind(PgArray<Half[]>.Vector(halfValue))).Get(0, 0, halfArray).GetValue(1).Value.SequenceEqual(halfValue),
            "Halfvec array failed.");
        var sparseArray = PgCodecs.Array(db.GetTypeInfo(db.GetTypeInfo("sparsevec").ArrayOid), sparse);
        Require(db.Query("SELECT $1", sparseArray.Bind(PgArray<PgSparseVector>.Vector(sparseValue))).Get(0, 0, sparseArray).GetValue(1).Value.Dimension == 7,
            "Sparsevec array failed.");
        var bitArray = PgCodecs.Array(db.GetTypeInfo(db.GetTypeInfo("bit").ArrayOid), bit);
        Require(db.Query("SELECT $1", bitArray.Bind(PgArray<string>.Vector("001", "110"))).Get(0, 0, bitArray).GetValue(1).Value == "001",
            "Bit array failed.");
        Console.WriteLine("VECTOR_STAGE: distance");
        Require(db.Query("SELECT $1 <-> $2, $3 <-> $4, $5 <-> $6, $7 <~> $8",
            vector.Bind([1f, 2f, 3f]), vector.Bind([1f, 2f, 4f]),
            half.Bind([(Half)1, (Half)2]), half.Bind([(Half)1, (Half)3]),
            sparse.Bind(new PgSparseVector(3, [0], [1f])), sparse.Bind(new PgSparseVector(3, [0], [2f])),
            bit.Bind("001"), bit.Bind("011")).Rows[0].All(v => double.Parse(v!, CultureInfo.InvariantCulture) == 1.0),
            "Native vector distance operators failed.");
        Console.WriteLine("PASS: vector-codecs-distance");

        if (writing)
        {
            var rows = Enumerable.Range(0, 201).Select(i => new[]
            {
                PgParameter.Int32(i),
                vector.Bind(i == 0 ? new float[]{0,1,0} : new float[]{i,1,1})
            });
            Console.WriteLine("VECTOR_STAGE: binary-copy");
            var copied = await db.CopyBinaryAsync("COPY vector_m6 FROM STDIN (FORMAT binary)", new uint[] { 23, type.Oid }, rows);
            Require(copied.Rows == 201, "Bulk vector COPY failed.");
            Console.WriteLine("VECTOR_STAGE: create-hnsw");
            db.Execute("CREATE INDEX vector_m6_hnsw ON vector_m6 USING hnsw(embedding vector_l2_ops)");
            Console.WriteLine("VECTOR_STAGE: create-ivfflat");
            db.Execute("CREATE INDEX vector_m6_ivf ON vector_m6 USING ivfflat(embedding vector_cosine_ops) WITH (lists=4)");
            db.Execute("ANALYZE vector_m6");
        }
        Require(db.Scalar<long>("SELECT count(*) FROM vector_m6") == 201, "Persisted vector rows were lost.");
        Console.WriteLine("VECTOR_STAGE: index-plans");
        db.Execute("SET enable_seqscan=off");
        try
        {
            var needle = vector.Bind([0f, 1f, 0f]);
            foreach (var (op, index) in new[] { ("<->", "vector_m6_hnsw"), ("<=>", "vector_m6_ivf") })
            {
                string query = $"SELECT id FROM vector_m6 ORDER BY embedding {op} $1 LIMIT 1";
                var plan = db.Query("EXPLAIN (COSTS OFF) " + query, needle);
                Require(plan.Rows.Any(row => row[0]?.Contains(index, StringComparison.Ordinal) == true), $"Planner did not use {index}.");
                Require(db.Query(query, needle).Get<int>(0, 0) == 0, $"Native nearest-neighbor search failed for {index}.");
            }
        }
        finally { db.Execute("RESET enable_seqscan"); }
        Console.WriteLine("PASS: vector-hnsw-ivfflat-persistence");
        Console.WriteLine("PASS: extension-discovery");
    }

    private sealed class ProgressProbe : IProgress<long>
    {
        public long Bytes { get; private set; }
        public void Report(long value) { if (value < Bytes) throw new InvalidOperationException("Nonmonotonic progress."); Bytes = value; }
    }

    private class CountingStream : Stream
    {
        public long Bytes { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Bytes += count;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); Bytes += buffer.Length; return ValueTask.CompletedTask; }
    }

    private sealed class BrokenSink : CountingStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("Destination failed."));
    }

    private sealed class CancelableSource : Stream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private static async Task ExpectSqlAsync(string state, Func<Task> action)
    {
        try { await action(); }
        catch (PgSqlException ex)
        {
            Require(ex.SqlState == state, $"Expected SQLSTATE {state}, got {ex.SqlState}: {ex.Message}");
            return;
        }
        throw new InvalidOperationException($"Expected SQLSTATE {state}.");
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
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
