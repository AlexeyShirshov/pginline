using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Xunit;

namespace PgInline.IntegrationTests;

/// <summary>
/// Issue #100, step S3-COV: source coverage for COPY FROM STDIN / COPY TO
/// STDOUT over the gated Linux child transport
/// (<c>PGINLINE_SPAWN_CHILD_PROTOTYPE=1</c>), on the real
/// <c>PgInline</c> default surface and on a real independently opened
/// <c>PgSession</c>, in sync and async modes, in text, CSV and raw binary
/// formats (S3-COV-M), plus separate refusal / server-error / source and
/// destination failure / cancellation-after-start scenarios (S3-COV-R).
///
/// This file is a coverage-source increment only. It does not by itself
/// prove any runtime outcome of I100-1..I100-8: only a live gated run
/// with child-backend attribution can do that, and that run is
/// deliberately not claimed here. Typed <c>CopyBinary</c> is never used
/// here: every binary transfer is a raw protocol binary stream through
/// <c>CopyFrom</c>/<c>CopyTo</c> (construction and parsing of the
/// PostgreSQL binary COPY format are in this file).
///
/// Backend binding (S3-COV-A), per route group, from the first candidate:
///
/// PgInline (default handle 0), sync and async, FROM and TO: each
/// scenario first opens a probe PgSession from the SAME Db and forces
/// its lazy native allocation with a query, holds that probe open
/// across the whole COPY operation, and queries it again afterwards
/// (AssertSameDbGatedLifetimeSync/Async). Managed session operations
/// reject a nonzero handle before any native call when the gate env is
/// off, and native gated allocation
/// (<c>gated_alloc_engine</c> in native/src/postgres_bridge.c) rejects
/// unless the native <c>spawn_lifetime</c> flag is set, which happens
/// only when the lifetime was opened gated. Native
/// <c>exchange_request</c> sends every writer (stream/COPY) request in
/// a spawn lifetime to <c>submit_gated_stream</c> and never to the
/// embedded submit path. So a Db opened embedded (gate off at Open)
/// and the env var set to "1" afterwards fails the probe before the
/// COPY runs; the COPY is never reached, so embedded-late-gate cannot
/// produce a PASS here. Sync wrappers in PgInline.Copy.cs delegate to
/// the async Submit methods, so sync and async COPY take the same
/// RunCopy/native route; the probe is still asserted per mode.
///
/// PgSession (nonzero pooled handle), sync and async, FROM and TO: the
/// session under test itself is opened and queried (backend pid
/// asserted) before the COPY and again after it. The binding is not
/// the pid: PgSession.CopyCoreAsync calls EnsureNativeAllocated
/// before the transport COPY, which allocates the pooled native
/// handle through gated allocation that succeeds only inside an
/// active spawn lifetime in this Db's lifetime. The transport then
/// routes COPY and its cancel strictly by that nonzero handle
/// (RunCopy SessionPrevalidated), and native submit_gated_stream
/// looks up the slot by handle and rejects unknown handles before
/// sending. An embedded lifetime therefore fails a PgSession scenario
/// at allocation, before any COPY.
///
/// Gate-env handling follows the existing gated tests
/// (PgSessionBaselineTimelineTests): when the gate is not exactly "1",
/// RequireGate reports the test skipped naming the scenario; a skip is
/// visibly NOT a pass for I100-1..I100-8 and no embedded test elsewhere
/// counts for these scenarios. Env/PID checks alone are ancillary;
/// the bindings above are what exclude an embedded PASS.
///
/// Pre-submission refusals (invalid statement, wrong direction,
/// file/PROGRAM) are asserted precisely by SQLSTATE 0A000 plus
/// source-not-read / destination-empty / table-unchanged facts; they
/// are never dressed up as executed native COPY transfers.
/// ValidateGatedCopy in PgInline.Copy.cs runs before the native COPY
/// call (before any source read) in a gated run.
///
/// Deliberately absent here (still unverified, live-only aspects):
/// every runtime outcome I100-1..I100-8, including bounded memory /
/// backpressure during a transfer (I100-3 memory aspect), live SQLSTATE
/// and transaction-state outcomes, live recovery after interruption,
/// and live child-backend attribution. See the S3 scenario map.
/// </summary>
[Collection("Engine")]
public sealed class GatedCopyCoverageTests(EngineFixture fixture) : EngineTestBase(fixture)
{
    private const string GateVariable = "PGINLINE_SPAWN_CHILD_PROTOTYPE";
    private const long SixteenMiB = 16_777_216;

    private static readonly (int Id, string? Label)[] TextBinaryRows =
    [
        (1, "one"),
        (2, null),
        (3, "three"),
    ];

    private static readonly (int Id, string? Label)[] CsvRows =
    [
        (1, "a,b"),
        (2, null),
        (3, "plain"),
    ];

    private const string SmallTextData = "1\tone\n2\t\\N\n3\tthree\n";
    private const string SmallCsvData = "id,label\n1,\"a,b\"\n2,\\N\n3,plain\n";

    private static readonly byte[] BinaryHeader =
    [
        (byte)'P', (byte)'G', (byte)'C', (byte)'O', (byte)'P', (byte)'Y', (byte)'\n',
        0xFF, 0x0D, 0x0A, 0x00,
        0, 0, 0, 0,
        0, 0, 0, 0,
    ];

    // One large TEXT operation: 20,000 rows, each line
    // "<id>\t<1024 payload bytes>\n" = strictly more than 16,777,216
    // counted payload bytes in that single COPY (asserted against the
    // operation result and, for TO, against the exact expected bytes).
    private const int LargeRowCount = 20_000;
    private const int LargePayloadBytes = 1024;
    private static readonly string LargePadding = new string('x', LargePayloadBytes - 8);
    private static readonly byte[] LargeTextBytes = BuildLargeTextBytes();

    private static string LargePayloadFor(int id) =>
        id.ToString("D8", CultureInfo.InvariantCulture) + LargePadding;

    private static string LargeLine(int id) =>
        id.ToString(CultureInfo.InvariantCulture) + "\t" + LargePayloadFor(id) + "\n";

    private static byte[] BuildLargeTextBytes()
    {
        using var stream = new MemoryStream();
        for (var id = 1; id <= LargeRowCount; id++)
        {
            var bytes = Encoding.UTF8.GetBytes(LargeLine(id));
            stream.Write(bytes, 0, bytes.Length);
        }

        return stream.ToArray();
    }

    private static void RequireGate(string scenario)
    {
        var gate = Environment.GetEnvironmentVariable(GateVariable);
        if (!string.Equals(gate, "1", StringComparison.Ordinal))
        {
            Assert.Skip(
                $"I100 gated COPY scenario '{scenario}' SKIPPED (not a pass for I100-1..I100-8): " +
                $"{GateVariable}=1 is required for the gated Linux child transport; " +
                "embedded COPY tests elsewhere do not satisfy this gated scenario.");
        }

        Assert.Equal("1", gate);
    }

    // Same-Db gated-lifetime probe for PgInline (default-handle) COPY.
    // The probe session must come from the SAME Db whose COPY is under
    // test and be held open across the whole COPY. Executing a query
    // forces lazy native allocation: managed code rejects nonzero
    // handles before any native call when the env gate is off, and
    // native gated_alloc_engine rejects allocation unless this
    // lifetime's spawn_lifetime flag is set (set only when the
    // lifetime was opened gated). While spawn_lifetime is active,
    // native exchange_request routes every writer request (including
    // default-handle COPY, whose managed sync wrappers delegate to the
    // same async RunCopy) to submit_gated_stream, never embedded.
    // The pid assert is ancillary; successful allocation + query on
    // this probe in this lifetime, before and after the COPY, is the
    // binding. An embedded lifetime fails here even if the env var
    // was set to "1" after Engine.Open.
    private static void AssertSameDbGatedLifetimeSync(PgSession probe, string when)
    {
        var probePid = probe.Query("SELECT pg_backend_pid()").Get<int>(0, 0);
        Assert.True(
            probePid > 0,
            $"same-Db gated-lifetime probe ({when}): probe backend pid must be positive, got {probePid}");
    }

    private static async Task AssertSameDbGatedLifetimeAsync(
        PgSession probe, CancellationToken token, string when)
    {
        var probePid = (await probe.QueryAsync("SELECT pg_backend_pid()", token)).Get<int>(0, 0);
        Assert.True(
            probePid > 0,
            $"same-Db gated-lifetime probe ({when}): probe backend pid must be positive, got {probePid}");
    }

    // Binding for PgSession COPY scenarios: the session under test
    // must itself allocate natively and answer before and after its
    // COPY. PgSession.CopyCoreAsync calls EnsureNativeAllocated before
    // the transport COPY; native allocation succeeds only inside an
    // active spawn lifetime (gated_alloc_engine), and the COPY then
    // routes strictly by this session's nonzero handle (unknown
    // handles reject before sending in native submit_gated_stream).
    // The pid value is ancillary; allocation success in this Db's
    // lifetime is the binding.
    private static void AssertSessionBindingSync(PgSession session, string when)
    {
        var sessionPid = session.Query("SELECT pg_backend_pid()").Get<int>(0, 0);
        Assert.True(
            sessionPid > 0,
            $"PgSession gated binding ({when}): session backend pid must be positive, got {sessionPid}");
    }

    private static async Task AssertSessionBindingAsync(
        PgSession session, CancellationToken token, string when)
    {
        var sessionPid = (await session.QueryAsync("SELECT pg_backend_pid()", token)).Get<int>(0, 0);
        Assert.True(
            sessionPid > 0,
            $"PgSession gated binding ({when}): session backend pid must be positive, got {sessionPid}");
    }

    private string CreateSmallTable()
    {
        var table = Fixture.NewTable("gcopy");
        Db.Execute($"CREATE TABLE {table} (id int, label text)");
        return table;
    }

    private void SeedTextBinaryRows(string table) =>
        Db.Execute($"INSERT INTO {table} VALUES (1, 'one'), (2, NULL), (3, 'three')");

    private void SeedCsvRows(string table) =>
        Db.Execute($"INSERT INTO {table} VALUES (1, 'a,b'), (2, NULL), (3, 'plain')");

    private string CreateLargeTable()
    {
        var table = Fixture.NewTable("gcopybig");
        Db.Execute($"CREATE TABLE {table} (id int, label text)");
        Db.Execute(
            $"INSERT INTO {table} SELECT i, lpad(i::text, 8, '0') || repeat('x', 1016) " +
            $"FROM generate_series(1, {LargeRowCount}) AS i");
        return table;
    }

    private static string TextFromSql(string table) =>
        $"COPY {table} FROM STDIN (FORMAT text)";

    private static string TextToSql(string table) =>
        $"COPY (SELECT id, label FROM {table} ORDER BY id) TO STDOUT (FORMAT text)";

    private static string CsvFromSql(string table) =>
        $"COPY {table} FROM STDIN (FORMAT csv, HEADER MATCH, NULL '\\N')";

    private static string CsvToSql(string table) =>
        $"COPY (SELECT id, label FROM {table} ORDER BY id) TO STDOUT (FORMAT csv, HEADER true, NULL '\\N')";

    private static string BinaryFromSql(string table) =>
        $"COPY {table} FROM STDIN (FORMAT binary)";

    private static string BinaryToSql(string table) =>
        $"COPY (SELECT id, label FROM {table} ORDER BY id) TO STDOUT (FORMAT binary)";

    private static void AssertCopyResult(
        PgCopyResult result, long expectedRows, PgFormat expectedFormat, long expectedBytes)
    {
        Assert.Equal(expectedRows, result.Rows);
        Assert.Equal(expectedFormat, result.Format);
        Assert.Equal(2, result.ColumnCount);
        Assert.Equal(expectedBytes, result.BytesTransferred);
        Assert.Equal($"COPY {expectedRows}", result.CommandTag);
    }

    private static void AssertIdLabelRows(
        PgResult result, IReadOnlyList<(int Id, string? Label)> expected)
    {
        Assert.Equal(expected.Count, result.Rows.Count);
        for (var row = 0; row < expected.Count; row++)
        {
            Assert.Equal(expected[row].Id, result.Get<int>(row, 0));
            if (expected[row].Label is null)
            {
                Assert.True(result.IsNull(row, 1), $"row {row} label must be SQL NULL");
            }
            else
            {
                Assert.False(result.IsNull(row, 1), $"row {row} label must not be SQL NULL");
                Assert.Equal(expected[row].Label, result.Get<string>(row, 1));
            }
        }
    }

    private static void WriteInt16BigEndian(Stream stream, short value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt32BigEndian(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    // PostgreSQL raw binary COPY stream (not typed CopyBinary): header,
    // then per row int16 field count and per field int32 length + bytes
    // (int32 network order for id, UTF-8 for label, -1 for NULL), then
    // the int16 -1 trailer.
    private static byte[] BuildBinaryCopy(IReadOnlyList<(int Id, string? Label)> rows)
    {
        using var stream = new MemoryStream();
        stream.Write(BinaryHeader, 0, BinaryHeader.Length);
        foreach (var (id, label) in rows)
        {
            WriteInt16BigEndian(stream, 2);
            WriteInt32BigEndian(stream, 4);
            WriteInt32BigEndian(stream, id);
            if (label is null)
            {
                WriteInt32BigEndian(stream, -1);
            }
            else
            {
                var bytes = Encoding.UTF8.GetBytes(label);
                WriteInt32BigEndian(stream, bytes.Length);
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        WriteInt16BigEndian(stream, -1);
        return stream.ToArray();
    }

    private static void AssertBinaryRows(
        byte[] bytes, IReadOnlyList<(int Id, string? Label)> expected)
    {
        Assert.Equal(BinaryHeader, bytes[..BinaryHeader.Length]);
        var pos = BinaryHeader.Length;
        foreach (var (expectedId, expectedLabel) in expected)
        {
            Assert.Equal(2, BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(pos, 2)));
            pos += 2;
            Assert.Equal(4, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(pos, 4)));
            pos += 4;
            Assert.Equal(expectedId, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(pos, 4)));
            pos += 4;
            var labelLength = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(pos, 4));
            pos += 4;
            if (expectedLabel is null)
            {
                Assert.Equal(-1, labelLength);
            }
            else
            {
                var labelBytes = Encoding.UTF8.GetBytes(expectedLabel);
                Assert.Equal(labelBytes.Length, labelLength);
                Assert.Equal(labelBytes, bytes.AsSpan(pos, labelLength).ToArray());
                pos += labelLength;
            }
        }

        Assert.Equal(-1, BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(pos, 2)));
        pos += 2;
        Assert.Equal(bytes.Length, pos);
    }

    private static void AssertLargeCopyResult(PgCopyResult result)
    {
        Assert.Equal(LargeRowCount, result.Rows);
        Assert.Equal(PgFormat.Text, result.Format);
        Assert.Equal(2, result.ColumnCount);
        Assert.Equal($"COPY {LargeRowCount}", result.CommandTag);
        Assert.Equal(LargeTextBytes.Length, result.BytesTransferred);
        Assert.True(
            result.BytesTransferred > SixteenMiB,
            $"single-operation transferred payload {result.BytesTransferred} bytes must strictly exceed {SixteenMiB}");
    }

    private static void AssertLargeReaderTotals(PgRowReader reader, int count, long sumId)
    {
        Assert.Equal(LargeRowCount, count);
        Assert.Equal(200_010_000L, sumId);
        Assert.Equal(2, reader.FieldCount);
    }

    private void VerifyLargeTablePgInlineSync(string table, CancellationToken token)
    {
        using var reader = Db.OpenReader(
            $"SELECT id, label FROM {table} ORDER BY id", new PgCommandOptions(token));
        var count = 0;
        long sumId = 0;
        while (reader.Read())
        {
            ++count;
            var id = reader.Get<int>(0);
            Assert.Equal(count, id);
            Assert.Equal(LargePayloadFor(id), reader.Get<string>(1));
            sumId += id;
        }

        AssertLargeReaderTotals(reader, count, sumId);
        Assert.False(reader.NextResult());
    }

    private async Task VerifyLargeTablePgInlineAsync(string table, CancellationToken token)
    {
        await using var reader = await Db.OpenReaderAsync(
            $"SELECT id, label FROM {table} ORDER BY id", token);
        var count = 0;
        long sumId = 0;
        while (await reader.ReadAsync(token))
        {
            ++count;
            var id = reader.Get<int>(0);
            Assert.Equal(count, id);
            Assert.Equal(LargePayloadFor(id), reader.Get<string>(1));
            sumId += id;
        }

        AssertLargeReaderTotals(reader, count, sumId);
        Assert.False(await reader.NextResultAsync(token));
    }

    private static void VerifyLargeTablePgSessionSync(PgSession session, string table, CancellationToken token)
    {
        using var reader = session.OpenReader(
            $"SELECT id, label FROM {table} ORDER BY id", new PgCommandOptions(token));
        var count = 0;
        long sumId = 0;
        while (reader.Read())
        {
            ++count;
            var id = reader.Get<int>(0);
            Assert.Equal(count, id);
            Assert.Equal(LargePayloadFor(id), reader.Get<string>(1));
            sumId += id;
        }

        AssertLargeReaderTotals(reader, count, sumId);
        Assert.False(reader.NextResult());
    }

    private static async Task VerifyLargeTablePgSessionAsync(
        PgSession session, string table, CancellationToken token)
    {
        await using var reader = await session.OpenReaderAsync(
            $"SELECT id, label FROM {table} ORDER BY id", token);
        var count = 0;
        long sumId = 0;
        while (await reader.ReadAsync(token))
        {
            ++count;
            var id = reader.Get<int>(0);
            Assert.Equal(count, id);
            Assert.Equal(LargePayloadFor(id), reader.Get<string>(1));
            sumId += id;
        }

        AssertLargeReaderTotals(reader, count, sumId);
        Assert.False(await reader.NextResultAsync(token));
    }

    // ------------------------------------------------------------------
    // S3-COV-M small successful matrix: PgInline surface.
    // ------------------------------------------------------------------

    [Fact]
    public void PgInlineSyncCopyFromText_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineSyncCopyFromText_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline sync COPY FROM text");

        var inputBytes = Encoding.UTF8.GetBytes(SmallTextData);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = Db.CopyFrom(TextFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Text, inputBytes.Length);
        AssertSameDbGatedLifetimeSync(probe, "after PgInline sync COPY FROM text");
        AssertIdLabelRows(Db.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
    }

    [Fact]
    public void PgInlineSyncCopyToText_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineSyncCopyToText_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedTextBinaryRows(table);
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline sync COPY TO text");

        using var destination = new MemoryStream();
        var result = Db.CopyTo(TextToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Text, destination.Length);
        Assert.Equal(SmallTextData, Encoding.UTF8.GetString(destination.ToArray()));
        AssertSameDbGatedLifetimeSync(probe, "after PgInline sync COPY TO text");
    }

    [Fact]
    public void PgInlineSyncCopyFromCsv_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineSyncCopyFromCsv_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline sync COPY FROM csv");

        var inputBytes = Encoding.UTF8.GetBytes(SmallCsvData);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = Db.CopyFrom(CsvFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Text, inputBytes.Length);
        AssertSameDbGatedLifetimeSync(probe, "after PgInline sync COPY FROM csv");
        AssertIdLabelRows(Db.Query($"SELECT id, label FROM {table} ORDER BY id"), CsvRows);
    }

    [Fact]
    public void PgInlineSyncCopyToCsv_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineSyncCopyToCsv_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedCsvRows(table);
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline sync COPY TO csv");

        using var destination = new MemoryStream();
        var result = Db.CopyTo(CsvToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Text, destination.Length);
        Assert.Equal(SmallCsvData, Encoding.UTF8.GetString(destination.ToArray()));
        AssertSameDbGatedLifetimeSync(probe, "after PgInline sync COPY TO csv");
    }

    [Fact]
    public void PgInlineSyncCopyFromRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineSyncCopyFromRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline sync COPY FROM raw binary");

        var inputBytes = BuildBinaryCopy(TextBinaryRows);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = Db.CopyFrom(BinaryFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Binary, inputBytes.Length);
        AssertSameDbGatedLifetimeSync(probe, "after PgInline sync COPY FROM raw binary");
        AssertIdLabelRows(Db.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
    }

    [Fact]
    public void PgInlineSyncCopyToRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineSyncCopyToRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedTextBinaryRows(table);
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline sync COPY TO raw binary");

        using var destination = new MemoryStream();
        var result = Db.CopyTo(BinaryToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Binary, destination.Length);
        AssertBinaryRows(destination.ToArray(), TextBinaryRows);
        AssertSameDbGatedLifetimeSync(probe, "after PgInline sync COPY TO raw binary");
    }

    // Valid PG 17 option spellings the gated guard must accept (the
    // embedded backend accepts all of them via the parsed CopyStmt):
    // WITH before the parenthesized list, and the legacy trailing
    // BINARY keyword without WITH. The pure shape parse (including
    // unquoted-identifier folding and the WITH BINARY spelling) is
    // covered without an engine by GatedCopyParseTests in
    // PgInline.Tests; these live facts prove the gated transport
    // reaches and completes the transfer for the WITH forms. The
    // mixed-case table spelling below is unquoted, so PostgreSQL
    // folds it to the stored lower-case name.
    [Fact]
    public void PgInlineSyncCopyBinaryWithUnquotedMixedCase_Gated_TransfersCorrectRows()
    {
        RequireGate(nameof(PgInlineSyncCopyBinaryWithUnquotedMixedCase_Gated_TransfersCorrectRows));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        var mixedTable = table.ToUpperInvariant();
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline sync COPY FROM raw binary WITH");

        var rows = TextBinaryRows.Select(row =>
            new[] { PgParameter.Int32(row.Id), PgParameter.Text(row.Label) });
        var result = Db.CopyBinary(
            $"COPY {mixedTable} (Id, Label) FROM STDIN WITH (FORMAT binary)",
            [(uint)PgType.Int32, (uint)PgType.Text], rows, new PgCommandOptions(timeout.Token));
        AssertCopyResult(result, 3, PgFormat.Binary, BuildBinaryCopy(TextBinaryRows).Length);
        AssertSameDbGatedLifetimeSync(probe, "after PgInline sync COPY FROM raw binary WITH");
        AssertIdLabelRows(Db.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
    }

    [Fact]
    public void PgInlineSyncCopyFromRawBinaryTrailingBinary_Gated_TransfersCorrectRows()
    {
        RequireGate(nameof(PgInlineSyncCopyFromRawBinaryTrailingBinary_Gated_TransfersCorrectRows));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline sync COPY FROM raw binary trailing BINARY");

        var inputBytes = BuildBinaryCopy(TextBinaryRows);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = Db.CopyFrom(
                $"COPY {table} FROM STDIN BINARY",
                source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Binary, inputBytes.Length);
        AssertSameDbGatedLifetimeSync(probe, "after PgInline sync COPY FROM raw binary trailing BINARY");
        AssertIdLabelRows(Db.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
    }

    [Fact]
    public async Task PgInlineAsyncCopyFromText_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineAsyncCopyFromText_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline async COPY FROM text");

        var inputBytes = Encoding.UTF8.GetBytes(SmallTextData);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = await Db.CopyFromAsync(TextFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Text, inputBytes.Length);
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline async COPY FROM text");
        AssertIdLabelRows(Db.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
    }

    [Fact]
    public async Task PgInlineAsyncCopyToText_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineAsyncCopyToText_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedTextBinaryRows(table);
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline async COPY TO text");

        using var destination = new MemoryStream();
        var result = await Db.CopyToAsync(TextToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Text, destination.Length);
        Assert.Equal(SmallTextData, Encoding.UTF8.GetString(destination.ToArray()));
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline async COPY TO text");
    }

    [Fact]
    public async Task PgInlineAsyncCopyFromCsv_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineAsyncCopyFromCsv_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline async COPY FROM csv");

        var inputBytes = Encoding.UTF8.GetBytes(SmallCsvData);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = await Db.CopyFromAsync(CsvFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Text, inputBytes.Length);
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline async COPY FROM csv");
        AssertIdLabelRows(Db.Query($"SELECT id, label FROM {table} ORDER BY id"), CsvRows);
    }

    [Fact]
    public async Task PgInlineAsyncCopyToCsv_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineAsyncCopyToCsv_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedCsvRows(table);
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline async COPY TO csv");

        using var destination = new MemoryStream();
        var result = await Db.CopyToAsync(CsvToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Text, destination.Length);
        Assert.Equal(SmallCsvData, Encoding.UTF8.GetString(destination.ToArray()));
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline async COPY TO csv");
    }

    [Fact]
    public async Task PgInlineAsyncCopyFromRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineAsyncCopyFromRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline async COPY FROM raw binary");

        var inputBytes = BuildBinaryCopy(TextBinaryRows);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = await Db.CopyFromAsync(BinaryFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Binary, inputBytes.Length);
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline async COPY FROM raw binary");
        AssertIdLabelRows(Db.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
    }

    [Fact]
    public async Task PgInlineAsyncCopyToRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgInlineAsyncCopyToRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedTextBinaryRows(table);
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline async COPY TO raw binary");

        using var destination = new MemoryStream();
        var result = await Db.CopyToAsync(BinaryToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Binary, destination.Length);
        AssertBinaryRows(destination.ToArray(), TextBinaryRows);
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline async COPY TO raw binary");
    }

    // ------------------------------------------------------------------
    // S3-COV-M small successful matrix: PgSession surface.
    // ------------------------------------------------------------------

    [Fact]
    public void PgSessionSyncCopyFromText_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionSyncCopyFromText_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        using var session = Db.OpenSession();
        AssertSessionBindingSync(session, "before PgSession sync COPY FROM text");

        var inputBytes = Encoding.UTF8.GetBytes(SmallTextData);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = session.CopyFrom(TextFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Text, inputBytes.Length);
        AssertSessionBindingSync(session, "after PgSession sync COPY FROM text");
        AssertIdLabelRows(session.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
    }

    [Fact]
    public void PgSessionSyncCopyToText_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionSyncCopyToText_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedTextBinaryRows(table);
        using var session = Db.OpenSession();
        AssertSessionBindingSync(session, "before PgSession sync COPY TO text");

        using var destination = new MemoryStream();
        var result = session.CopyTo(TextToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Text, destination.Length);
        Assert.Equal(SmallTextData, Encoding.UTF8.GetString(destination.ToArray()));
        AssertSessionBindingSync(session, "after PgSession sync COPY TO text");
    }

    [Fact]
    public void PgSessionSyncCopyFromCsv_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionSyncCopyFromCsv_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        using var session = Db.OpenSession();
        AssertSessionBindingSync(session, "before PgSession sync COPY FROM csv");

        var inputBytes = Encoding.UTF8.GetBytes(SmallCsvData);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = session.CopyFrom(CsvFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Text, inputBytes.Length);
        AssertSessionBindingSync(session, "after PgSession sync COPY FROM csv");
        AssertIdLabelRows(session.Query($"SELECT id, label FROM {table} ORDER BY id"), CsvRows);
    }

    [Fact]
    public void PgSessionSyncCopyToCsv_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionSyncCopyToCsv_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedCsvRows(table);
        using var session = Db.OpenSession();
        AssertSessionBindingSync(session, "before PgSession sync COPY TO csv");

        using var destination = new MemoryStream();
        var result = session.CopyTo(CsvToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Text, destination.Length);
        Assert.Equal(SmallCsvData, Encoding.UTF8.GetString(destination.ToArray()));
        AssertSessionBindingSync(session, "after PgSession sync COPY TO csv");
    }

    [Fact]
    public void PgSessionSyncCopyFromRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionSyncCopyFromRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        using var session = Db.OpenSession();
        AssertSessionBindingSync(session, "before PgSession sync COPY FROM raw binary");

        var inputBytes = BuildBinaryCopy(TextBinaryRows);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = session.CopyFrom(BinaryFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Binary, inputBytes.Length);
        AssertSessionBindingSync(session, "after PgSession sync COPY FROM raw binary");
        AssertIdLabelRows(session.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
    }

    [Fact]
    public void PgSessionSyncCopyToRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionSyncCopyToRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedTextBinaryRows(table);
        using var session = Db.OpenSession();
        AssertSessionBindingSync(session, "before PgSession sync COPY TO raw binary");

        using var destination = new MemoryStream();
        var result = session.CopyTo(BinaryToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Binary, destination.Length);
        AssertBinaryRows(destination.ToArray(), TextBinaryRows);
        AssertSessionBindingSync(session, "after PgSession sync COPY TO raw binary");
    }

    [Fact]
    public async Task PgSessionAsyncCopyFromText_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionAsyncCopyFromText_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession async COPY FROM text");

        var inputBytes = Encoding.UTF8.GetBytes(SmallTextData);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = await session.CopyFromAsync(TextFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Text, inputBytes.Length);
        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession async COPY FROM text");
        AssertIdLabelRows(session.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
    }

    [Fact]
    public async Task PgSessionAsyncCopyToText_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionAsyncCopyToText_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedTextBinaryRows(table);
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession async COPY TO text");

        using var destination = new MemoryStream();
        var result = await session.CopyToAsync(TextToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Text, destination.Length);
        Assert.Equal(SmallTextData, Encoding.UTF8.GetString(destination.ToArray()));
        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession async COPY TO text");
    }

    [Fact]
    public async Task PgSessionAsyncCopyFromCsv_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionAsyncCopyFromCsv_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession async COPY FROM csv");

        var inputBytes = Encoding.UTF8.GetBytes(SmallCsvData);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = await session.CopyFromAsync(CsvFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Text, inputBytes.Length);
        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession async COPY FROM csv");
        AssertIdLabelRows(session.Query($"SELECT id, label FROM {table} ORDER BY id"), CsvRows);
    }

    [Fact]
    public async Task PgSessionAsyncCopyToCsv_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionAsyncCopyToCsv_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedCsvRows(table);
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession async COPY TO csv");

        using var destination = new MemoryStream();
        var result = await session.CopyToAsync(CsvToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Text, destination.Length);
        Assert.Equal(SmallCsvData, Encoding.UTF8.GetString(destination.ToArray()));
        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession async COPY TO csv");
    }

    [Fact]
    public async Task PgSessionAsyncCopyFromRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionAsyncCopyFromRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession async COPY FROM raw binary");

        var inputBytes = BuildBinaryCopy(TextBinaryRows);
        PgCopyResult result;
        using (var source = new MemoryStream(inputBytes))
        {
            result = await session.CopyFromAsync(BinaryFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertCopyResult(result, 3, PgFormat.Binary, inputBytes.Length);
        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession async COPY FROM raw binary");
        AssertIdLabelRows(session.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
    }

    [Fact]
    public async Task PgSessionAsyncCopyToRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2()
    {
        RequireGate(nameof(PgSessionAsyncCopyToRawBinary_Gated_TransfersCorrectRows_I100_1_I100_2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedTextBinaryRows(table);
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession async COPY TO raw binary");

        using var destination = new MemoryStream();
        var result = await session.CopyToAsync(BinaryToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertCopyResult(result, 3, PgFormat.Binary, destination.Length);
        AssertBinaryRows(destination.ToArray(), TextBinaryRows);
        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession async COPY TO raw binary");
    }

    // ------------------------------------------------------------------
    // S3-COV-M large single operations: one per surface x mode x
    // direction (text format; counted payload asserted strictly
    // greater than 16,777,216 and equal to the exact expected bytes).
    // ------------------------------------------------------------------

    [Fact]
    public void PgInlineSyncCopyFromTextLarge_Gated_SingleOperationOver16MiB_I100_3()
    {
        RequireGate(nameof(PgInlineSyncCopyFromTextLarge_Gated_SingleOperationOver16MiB_I100_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline sync large COPY FROM text");

        PgCopyResult result;
        using (var source = new MemoryStream(LargeTextBytes, writable: false))
        {
            result = Db.CopyFrom(TextFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertLargeCopyResult(result);
        AssertSameDbGatedLifetimeSync(probe, "after PgInline sync large COPY FROM text");
        VerifyLargeTablePgInlineSync(table, timeout.Token);
    }

    [Fact]
    public void PgInlineSyncCopyToTextLarge_Gated_SingleOperationOver16MiB_I100_3()
    {
        RequireGate(nameof(PgInlineSyncCopyToTextLarge_Gated_SingleOperationOver16MiB_I100_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateLargeTable();
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline sync large COPY TO text");

        using var destination = new MemoryStream();
        var result = Db.CopyTo(TextToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertLargeCopyResult(result);
        Assert.Equal(LargeTextBytes, destination.ToArray());
        AssertSameDbGatedLifetimeSync(probe, "after PgInline sync large COPY TO text");
    }

    [Fact]
    public async Task PgInlineAsyncCopyFromTextLarge_Gated_SingleOperationOver16MiB_I100_3()
    {
        RequireGate(nameof(PgInlineAsyncCopyFromTextLarge_Gated_SingleOperationOver16MiB_I100_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline async large COPY FROM text");

        PgCopyResult result;
        using (var source = new MemoryStream(LargeTextBytes, writable: false))
        {
            result = await Db.CopyFromAsync(TextFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertLargeCopyResult(result);
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline async large COPY FROM text");
        await VerifyLargeTablePgInlineAsync(table, timeout.Token);
    }

    [Fact]
    public async Task PgInlineAsyncCopyToTextLarge_Gated_SingleOperationOver16MiB_I100_3()
    {
        RequireGate(nameof(PgInlineAsyncCopyToTextLarge_Gated_SingleOperationOver16MiB_I100_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateLargeTable();
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline async large COPY TO text");

        using var destination = new MemoryStream();
        var result = await Db.CopyToAsync(TextToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertLargeCopyResult(result);
        Assert.Equal(LargeTextBytes, destination.ToArray());
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline async large COPY TO text");
    }

    [Fact]
    public void PgSessionSyncCopyFromTextLarge_Gated_SingleOperationOver16MiB_I100_3()
    {
        RequireGate(nameof(PgSessionSyncCopyFromTextLarge_Gated_SingleOperationOver16MiB_I100_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        using var session = Db.OpenSession();
        AssertSessionBindingSync(session, "before PgSession sync large COPY FROM text");

        PgCopyResult result;
        using (var source = new MemoryStream(LargeTextBytes, writable: false))
        {
            result = session.CopyFrom(TextFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertLargeCopyResult(result);
        AssertSessionBindingSync(session, "after PgSession sync large COPY FROM text");
        VerifyLargeTablePgSessionSync(session, table, timeout.Token);
    }

    [Fact]
    public void PgSessionSyncCopyToTextLarge_Gated_SingleOperationOver16MiB_I100_3()
    {
        RequireGate(nameof(PgSessionSyncCopyToTextLarge_Gated_SingleOperationOver16MiB_I100_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateLargeTable();
        using var session = Db.OpenSession();
        AssertSessionBindingSync(session, "before PgSession sync large COPY TO text");

        using var destination = new MemoryStream();
        var result = session.CopyTo(TextToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertLargeCopyResult(result);
        Assert.Equal(LargeTextBytes, destination.ToArray());
        AssertSessionBindingSync(session, "after PgSession sync large COPY TO text");
    }

    [Fact]
    public async Task PgSessionAsyncCopyFromTextLarge_Gated_SingleOperationOver16MiB_I100_3()
    {
        RequireGate(nameof(PgSessionAsyncCopyFromTextLarge_Gated_SingleOperationOver16MiB_I100_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession async large COPY FROM text");

        PgCopyResult result;
        using (var source = new MemoryStream(LargeTextBytes, writable: false))
        {
            result = await session.CopyFromAsync(TextFromSql(table), source, new PgCommandOptions(timeout.Token));
        }

        AssertLargeCopyResult(result);
        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession async large COPY FROM text");
        await VerifyLargeTablePgSessionAsync(session, table, timeout.Token);
    }

    [Fact]
    public async Task PgSessionAsyncCopyToTextLarge_Gated_SingleOperationOver16MiB_I100_3()
    {
        RequireGate(nameof(PgSessionAsyncCopyToTextLarge_Gated_SingleOperationOver16MiB_I100_3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateLargeTable();
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession async large COPY TO text");

        using var destination = new MemoryStream();
        var result = await session.CopyToAsync(TextToSql(table), destination, new PgCommandOptions(timeout.Token));

        AssertLargeCopyResult(result);
        Assert.Equal(LargeTextBytes, destination.ToArray());
        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession async large COPY TO text");
    }

    // ------------------------------------------------------------------
    // S3-COV-R: pre-submission refusals (precise SQLSTATE, no transfer).
    // ------------------------------------------------------------------

    [Fact]
    public void PgInlineSyncCopy_InvalidStatement_RejectedPreSubmission_I100_4()
    {
        RequireGate(nameof(PgInlineSyncCopy_InvalidStatement_RejectedPreSubmission_I100_4));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        Db.Execute($"INSERT INTO {table} VALUES (1, 'seed')");
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline invalid-statement refusal");

        using var source = new MemoryStream(Encoding.UTF8.GetBytes("2\tinjected\n"));
        var error = Assert.Throws<PgSqlException>(() => Db.CopyFrom(
            $"DELETE FROM {table}; COPY {table} FROM STDIN (FORMAT text)",
            source, new PgCommandOptions(timeout.Token)));

        Assert.Equal("0A000", error.SqlState);
        Assert.Equal(0, source.Position);
        AssertSameDbGatedLifetimeSync(probe, "after PgInline invalid-statement refusal");
        Assert.Equal(1L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
    }

    [Fact]
    public async Task PgInlineAsyncCopy_WrongDirection_RejectedPreSubmission_I100_4()
    {
        RequireGate(nameof(PgInlineAsyncCopy_WrongDirection_RejectedPreSubmission_I100_4));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        Db.Execute($"INSERT INTO {table} VALUES (1, 'seed')");
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline wrong-direction refusal");

        using var destination = new MemoryStream();
        var toError = await Assert.ThrowsAsync<PgSqlException>(() => Db.CopyToAsync(
            $"COPY {table} FROM STDIN (FORMAT text)", destination, new PgCommandOptions(timeout.Token)));
        Assert.Equal("0A000", toError.SqlState);
        Assert.Equal(0, destination.Length);

        using var source = new MemoryStream(Encoding.UTF8.GetBytes("9\tnine\n"));
        var fromError = await Assert.ThrowsAsync<PgSqlException>(() => Db.CopyFromAsync(
            $"COPY (SELECT id, label FROM {table} ORDER BY id) TO STDOUT (FORMAT text)",
            source, new PgCommandOptions(timeout.Token)));
        Assert.Equal("0A000", fromError.SqlState);
        Assert.Equal(0, source.Position);

        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline wrong-direction refusal");
        Assert.Equal(1L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
        Assert.Equal(42, await Db.ScalarAsync<int>("SELECT 42", new PgCommandOptions(timeout.Token)));
    }

    [Fact]
    public void PgSessionSyncCopy_FileAndProgram_RejectedPreSubmission_I100_4()
    {
        RequireGate(nameof(PgSessionSyncCopy_FileAndProgram_RejectedPreSubmission_I100_4));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        Db.Execute($"INSERT INTO {table} VALUES (1, 'seed')");
        using var session = Db.OpenSession();
        AssertSessionBindingSync(session, "before PgSession file/PROGRAM refusal");

        var filePath = Path.Combine(
            Path.GetTempPath(), $"pginline-s3-file-{Guid.NewGuid():N}.txt");
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("2\ttwo\n"));

        var fromFile = Assert.Throws<PgSqlException>(() => session.CopyFrom(
            $"COPY {table} FROM '{filePath}' (FORMAT text)", source, new PgCommandOptions(timeout.Token)));
        Assert.Equal("0A000", fromFile.SqlState);

        var fromProgram = Assert.Throws<PgSqlException>(() => session.CopyFrom(
            $"COPY {table} FROM PROGRAM 'cat' (FORMAT text)", source, new PgCommandOptions(timeout.Token)));
        Assert.Equal("0A000", fromProgram.SqlState);
        Assert.Equal(0, source.Position);

        using var destination = new MemoryStream();
        var toFile = Assert.Throws<PgSqlException>(() => session.CopyTo(
            $"COPY {table} TO '{filePath}'", destination, new PgCommandOptions(timeout.Token)));
        Assert.Equal("0A000", toFile.SqlState);

        var toProgram = Assert.Throws<PgSqlException>(() => session.CopyTo(
            $"COPY (SELECT id, label FROM {table} ORDER BY id) TO PROGRAM 'cat'",
            destination, new PgCommandOptions(timeout.Token)));
        Assert.Equal("0A000", toProgram.SqlState);
        Assert.Equal(0, destination.Length);
        Assert.False(File.Exists(filePath), "rejected COPY TO file must not create the target file");

        AssertSessionBindingSync(session, "after PgSession file/PROGRAM refusal");
        Assert.Equal(1L, session.Query($"SELECT count(*) FROM {table}").Get<long>(0, 0));
        Assert.Equal(42, session.Query("SELECT 42").Get<int>(0, 0));
    }

    // ------------------------------------------------------------------
    // S3-COV-R: server error SQLSTATE and session/transaction state.
    // ------------------------------------------------------------------

    [Fact]
    public async Task PgSessionAsyncCopyFrom_ServerError23505_OriginTxFailedIndependentActive_I100_5()
    {
        RequireGate(nameof(PgSessionAsyncCopyFrom_ServerError23505_OriginTxFailedIndependentActive_I100_5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var table = Fixture.NewTable("gcopy");
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY, label text)");

        await using var origin = Db.OpenSession();
        await using var independent = Db.OpenSession();
        await AssertSessionBindingAsync(origin, token, "before PgSession server-error COPY");
        await AssertSessionBindingAsync(independent, token, "independent session before server-error COPY");

        await using var independentTx = await independent.BeginTransactionAsync(cancellationToken: token);
        await independentTx.ExecuteAsync(
            $"INSERT INTO {table} VALUES (900, 'independent')", new PgCommandOptions(token));

        await using var originTx = await origin.BeginTransactionAsync(cancellationToken: token);
        await originTx.ExecuteAsync(
            $"INSERT INTO {table} VALUES (901, 'origin-before')", new PgCommandOptions(token));

        using var source = new MemoryStream(Encoding.UTF8.GetBytes("901\tduplicate\n902\tnew-row\n"));
        var error = await Assert.ThrowsAsync<PgSqlException>(() => origin.CopyFromAsync(
            $"COPY {table} FROM STDIN (FORMAT text)", source, new PgCommandOptions(token)));

        Assert.Equal("23505", error.SqlState);
        Assert.Equal(PgTransactionState.Failed, origin.TransactionState);
        Assert.Equal(PgTransactionState.Active, independent.TransactionState);
        Assert.Equal(
            42,
            (await independentTx.QueryAsync("SELECT 42", new PgCommandOptions(token))).Get<int>(0, 0));

        await originTx.RollbackAsync(token);
        Assert.Equal(PgTransactionState.Idle, origin.TransactionState);
        Assert.Equal(1, (await origin.QueryAsync("SELECT 1", token)).Get<int>(0, 0));

        await independentTx.CommitAsync(token);
        Assert.Equal(1L, Db.Scalar<long>($"SELECT count(*) FROM {table} WHERE id = 900"));
        Assert.Equal(0L, Db.Scalar<long>($"SELECT count(*) FROM {table} WHERE id = 901"));
        Assert.Equal(0L, Db.Scalar<long>($"SELECT count(*) FROM {table} WHERE id = 902"));
    }

    [Fact]
    public async Task PgInlineAsyncCopyFrom_ServerError23505_DefaultIdleAndNextOperation_I100_5()
    {
        RequireGate(nameof(PgInlineAsyncCopyFrom_ServerError23505_DefaultIdleAndNextOperation_I100_5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = Fixture.NewTable("gcopy");
        Db.Execute($"CREATE TABLE {table} (id int PRIMARY KEY, label text)");
        Db.Execute($"INSERT INTO {table} VALUES (1, 'seed')");
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline server-error COPY");

        using var source = new MemoryStream(Encoding.UTF8.GetBytes("1\tduplicate\n2\tnew-row\n"));
        var error = await Assert.ThrowsAsync<PgSqlException>(() => Db.CopyFromAsync(
            $"COPY {table} FROM STDIN (FORMAT text)", source, new PgCommandOptions(timeout.Token)));

        Assert.Equal("23505", error.SqlState);
        Assert.Equal(PgTransactionState.Idle, Db.TransactionState);
        Assert.Equal(PgTransactionState.Idle, probe.TransactionState);
        Assert.Equal(1L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));
        Assert.Equal(0L, Db.Scalar<long>($"SELECT count(*) FROM {table} WHERE id = 2"));

        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline server-error COPY");
        Assert.Equal(42, await Db.ScalarAsync<int>("SELECT 42", new PgCommandOptions(timeout.Token)));
    }

    // ------------------------------------------------------------------
    // S3-COV-R: source failure (FROM) and destination failure (TO).
    // ------------------------------------------------------------------

    [Fact]
    public async Task PgInlineAsyncCopyFrom_SourceFailureAbortsAndRecovers_I100_6()
    {
        RequireGate(nameof(PgInlineAsyncCopyFrom_SourceFailureAbortsAndRecovers_I100_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline source-failure COPY FROM");

        using var source = new FailingSourceStream(Encoding.UTF8.GetBytes("7\tseven\n"));
        var error = await Assert.ThrowsAsync<IOException>(() => Db.CopyFromAsync(
            TextFromSql(table), source, new PgCommandOptions(timeout.Token)));

        Assert.Contains("COPY source failed", error.Message, StringComparison.Ordinal);
        Assert.True(source.ReadAttempts >= 2, $"source must fail after a first chunk, attempts={source.ReadAttempts}");
        Assert.Equal(0L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));

        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline source-failure COPY FROM");
        Assert.Equal(42, await Db.ScalarAsync<int>("SELECT 42", new PgCommandOptions(timeout.Token)));
    }

    [Fact]
    public void PgSessionSyncCopyFrom_SourceFailureAbortsAndSessionRecovers_I100_6()
    {
        RequireGate(nameof(PgSessionSyncCopyFrom_SourceFailureAbortsAndSessionRecovers_I100_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        using var session = Db.OpenSession();
        AssertSessionBindingSync(session, "before PgSession source-failure COPY FROM");

        using var source = new FailingSourceStream(Encoding.UTF8.GetBytes("7\tseven\n"));
        var error = Assert.Throws<IOException>(() => session.CopyFrom(
            TextFromSql(table), source, new PgCommandOptions(timeout.Token)));

        Assert.Contains("COPY source failed", error.Message, StringComparison.Ordinal);
        Assert.True(source.ReadAttempts >= 2, $"source must fail after a first chunk, attempts={source.ReadAttempts}");
        Assert.Equal(0L, session.Query($"SELECT count(*) FROM {table}").Get<long>(0, 0));

        AssertSessionBindingSync(session, "after PgSession source-failure COPY FROM");
        Assert.Equal(42, session.Query("SELECT 42").Get<int>(0, 0));
    }

    [Fact]
    public void PgInlineSyncCopyTo_DestinationFailureAbortsAndRecovers_I100_6()
    {
        RequireGate(nameof(PgInlineSyncCopyTo_DestinationFailureAbortsAndRecovers_I100_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedTextBinaryRows(table);
        using var probe = Db.OpenSession();
        AssertSameDbGatedLifetimeSync(probe, "before PgInline destination-failure COPY TO");

        using var destination = new BrokenSinkStream();
        var error = Assert.Throws<IOException>(() => Db.CopyTo(
            TextToSql(table), destination, new PgCommandOptions(timeout.Token)));

        Assert.Contains("destination failed", error.Message, StringComparison.Ordinal);
        Assert.True(destination.WriteAttempts >= 1, "destination must be attempted after transfer start");

        AssertSameDbGatedLifetimeSync(probe, "after PgInline destination-failure COPY TO");
        AssertIdLabelRows(Db.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
        Assert.Equal(42, Db.Scalar<int>("SELECT 42"));
    }

    [Fact]
    public async Task PgSessionAsyncCopyTo_DestinationFailureAbortsAndSessionRecovers_I100_6()
    {
        RequireGate(nameof(PgSessionAsyncCopyTo_DestinationFailureAbortsAndSessionRecovers_I100_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        SeedTextBinaryRows(table);
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession destination-failure COPY TO");

        using var destination = new BrokenSinkStream();
        var error = await Assert.ThrowsAsync<IOException>(() => session.CopyToAsync(
            TextToSql(table), destination, new PgCommandOptions(timeout.Token)));

        Assert.Contains("destination failed", error.Message, StringComparison.Ordinal);
        Assert.True(destination.WriteAttempts >= 1, "destination must be attempted after transfer start");

        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession destination-failure COPY TO");
        AssertIdLabelRows(session.Query($"SELECT id, label FROM {table} ORDER BY id"), TextBinaryRows);
        Assert.Equal(42, (await session.QueryAsync("SELECT 42", timeout.Token)).Get<int>(0, 0));
    }

    // ------------------------------------------------------------------
    // S3-COV-R: cancellation after transfer start, each direction.
    // ------------------------------------------------------------------

    [Fact]
    public async Task PgInlineAsyncCopyFrom_CancelAfterSourceStartedAbortsAndRecovers_I100_6()
    {
        RequireGate(nameof(PgInlineAsyncCopyFrom_CancelAfterSourceStartedAbortsAndRecovers_I100_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline cancel COPY FROM");

        using var source = new CancelableSourceStream();
        using var cancel = new CancellationTokenSource();
        var operation = Db.CopyFromAsync(
            TextFromSql(table), source, new PgCommandOptions(cancel.Token));
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => operation.WaitAsync(TimeSpan.FromSeconds(8), timeout.Token));
        Assert.Equal(0L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));

        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline cancel COPY FROM");
        Assert.Equal(42, await Db.ScalarAsync<int>("SELECT 42", new PgCommandOptions(timeout.Token)));
    }

    [Fact]
    public async Task PgSessionAsyncCopyFrom_CancelAfterSourceStartedAbortsAndSessionRecovers_I100_6()
    {
        RequireGate(nameof(PgSessionAsyncCopyFrom_CancelAfterSourceStartedAbortsAndSessionRecovers_I100_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession cancel COPY FROM");

        using var source = new CancelableSourceStream();
        using var cancel = new CancellationTokenSource();
        var operation = session.CopyFromAsync(
            TextFromSql(table), source, new PgCommandOptions(cancel.Token));
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => operation.WaitAsync(TimeSpan.FromSeconds(8), timeout.Token));
        Assert.Equal(0L, session.Query($"SELECT count(*) FROM {table}").Get<long>(0, 0));

        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession cancel COPY FROM");
        Assert.Equal(42, (await session.QueryAsync("SELECT 42", timeout.Token)).Get<int>(0, 0));
    }

    [Fact]
    public async Task PgInlineAsyncCopyTo_CancelAfterDestinationStartedAbortsAndRecovers_I100_6()
    {
        RequireGate(nameof(PgInlineAsyncCopyTo_CancelAfterDestinationStartedAbortsAndRecovers_I100_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        Db.Execute($"INSERT INTO {table} SELECT i, repeat('x', 100) FROM generate_series(1, 1000) AS i");
        await using var probe = Db.OpenSession();
        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "before PgInline cancel COPY TO");

        using var destination = new BlockingSinkStream();
        using var cancel = new CancellationTokenSource();
        var operation = Db.CopyToAsync(
            TextToSql(table), destination, new PgCommandOptions(cancel.Token));
        await destination.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => operation.WaitAsync(TimeSpan.FromSeconds(8), timeout.Token));
        Assert.True(destination.WriteAttempts >= 1, "destination must be entered after transfer start");
        Assert.Equal(1000L, Db.Scalar<long>($"SELECT count(*) FROM {table}"));

        await AssertSameDbGatedLifetimeAsync(probe, timeout.Token, "after PgInline cancel COPY TO");
        Assert.Equal(42, await Db.ScalarAsync<int>("SELECT 42", new PgCommandOptions(timeout.Token)));
    }

    [Fact]
    public async Task PgSessionAsyncCopyTo_CancelAfterDestinationStartedAbortsAndSessionRecovers_I100_6()
    {
        RequireGate(nameof(PgSessionAsyncCopyTo_CancelAfterDestinationStartedAbortsAndSessionRecovers_I100_6));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var table = CreateSmallTable();
        Db.Execute($"INSERT INTO {table} SELECT i, repeat('x', 100) FROM generate_series(1, 1000) AS i");
        await using var session = Db.OpenSession();
        await AssertSessionBindingAsync(session, timeout.Token, "before PgSession cancel COPY TO");

        using var destination = new BlockingSinkStream();
        using var cancel = new CancellationTokenSource();
        var operation = session.CopyToAsync(
            TextToSql(table), destination, new PgCommandOptions(cancel.Token));
        await destination.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => operation.WaitAsync(TimeSpan.FromSeconds(8), timeout.Token));
        Assert.True(destination.WriteAttempts >= 1, "destination must be entered after transfer start");
        Assert.Equal(1000L, session.Query($"SELECT count(*) FROM {table}").Get<long>(0, 0));

        await AssertSessionBindingAsync(session, timeout.Token, "after PgSession cancel COPY TO");
        Assert.Equal(42, (await session.QueryAsync("SELECT 42", timeout.Token)).Get<int>(0, 0));
    }

    // First read returns one valid chunk; every later read fails, so the
    // failure happens strictly after the transfer has started.
    private sealed class FailingSourceStream(byte[] firstChunk) : MemoryStream
    {
        public int ReadAttempts { get; private set; }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ++ReadAttempts;
            if (ReadAttempts == 1)
            {
                firstChunk.CopyTo(buffer.Span);
                return ValueTask.FromResult(firstChunk.Length);
            }

            return ValueTask.FromException<int>(
                new IOException("COPY source failed after first chunk."));
        }
    }

    // Signals that the transfer reached this source, then blocks until
    // the COPY io token cancels it (cancellation after transfer start).
    private sealed class CancelableSourceStream : MemoryStream
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class BrokenSinkStream : MemoryStream
    {
        public int WriteAttempts { get; private set; }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ++WriteAttempts;
            return ValueTask.FromException(new IOException("COPY destination failed."));
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ++WriteAttempts;
            throw new IOException("COPY destination failed.");
        }
    }

    // Signals that the transfer reached this destination, then blocks
    // until the COPY io token cancels it (cancellation after start).
    private sealed class BlockingSinkStream : MemoryStream
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int WriteAttempts { get; private set; }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ++WriteAttempts;
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
    }
}
