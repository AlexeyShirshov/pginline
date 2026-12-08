using System.Globalization;

namespace PgInline.Smoke;

internal static class ParameterSmoke
{
    internal static void Run(PgInline db)
    {
        db.Execute("CREATE TEMP TABLE pginline_bind_probe (id int PRIMARY KEY, label text, amount numeric)");
        const string payload = "Привет 🌍'); DROP TABLE pginline_bind_probe; --";
        var inserted = db.Query("INSERT INTO pginline_bind_probe VALUES ($1, $2, $3) RETURNING id, label, amount",
            PgParameter.Int32(7), PgParameter.Text(payload), PgParameter.Numeric(12.345m));
        Require(inserted.AffectedRows == 1 && inserted.CommandTag == "INSERT 0 1" &&
            inserted.Get<int>(0, 0) == 7 && inserted.Get<string>(0, 1) == payload &&
            inserted.Get<decimal>(0, 2) == 12.345m, "Parameterized INSERT RETURNING failed.");
        Require(inserted.Fields[0].TypeOid == (uint)PgType.Int32 && inserted.Fields[0].Name == "id" &&
            inserted.Fields[0].TableOid != 0 && inserted.Fields[0].AttributeNumber == 1 &&
            inserted.Fields[0].TypeSize == 4 && inserted.Fields[0].Format == PgFormat.Text,
            "Incorrect PostgreSQL RowDescription metadata.");
        var selected = db.Query("SELECT id, label FROM pginline_bind_probe WHERE id = $1 OR id = $1",
            PgParameter.Int32(7));
        Require(selected.Rows.Count == 1 && selected.Get<string>(0, 1) == payload, "Repeated placeholder or UTF-8 bind failed.");
        Require(db.Scalar<int>("SELECT $1::int + 1", PgParameter.Inferred("41")) == 42, "Native OID inference failed.");
        var nulls = db.Query("SELECT $1, $2::text, $3", PgParameter.Int32(null), PgParameter.Inferred(null), PgParameter.Text(""));
        Require(nulls.IsNull(0, 0) && nulls.GetNullable<int>(0, 0) is null && nulls.IsNull(0, 1) &&
            !nulls.IsNull(0, 2) && nulls.Get<string>(0, 2) == "", "NULL and empty text were conflated.");
        Require(db.ExecuteNonQuery("UPDATE pginline_bind_probe SET label=$1 WHERE id=$2",
            PgParameter.Text("updated"), PgParameter.Int32(7)) == 1, "UPDATE row count missing.");
        Require(db.ExecuteNonQuery("DELETE FROM pginline_bind_probe WHERE id=$1", PgParameter.Int32(999)) == 0,
            "Zero affected-row count missing.");
        var empty = db.Query("SELECT id FROM pginline_bind_probe WHERE id=$1", PgParameter.Int32(999));
        Require(empty.Rows.Count == 0 && empty.Fields.Count == 1 && empty.Fields[0].TypeOid == 23,
            "Empty parameterized result lost metadata.");
        Expect<InvalidCastException>(() => inserted.Get<long>(0, 0));
        Expect<InvalidOperationException>(() => nulls.Get<int>(0, 0));
        Console.WriteLine("PASS: typed-buffered-results");

        SqlError("42601", () => db.Query("SELEC $1", PgParameter.Int32(1)));
        Require(db.Scalar<int>("SELECT $1", PgParameter.Int32(41)) == 41, "Parse/Sync recovery failed.");
        SqlError("08P01", () => db.Query("SELECT $1::int + $2::int", PgParameter.Int32(1)));
        Require(db.Scalar<int>("SELECT $1", PgParameter.Int32(42)) == 42, "Bind/Sync recovery failed.");
        SqlError("22P02", () => db.Query("SELECT $1", PgParameter.FromText(PgType.Int32, "not-an-int")));
        SqlError("23505", () => db.Execute("INSERT INTO pginline_bind_probe VALUES ($1, $2, $3)",
            PgParameter.Int32(7), PgParameter.Text("duplicate"), PgParameter.Numeric(null)));
        Require(db.Scalar<long>("SELECT count(*) FROM pginline_bind_probe") == 1, "Execution/Sync recovery failed.");
        Expect<ArgumentException>(() => PgParameter.Text("NUL\0text"));
        Expect<ArgumentException>(() => db.Query("SELECT \0", PgParameter.Int32(1)));
        Console.WriteLine("PASS: extended-bind");

        long before = db.Scalar<long>("SELECT count(*) FROM pg_prepared_statements WHERE NOT from_sql");
        SqlError("42601", () => db.Prepare("SELEC 1"));
        Require(db.Scalar<long>("SELECT count(*) FROM pg_prepared_statements WHERE NOT from_sql") == before,
            "Failed prepare leaked a statement.");
        var prepared = db.Prepare("SELECT amount FROM pginline_bind_probe WHERE id=$1");
        Require(prepared.ParameterTypeOids.SequenceEqual(new uint[] { 23 }), "Describe did not return inferred parameter OID.");
        Require(db.Scalar<long>("SELECT count(*) FROM pg_prepared_statements WHERE NOT from_sql") == before + 1,
            "No native prepared statement was registered.");
        Require(prepared.Scalar<decimal>(PgParameter.Int32(7)) == 12.345m &&
            prepared.Query(PgParameter.Int32(999)).Rows.Count == 0 &&
            prepared.Query(PgParameter.Int32(null)).Rows.Count == 0, "Prepared rebind failed.");
        Require(db.Scalar<long>("SELECT COALESCE(sum(generic_plans+custom_plans),0)::bigint FROM pg_prepared_statements WHERE NOT from_sql") >= 3,
            "PostgreSQL did not account for prepared executions.");
        Expect<ArgumentException>(() => prepared.Query());
        Expect<ArgumentException>(() => prepared.Query(PgParameter.Text("7")));
        db.Execute("ALTER TABLE pginline_bind_probe ADD COLUMN additional int");
        Require(prepared.Scalar<decimal>(PgParameter.Int32(7)) == 12.345m, "Native schema invalidation/replanning failed.");
        db.Execute("ALTER TABLE pginline_bind_probe ALTER COLUMN amount TYPE text USING amount::text");
        SqlError("0A000", () => prepared.Query(PgParameter.Int32(7)));
        prepared.Dispose();
        prepared.Dispose();
        Expect<ObjectDisposedException>(() => prepared.Query(PgParameter.Int32(7)));
        Require(db.Scalar<long>("SELECT count(*) FROM pg_prepared_statements WHERE NOT from_sql") == before,
            "Native statement was not released.");
        using (var replacement = db.Prepare("SELECT amount FROM pginline_bind_probe WHERE id=$1", PgType.Int32))
            Require(replacement.Scalar<string>(PgParameter.Int32(7)) == "12.345", "Reprepare after schema change failed.");
        using (var write = db.Prepare("INSERT INTO pginline_bind_probe(id,label,amount) VALUES($1,$2,$3)",
                   PgType.Int32, PgType.Text, PgType.Text))
        {
            Require(write.Execute(PgParameter.Int32(8), PgParameter.Text("eight"), PgParameter.Text("1")) == 1,
                "Prepared DML count failed.");
            SqlError("23505", () => write.Execute(PgParameter.Int32(8), PgParameter.Text("duplicate"), PgParameter.Text("1")));
            Require(write.Execute(PgParameter.Int32(9), PgParameter.Text("nine"), PgParameter.Text("2")) == 1,
                "Prepared statement was unusable after recoverable execution error.");
        }
        Require(db.Scalar<long>("SELECT count(*) FROM pg_prepared_statements WHERE NOT from_sql") == before,
            "Prepared statements leaked after errors.");
        Console.WriteLine("PASS: prepared-reuse");
        Console.WriteLine("PASS: prepared-invalidation");

        db.Execute("BEGIN");
        SqlError("22012", () => db.Query("SELECT 1/$1", PgParameter.Int32(0)));
        SqlError("25P02", () => db.Query("SELECT $1", PgParameter.Int32(1)));
        db.Execute("ROLLBACK");
        Require(db.Scalar<int>("SELECT $1", PgParameter.Int32(1)) == 1, "Transaction rollback after extended error failed.");
        Console.WriteLine("PASS: extended-transaction-recovery");

        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            ScalarCodecs(db);
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }
        db.Execute("DROP TABLE pginline_bind_probe");
    }

    private static void ScalarCodecs(PgInline db)
    {
        byte[] bytes = [0, 255, 16, 92, 0];
        var owned = PgParameter.Bytea(bytes);
        bytes[0] = 9;
        var guid = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var date = new DateOnly(1969, 7, 20);
        var time = new TimeOnly(13, 14, 15).Add(TimeSpan.FromTicks(1234560));
        var timestamp = new DateTime(1965, 6, 1, 23, 58, 59, DateTimeKind.Unspecified).AddTicks(1234560);
        var instant = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.FromMinutes(330)).AddTicks(6543210);
        var zonedTime = new PgTimeTz(time, TimeSpan.FromMinutes(-330));
        var interval = new PgInterval(-14, 3, -3_600_000_123);
        var tid = new PgTid(123, 7);
        var r = db.Query("SELECT $1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20,$21,$22",
            PgParameter.Boolean(true), PgParameter.Int16(short.MinValue), PgParameter.Int32(int.MinValue),
            PgParameter.Int64(long.MinValue), PgParameter.Float32(1.25f), PgParameter.Float64(-0.123456789012345),
            PgParameter.Numeric(decimal.MaxValue), PgParameter.Text("Żółć Привет 😀"), owned,
            PgParameter.Uuid(guid), PgParameter.Date(date), PgParameter.Time(time),
            PgParameter.Timestamp(timestamp), PgParameter.TimestampTz(instant), PgParameter.TimeTz(zonedTime),
            PgParameter.Interval(interval), PgParameter.Oid(uint.MaxValue), PgParameter.Xid(123u),
            PgParameter.Xid8(1234567890123ul), PgParameter.Tid(tid), PgParameter.Bytea([]), PgParameter.Bytea(null));
        Require(r.Get<bool>(0, 0) && r.Get<short>(0, 1) == short.MinValue &&
            r.Get<int>(0, 2) == int.MinValue && r.Get<long>(0, 3) == long.MinValue, "Integral scalar round trip failed.");
        Require(r.Get<float>(0, 4) == 1.25f && r.Get<double>(0, 5) == -0.123456789012345 &&
            r.Get<decimal>(0, 6) == decimal.MaxValue, "Floating point/numeric round trip failed.");
        Require(r.Get<string>(0, 7) == "Żółć Привет 😀" &&
            r.Get<byte[]>(0, 8).SequenceEqual(new byte[] { 0, 255, 16, 92, 0 }) &&
            r.Get<Guid>(0, 9) == guid, "Text/bytea/UUID round trip failed.");
        Require(r.Get<DateOnly>(0, 10) == date && r.Get<TimeOnly>(0, 11) == time &&
            r.Get<DateTime>(0, 12) == timestamp && r.Get<DateTime>(0, 12).Kind == DateTimeKind.Unspecified &&
            r.Get<DateTimeOffset>(0, 13) == instant && r.Get<PgTimeTz>(0, 14) == zonedTime &&
            r.Get<PgInterval>(0, 15) == interval, "Temporal round trip failed.");
        Require(r.Get<uint>(0, 16) == uint.MaxValue && r.Get<uint>(0, 17) == 123 &&
            r.Get<ulong>(0, 18) == 1234567890123ul && r.Get<PgTid>(0, 19) == tid &&
            r.Get<byte[]>(0, 20).Length == 0 && r.IsNull(0, 21), "OID/TID/bytea round trip failed.");
        Require(db.Scalar<decimal>("SELECT $1", PgParameter.Numeric(0.0000000000000000000000000001m))
            == 0.0000000000000000000000000001m, "Minimum decimal scale was lost.");
        Require(double.IsNaN(db.Scalar<double>("SELECT $1", PgParameter.Float64(double.NaN))) &&
            float.IsPositiveInfinity(db.Scalar<float>("SELECT $1", PgParameter.Float32(float.PositiveInfinity))),
            "IEEE special values failed.");
        var wide = db.Query("SELECT 0.123456789012345678901234567891::numeric");
        Expect<OverflowException>(() => wide.Get<decimal>(0, 0));
        Require(wide.GetText(0, 0) == "0.123456789012345678901234567891", "Exact numeric text was lost.");
        Expect<ArgumentException>(() => PgParameter.Timestamp(DateTime.UtcNow));
        Expect<ArgumentException>(() => PgParameter.Time(new TimeOnly(1)));
        var unknown = db.Query("SELECT point(1,2)");
        Require(unknown.GetText(0, 0) == "(1,2)", "Unknown type raw text was lost.");
        Expect<NotSupportedException>(() => unknown.Get<string>(0, 0));
        Console.WriteLine("PASS: scalar-codecs");
    }

    private static void SqlError(string state, Action action)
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
