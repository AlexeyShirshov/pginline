using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PgInline.Smoke;

internal sealed record CodecPayload(int Id, string Label);

[JsonSerializable(typeof(CodecPayload))]
internal partial class CodecJsonContext : JsonSerializerContext { }

internal static class BatchAndTypeSmoke
{
    private enum Mood { Calm, Curious }
    private readonly record struct Identifier(int Value);

    internal static async Task RunAsync(PgInline db)
    {
        db.Execute("CREATE TEMP TABLE milestone5_anchor(id int)");
        await TypesAsync(db);
        await BatchesAsync(db);
        Procedures(db);
    }

    private static async Task TypesAsync(PgInline db)
    {
        var intArrayType = await db.GetTypeInfoAsync("pg_catalog.int4[]");
        Require(intArrayType.Kind == PgTypeKind.Array && intArrayType.ElementOid == (uint)PgType.Int32 &&
            (await db.GetTypeInfoAsync(intArrayType.Oid)).Name == intArrayType.Name &&
            db.GetTypeInfo("integer").ArrayOid == intArrayType.Oid, "Array catalog discovery failed.");
        Expect<KeyNotFoundException>(() => db.GetTypeInfo("pg_temp.missing_013579"));

        db.Execute("CREATE TYPE pg_temp.codec_mood AS ENUM ('calm', 'curious, \"quoted\"')");
        var moodType = db.GetTypeInfo("pg_temp.codec_mood");
        Require(moodType.Kind == PgTypeKind.Enum && moodType.ArrayOid != 0 &&
            db.GetEnumLabels(moodType).SequenceEqual(new[] { "calm", "curious, \"quoted\"" }), "Enum catalog discovery failed.");
        var mood = PgCodecs.Enum(moodType,
            static (Mood value) => value == Mood.Calm ? "calm" : "curious, \"quoted\"",
            static text => text switch
            {
                "calm" => Mood.Calm,
                "curious, \"quoted\"" => Mood.Curious,
                _ => throw new FormatException("Unexpected mood label.")
            });
        Require(db.Query("SELECT $1", mood.Bind(Mood.Curious)).Get(0, 0, mood) == Mood.Curious, "Enum codec failed.");
        var moods = PgCodecs.Array(db.GetTypeInfo(moodType.ArrayOid), mood);
        var moodValues = db.Query("SELECT $1", moods.Bind(PgArray<Mood>.Vector(Mood.Calm, PgValue<Mood>.Null, Mood.Curious)))
            .Get(0, 0, moods);
        Require(moodValues.GetValue(1).Value == Mood.Calm && !moodValues.GetValue(2).HasValue &&
            moodValues.GetValue(3).Value == Mood.Curious, "Enum array codec failed.");
        db.Execute("ALTER TYPE pg_temp.codec_mood ADD VALUE 'new'");
        Require(db.GetEnumLabels(moodType).Count == 3, "Enum catalog reads incorrectly cached DDL.");

        db.Execute("CREATE DOMAIN pg_temp.codec_positive AS int CHECK (VALUE > 0)");
        var domain = db.GetTypeInfo("pg_temp.codec_positive");
        Require(domain.Kind == PgTypeKind.Domain && domain.BaseTypeOid == (uint)PgType.Int32, "Domain discovery failed.");
        var positive = PgCodecs.Domain(domain, PgCodecs.Int32);
        Require(db.Query("SELECT $1::int", positive.Bind(7)).Get<int>(0, 0) == 7, "Domain bind failed.");
        ExpectSql("23514", () => db.Query("SELECT $1::int", positive.Bind(-1)));
        Require(db.Scalar<int>("SELECT 1") == 1, "Domain violation did not recover.");
        Console.WriteLine("PASS: catalog-codecs");

        var intArray = PgCodecs.Array(intArrayType, PgCodecs.Int32);
        var rectangular = new PgArray<int>(new PgArrayDimension[] { new(2, -2), new(2, 7) },
            new PgValue<int>[] { 1, PgValue<int>.Null, 3, 4 });
        var decoded = db.Query("SELECT $1", intArray.Bind(rectangular)).Get(0, 0, intArray);
        Require(decoded.Dimensions.SequenceEqual(rectangular.Dimensions) && decoded.GetValue(-2, 7).Value == 1 &&
            !decoded.GetValue(-2, 8).HasValue && decoded.GetValue(-1, 8).Value == 4, "Array dimensions/bounds/nulls were lost.");
        Require(db.Query("SELECT $1", intArray.Bind(PgArray<int>.Vector())).Get(0, 0, intArray).Rank == 0, "Empty array failed.");
        Require(!db.Query("SELECT $1", intArray.BindNull()).GetValue(0, 0, intArray).HasValue, "SQL NULL array conflated with empty.");
        Expect<FormatException>(() => intArray.Decode("{{1},{2,3}}"));
        Expect<FormatException>(() => intArray.Decode("[0:4]={1,2}"));
        Expect<FormatException>(() => intArray.Decode("{1,}"));
        Expect<ArgumentException>(() => new PgArray<int>(new PgArrayDimension[] { new(2) }, new PgValue<int>[] { 1 }));

        var texts = PgCodecs.Array(db.GetTypeInfo("text[]"), PgCodecs.Text);
        const string tricky = "Привет 🌍, {brace} \"quote\" \\ slash\n";
        var textValues = PgArray<string>.Vector("", "NULL", PgValue<string>.Null, tricky, "'); DROP TABLE milestone5_anchor; --");
        var textRoundtrip = db.Query("SELECT $1", texts.Bind(textValues)).Get(0, 0, texts);
        Require(textRoundtrip.GetValue(1).Value == "" && textRoundtrip.GetValue(2).Value == "NULL" &&
            !textRoundtrip.GetValue(3).HasValue && textRoundtrip.GetValue(4).Value == tricky &&
            textRoundtrip.GetValue(5).Value == textValues.GetValue(5).Value, "Array escaping or NULL semantics failed.");
        var byteArrays = PgCodecs.Array(db.GetTypeInfo("bytea[]"), PgCodecs.Bytea);
        byte[] binary = [0, 255, 34, 92];
        var bytes = db.Query("SELECT $1", byteArrays.Bind(PgArray<byte[]>.Vector(binary, Array.Empty<byte>(), PgValue<byte[]>.Null)))
            .Get(0, 0, byteArrays);
        Require(bytes.GetValue(1).Value.SequenceEqual(binary) && bytes.GetValue(2).Value.Length == 0 &&
            !bytes.GetValue(3).HasValue, "Nested bytea escaping failed.");
        var dates = PgCodecs.Array(db.GetTypeInfo("date[]"), PgCodecs.Date);
        var date = new DateOnly(1969, 7, 20);
        Require(db.Query("SELECT $1", dates.Bind(PgArray<DateOnly>.Vector(date))).Get(0, 0, dates).GetValue(1).Value == date,
            "Nested temporal codec failed.");

        var box = db.GetTypeInfo("box");
        var boxArray = db.GetTypeInfo(box.ArrayOid);
        Require(boxArray.Delimiter == ';', "Non-comma array delimiter not discovered.");
        var boxCodec = new PgCodec<string>(box.Oid, static value => value, static text => text);
        var boxes = PgCodecs.Array(boxArray, boxCodec);
        var nativeBoxes = db.Query("SELECT ARRAY[box(point(1,1),point(2,2)),box(point(3,3),point(4,4))]");
        var boxValues = nativeBoxes.Get(0, 0, boxes);
        Require(boxValues.Count == 2 && db.Query("SELECT $1", boxes.Bind(boxValues)).GetText(0, 0) == nativeBoxes.GetText(0, 0),
            "Non-comma-delimited array failed.");

        var rangeType = db.GetTypeInfo("int4range");
        var ranges = PgCodecs.Range(rangeType, PgCodecs.Int32);
        var canonical = db.Query("SELECT $1", ranges.Bind(new PgRange<int>(1, true, 4, true))).Get(0, 0, ranges);
        Require(canonical.Lower.Value == 1 && canonical.Upper.Value == 5 && canonical.LowerInclusive && !canonical.UpperInclusive,
            "PostgreSQL discrete range canonicalization was not preserved.");
        var unbounded = db.Query("SELECT $1", ranges.Bind(PgRange<int>.Unbounded)).Get(0, 0, ranges);
        Require(!unbounded.IsEmpty && !unbounded.Lower.HasValue && !unbounded.Upper.HasValue, "Unbounded range failed.");
        Require(db.Query("SELECT $1", ranges.Bind(PgRange<int>.Empty)).Get(0, 0, ranges).IsEmpty, "Empty range failed.");
        var multiType = db.GetTypeInfo(rangeType.MultirangeOid);
        Require(multiType.RangeOid == rangeType.Oid && multiType.RangeSubtypeOid == (uint)PgType.Int32, "Multirange catalog discovery failed.");
        var multiranges = PgCodecs.Multirange(multiType, PgCodecs.Int32);
        var multi = db.Query("SELECT $1", multiranges.Bind(new PgMultirange<int>(
            new(8, true, 10, false), new(3, true, 5, false), new(1, true, 3, false))))
            .Get(0, 0, multiranges);
        Require(multi.Ranges.Count == 2 && multi.Ranges[0].Lower.Value == 1 && multi.Ranges[0].Upper.Value == 5 &&
            multi.Ranges[1].Lower.Value == 8, "Native multirange merge/order failed.");
        Require(db.Query("SELECT $1", multiranges.Bind(new PgMultirange<int>())).Get(0, 0, multiranges).Ranges.Count == 0,
            "Empty multirange failed.");
        db.Execute("CREATE TYPE pg_temp.codec_text_range AS RANGE (subtype=text)");
        var stringRange = PgCodecs.Range(db.GetTypeInfo("pg_temp.codec_text_range"), PgCodecs.Text);
        const string lower = "a, \"quote\" \\ ) ]";
        var escapedRange = db.Query("SELECT $1", stringRange.Bind(new PgRange<string>(lower, true, "z", false))).Get(0, 0, stringRange);
        Require(escapedRange.Lower.Value == lower && escapedRange.Upper.Value == "z", "Quoted range bound failed.");
        var emptyStringBound = db.Query("SELECT $1", stringRange.Bind(new PgRange<string>("", true, "z", false))).Get(0, 0, stringRange);
        Require(emptyStringBound.Lower.HasValue && emptyStringBound.Lower.Value == "", "Empty finite bound confused with unbounded.");
        Console.WriteLine("PASS: complex-array-range");

        using var jsonDoc = JsonDocument.Parse("""{"id":7,"label":"Привет","items":[null,1]}""");
        using var jsonNullDoc = JsonDocument.Parse("null");
        var json = db.Query("SELECT $1,$2,$3,$4", PgParameter.Json(jsonDoc.RootElement), PgParameter.Jsonb(jsonDoc.RootElement),
            PgParameter.Jsonb(jsonNullDoc.RootElement), PgParameter.Jsonb(null));
        Require(json.Get<JsonElement>(0, 0).GetProperty("id").GetInt32() == 7 &&
            json.Get(0, 1, PgCodecs.Jsonb).GetProperty("label").GetString() == "Привет" &&
            json.Get<JsonElement>(0, 2).ValueKind == JsonValueKind.Null && json.IsNull(0, 3),
            "JSON and SQL NULL were conflated.");
        var payloadCodec = PgCodecs.JsonObject(CodecJsonContext.Default.CodecPayload);
        var payload = new CodecPayload(17, "nested json");
        Require(db.Query("SELECT $1", payloadCodec.Bind(payload)).Get(0, 0, payloadCodec) == payload, "Explicit JSON metadata codec failed.");

        db.Execute("CREATE TYPE pg_temp.codec_record AS (id integer, obsolete text, note text, tags text[], mood pg_temp.codec_mood)");
        db.Execute("ALTER TYPE pg_temp.codec_record DROP ATTRIBUTE obsolete");
        var recordType = db.GetTypeInfo("pg_temp.codec_record");
        var fields = await db.GetCompositeFieldsAsync(recordType);
        Require(fields.Count == 4 && fields[1].Name == "note" && fields[1].AttributeNumber == 3, "Dropped composite field was not omitted.");
        var records = PgCodecs.Composite(recordType, fields);
        var record = new PgComposite(fields, PgCodecs.Int32.Encode(42), tricky, texts.Encode(textValues), mood.Encode(Mood.Curious));
        var rec = db.Query("SELECT $1", records.Bind(record)).Get(0, 0, records);
        Require(rec.Get(0, PgCodecs.Int32) == 42 && rec.GetText(1) == tricky &&
            rec.Get(2, texts).GetValue(4).Value == tricky && rec.Get(3, mood) == Mood.Curious, "Nested composite round-trip failed.");
        var recordWithNull = new PgComposite(fields, "1", null, texts.Encode(PgArray<string>.Vector("")), null);
        var recNull = db.Query("SELECT $1", records.Bind(recordWithNull)).Get(0, 0, records);
        Require(recNull.IsNull(1) && recNull.IsNull(3) && recNull.Get(2, texts).GetValue(1).Value == "", "Composite NULL/empty lost.");
        var recordArray = PgCodecs.Array(db.GetTypeInfo(recordType.ArrayOid), records);
        var recs = db.Query("SELECT $1", recordArray.Bind(PgArray<PgComposite>.Vector(record, PgValue<PgComposite>.Null, recordWithNull)))
            .Get(0, 0, recordArray);
        Require(recs.GetValue(1).Value.GetText(1) == tricky && !recs.GetValue(2).HasValue &&
            recs.GetValue(3).Value.IsNull(1), "Array of composites failed.");
        var anonymous = PgCodecs.Record(new PgCompositeField[] { new(1, "id", 23, -1, false), new(2, "text", 25, -1, false) });
        var anon = db.Query("SELECT ROW(42, ''::text)").Get(0, 0, anonymous);
        Require(anon.Get(0, PgCodecs.Int32) == 42 && anon.GetText(1) == "", "Anonymous record decode failed.");
        Console.WriteLine("PASS: complex-json-composite");

        var custom = new PgCodec<Identifier>((uint)PgType.Int32,
            static v => v.Value.ToString(CultureInfo.InvariantCulture),
            static text => new Identifier(int.Parse(text, CultureInfo.InvariantCulture)),
            static value =>
            {
                byte[] data = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(data, value.Value);
                return data;
            });
        Require(custom.Bind(new(5)).Format == PgFormat.Binary &&
            db.Query("SELECT $1", custom.Bind(new(5))).Get(0, 0, custom) == new Identifier(5), "Custom binary-bind/text-read codec failed.");
        Expect<InvalidCastException>(() => db.Query("SELECT '5'::text").Get(0, 0, custom));
        await using (var stream = await db.OpenReaderAsync("SELECT $1", default(PgCommandOptions), records.Bind(record)))
        {
            Require(await stream.ReadAsync() && stream.Get(0, records).GetText(1) == tricky &&
                !await stream.ReadAsync() && !await stream.NextResultAsync(), "Complex streaming codec failed.");
        }
        Console.WriteLine("PASS: custom-codecs");
    }

    private static async Task BatchesAsync(PgInline db)
    {
        var first = await db.ExecuteBatchAsync(new PgBatchCommand[]
        {
            new("CREATE TEMP TABLE batch_probe(id int PRIMARY KEY, label text)"),
            new("INSERT INTO batch_probe VALUES($1,$2) RETURNING id,label", PgParameter.Int32(1), PgParameter.Text("a;'b")),
            new("UPDATE batch_probe SET label=$1 WHERE id=$2", PgParameter.Text("updated"), PgParameter.Int32(1)),
            new("SELECT id,label FROM batch_probe ORDER BY id"),
            new("DELETE FROM batch_probe WHERE id=$1", PgParameter.Int32(999))
        });
        Require(first.Results.Count == 5 && first.Results[0].CommandTag == "CREATE TABLE" &&
            first.Results[1].AffectedRows == 1 && first.Results[1].Get<string>(0, 1) == "a;'b" &&
            first.Results[2].AffectedRows == 1 && first.Results[3].Get<string>(0, 1) == "updated" &&
            first.Results[4].AffectedRows == 0 && db.TransactionState == PgTransactionState.Idle, "Ordered mixed batch failed.");
        var ordered = db.ExecuteBatchAsync(new PgBatchCommand[]
        {
            new("SELECT pg_sleep(0.1)"),
            new("INSERT INTO batch_probe VALUES(2,'ordered')")
        });
        Task<PgResult> after = db.QueryAsync("SELECT count(*) FROM batch_probe", CancellationToken.None);
        await ordered;
        Require((await after).Get<long>(0, 0) == 2, "A later FIFO request interleaved with the batch.");
        Console.WriteLine("PASS: ordered-batch");

        PgBatchCommand[] failing =
        [
            new("INSERT INTO batch_probe VALUES(3,'first')"),
            new("INSERT INTO batch_probe VALUES(1,'duplicate')"),
            new("INSERT INTO batch_probe VALUES(4,'must not run')")
        ];
        var atomicError = await BatchErrorAsync(() => db.ExecuteBatchAsync(failing));
        Require(atomicError.FailedIndex == 1 && atomicError.CompletedResults.Count == 1 &&
            atomicError.CompletedResults[0].AffectedRows == 1 && atomicError.Rollback == PgBatchRollback.RolledBack &&
            atomicError.InnerException is PgSqlException { SqlState: "23505" } &&
            db.Scalar<long>("SELECT count(*) FROM batch_probe WHERE id IN (3,4)") == 0, "Atomic rollback failed.");
        var sequentialError = await BatchErrorAsync(() => db.ExecuteBatchAsync(failing, PgBatchMode.Sequential));
        Require(sequentialError.FailedIndex == 1 && sequentialError.Rollback == PgBatchRollback.NotRequested &&
            db.Scalar<long>("SELECT count(*) FROM batch_probe WHERE id=3") == 1 &&
            db.Scalar<long>("SELECT count(*) FROM batch_probe WHERE id=4") == 0, "Sequential partial outcome failed.");
        await using (var tx = await db.BeginTransactionAsync())
        {
            tx.Execute("INSERT INTO batch_probe VALUES(5,'outer')");
            var nested = await BatchErrorAsync(() => tx.ExecuteBatchAsync(new PgBatchCommand[]
            {
                new("INSERT INTO batch_probe VALUES(6,'nested')"),
                new("INSERT INTO batch_probe VALUES(1,'duplicate')")
            }));
            Require(nested.Rollback == PgBatchRollback.RolledBack && tx.State == PgTransactionState.Active &&
                tx.Query("SELECT count(*) FROM batch_probe WHERE id=5").Get<long>(0, 0) == 1 &&
                tx.Query("SELECT count(*) FROM batch_probe WHERE id=6").Get<long>(0, 0) == 0,
                "Nested batch did not roll back to its savepoint.");
            await tx.CommitAsync();
        }
        Console.WriteLine("PASS: batch-rollback");

        var guard = await BatchErrorAsync(() => db.ExecuteBatchAsync(new PgBatchCommand[]
        {
            new("INSERT INTO batch_probe VALUES(7,'guard')"),
            new("/* nested comment /* COMMIT */ */ COMMIT")
        }));
        Require(guard.InnerException is PgSqlException { SqlState: "0A000" } && guard.Rollback == PgBatchRollback.RolledBack &&
            db.Scalar<long>("SELECT count(*) FROM batch_probe WHERE id=7") == 0, "Native batch guard allowed COMMIT.");
        var copy = await BatchErrorAsync(() => db.ExecuteBatchAsync(new PgBatchCommand[] { new("COPY batch_probe TO STDOUT") }));
        Require(copy.InnerException is PgSqlException { SqlState: "0A000" } && copy.Rollback == PgBatchRollback.RolledBack,
            "Native batch guard allowed COPY.");
        var multiple = await BatchErrorAsync(() => db.ExecuteBatchAsync(new PgBatchCommand[] { new("SELECT 1; SELECT 2") }));
        Require(multiple.InnerException is PgSqlException { SqlState: "42601" }, "Native Parse allowed multiple batch statements.");
        var timed = await BatchErrorAsync(() => db.ExecuteBatchAsync(new PgBatchCommand[]
        {
            new("INSERT INTO batch_probe VALUES(8,'cancel')"),
            new("SELECT pg_sleep(10)")
        }, options: new PgCommandOptions(Timeout: TimeSpan.FromMilliseconds(500))).WaitAsync(TimeSpan.FromSeconds(8)));
        Require(timed.InnerException is TimeoutException { InnerException: PgSqlException { SqlState: "57014" } } &&
            timed.Rollback == PgBatchRollback.RolledBack &&
            db.Scalar<long>("SELECT count(*) FROM batch_probe WHERE id=8") == 0, "Timed-out atomic batch was not rolled back.");
        Require(db.Scalar<int>("SELECT 42") == 42, "Batch failure poisoned a recoverable session.");
        Console.WriteLine("PASS: batch-guard-cancel");
    }

    private static void Procedures(PgInline db)
    {
        db.Execute("""
            CREATE PROCEDURE pg_temp.codec_proc(IN n integer, INOUT label text, OUT doubled integer)
            LANGUAGE plpgsql AS $$ BEGIN label := label || ':' || n::text; doubled := n*2; END; $$
            """);
        var output = db.Query("CALL pg_temp.codec_proc($1,$2,$3)", PgParameter.Int32(21),
            PgParameter.Text("Привет"), PgParameter.Null(PgType.Int32));
        Require(output.Columns.SequenceEqual(new[] { "label", "doubled" }) &&
            output.Get<string>(0, 0) == "Привет:21" && output.Get<int>(0, 1) == 42 && output.CommandTag == "CALL",
            "Native CALL OUT/INOUT result failed.");
        using (var prepared = db.Prepare("CALL pg_temp.codec_proc($1,$2,$3)", PgType.Int32, PgType.Text, PgType.Int32))
        {
            var next = prepared.Query(PgParameter.Int32(5), PgParameter.Text("again"), PgParameter.Null(PgType.Int32));
            Require(next.Get<string>(0, 0) == "again:5" && next.Get<int>(0, 1) == 10, "Prepared CALL failed.");
        }
        db.Execute("""
            CREATE FUNCTION pg_temp.codec_rows(n integer) RETURNS TABLE(id integer, label text)
            LANGUAGE SQL AS $$ SELECT i, 'row-' || i FROM generate_series(1,n) AS i $$
            """);
        var intArray = PgCodecs.Array(db.GetTypeInfo("integer[]"), PgCodecs.Int32);
        using var doc = JsonDocument.Parse("""[{"id":11,"label":"one"},{"id":12,"label":"two"}]""");
        var batch = db.ExecuteBatch(new PgBatchCommand[]
        {
            new("CALL pg_temp.codec_proc($1,$2,$3)", PgParameter.Int32(3), PgParameter.Text("batch"), PgParameter.Null(PgType.Int32)),
            new("SELECT * FROM pg_temp.codec_rows($1)", PgParameter.Int32(2)),
            new("SELECT sum(x)::bigint FROM unnest($1) AS x", intArray.Bind(PgArray<int>.Vector(1,2,3))),
            new("SELECT id,label FROM jsonb_to_recordset($1) AS x(id int,label text) ORDER BY id",
                PgParameter.Jsonb(doc.RootElement))
        });
        Require(batch.Results[0].Get<int>(0, 1) == 6 && batch.Results[1].Rows.Count == 2 &&
            batch.Results[1].Get<string>(1, 1) == "row-2" && batch.Results[2].Get<long>(0, 0) == 6 &&
            batch.Results[3].Get<int>(1, 0) == 12 && batch.Results[3].Get<string>(1, 1) == "two",
            "Procedure/function/array-JSON row source failed.");
        Console.WriteLine("PASS: procedure-results");
    }

    private static async Task<PgBatchException> BatchErrorAsync(Func<Task<PgBatchResult>> action)
    {
        try { await action(); }
        catch (PgBatchException ex) { return ex; }
        throw new InvalidOperationException("Expected a batch failure.");
    }

    private static void ExpectSql(string state, Action action)
    {
        try { action(); }
        catch (PgSqlException ex)
        {
            Require(ex.SqlState == state, $"Expected SQLSTATE {state}, got {ex.SqlState}: {ex.Message}");
            return;
        }
        throw new InvalidOperationException($"Expected SQLSTATE {state}.");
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
