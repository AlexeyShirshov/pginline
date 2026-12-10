using System.Globalization;
using System.Runtime.InteropServices;
using PgInline;
using Engine = PgInline.PgInline;

// This source is copied into a fresh consumer project. No ProjectReference,
// repository runtime, PGINLINE_* override, external initdb, or postgres server.
if (args.Length == 3 && args[0] == "--reference-parity")
{
    global::PgInline.Smoke.RegressionSmoke.ReferenceParity(args[1], args[2]);
    return;
}
if (args.Length != 2)
    throw new ArgumentException("Expected write|read and data path.");
var mode = args[0];
var path = Path.GetFullPath(args[1]);
Require(mode is "write" or "read", "Invalid mode.");
Require(Environment.GetEnvironmentVariable("PGINLINE_NATIVE_PATH") is null &&
        Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH") is null,
    "The consumer must use only package runtime resolution.");

var host = NativeLibrary.GetMainProgramHandle();
Require(!NativeLibrary.TryGetExport(host, "error_context_stack", out _),
    "Unexpected PostgreSQL symbol in the host before opening the engine.");

using var db = Engine.Open(path);
Require(PgInlineRuntime.AbiVersion == 8, "Unexpected ABI.");
var expectedRid = Environment.GetEnvironmentVariable("PGINLINE_EXPECT_RID");
Require(expectedRid is "linux-x64" or "linux-arm64", "Missing expected native RID.");
Require(PgInlineRuntime.RuntimeIdentifier == expectedRid, "Loaded runtime RID differs from the native runner.");
Require(RuntimeInformation.ProcessArchitecture == (expectedRid == "linux-x64" ? Architecture.X64 : Architecture.Arm64),
    "Consumer process architecture mismatch.");
Console.WriteLine("PASS: native-consumer-rid");
Require(db.Query("SELECT pg_backend_pid()").Rows[0][0] == Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
    "PostgreSQL did not execute in the consumer process.");
Require(db.Query("SELECT current_setting('server_version_num')").Rows[0][0] == "170005", "Wrong PostgreSQL version.");
var systemId = db.Query("SELECT system_identifier::text FROM pg_control_system()").Rows[0][0];
Require(!string.IsNullOrWhiteSpace(systemId), "Missing independent cluster identifier.");
Console.WriteLine("SYSTEM_ID=" + systemId);

if (mode == "write")
{
    db.Execute("CREATE TABLE package_probe(id int PRIMARY KEY)");
    db.Execute("INSERT INTO package_probe VALUES (42)");
}
Require(db.Query("SELECT id FROM package_probe").Rows[0][0] == "42", "Persistent data is missing.");
try
{
    db.Execute("INSERT INTO package_probe VALUES (42)");
    throw new InvalidOperationException("Expected unique violation.");
}
catch (PgSqlException ex)
{
    Require(ex.SqlState == "23505", "Incorrect SQLSTATE.");
}
Require(db.Query("SELECT count(*) FROM package_probe").Rows[0][0] == "1", "Recovery failed.");
using (var statement = db.Prepare("SELECT id, $2::text AS label FROM package_probe WHERE id=$1",
           PgType.Int32, PgType.Text))
{
    var bound = statement.Query(PgParameter.Int32(42), PgParameter.Text("Привет ' ; --"));
    Require(bound.Get<int>(0, 0) == 42 && bound.Get<string>(0, 1) == "Привет ' ; --" &&
            bound.Fields[0].TypeOid == 23, "Installed package failed native prepared binding/typed result.");
    Require(statement.Query(PgParameter.Int32(-1), PgParameter.Text(null)).Rows.Count == 0,
            "Installed package failed rebind.");
}
Require(db.Scalar<Guid>("SELECT $1", PgParameter.Uuid(Guid.Empty)) == Guid.Empty,
        "Installed package failed binary UUID binding.");
Console.WriteLine("PASS: package-parameterized-consumer");

await using (var transaction = await db.BeginTransactionAsync())
{
    await transaction.SavepointAsync("package_savepoint");
    await transaction.ExecuteAsync("INSERT INTO package_probe VALUES ($1)",
        default, PgParameter.Int32(100));
    await transaction.RollbackToAsync("package_savepoint");
    await transaction.ReleaseAsync("package_savepoint");
    await transaction.CommitAsync();
}
Require(await db.ScalarAsync<long>("SELECT count(*) FROM package_probe WHERE id=100") == 0,
    "Installed package failed savepoint rollback.");
await using (var stream = await db.OpenReaderAsync("SELECT generate_series(1, 3); SELECT 42 AS answer"))
{
    for (int i = 1; i <= 3; i++)
        Require(await stream.ReadAsync() && stream.Get<int>(0) == i, "Installed package failed streaming read.");
    Require(!await stream.ReadAsync() && await stream.NextResultAsync() &&
        await stream.ReadAsync() && stream.Get<int>(0) == 42 &&
        !await stream.ReadAsync() && !await stream.NextResultAsync(), "Installed package failed multiple result sets.");
}
try
{
    await db.QueryAsync("SELECT pg_sleep(20)", new PgCommandOptions(Timeout: TimeSpan.FromMilliseconds(150)));
    throw new InvalidOperationException("Expected a native command timeout.");
}
catch (TimeoutException) { }
Require(await db.ScalarAsync<int>("SELECT 42") == 42, "Installed package did not recover after timeout.");
Console.WriteLine("PASS: package-lifecycle-consumer");

var arrayType = await db.GetTypeInfoAsync("integer[]");
var arrayCodec = PgCodecs.Array(arrayType, PgCodecs.Int32);
var arrayValue = PgArray<int>.Vector(3, PgValue<int>.Null, 5);
var batch = await db.ExecuteBatchAsync(new PgBatchCommand[]
{
    new("SELECT $1", arrayCodec.Bind(arrayValue)),
    new("SELECT sum(x)::bigint FROM unnest($1) AS x", arrayCodec.Bind(arrayValue))
});
var decodedArray = batch.Results[0].Get(0, 0, arrayCodec);
Require(decodedArray.Rank == 1 && decodedArray.Count == 3 && !decodedArray.GetValue(2).HasValue &&
    batch.Results[1].Get<long>(0, 0) == 8, "Installed package failed array/batch binding.");
Console.WriteLine("PASS: package-complex-batch-consumer");

Require((await db.GetExtensionsAsync()).Any(e => e.Name == "vector" && e.DefaultVersion == "0.8.2" && e.Reviewed),
    "Installed package lacks reviewed pgvector resources.");
if (mode == "write")
{
    db.Execute("CREATE EXTENSION vector");
    db.Execute("CREATE TABLE package_vectors(id int PRIMARY KEY, embedding vector(3))");
    var codec = PgCodecs.Vector(db.GetTypeInfo("vector"));
    var copied = await db.CopyBinaryAsync("COPY package_vectors FROM STDIN (FORMAT binary)",
        new uint[] { 23, codec.TypeOid }, new PgParameter[][]
        {
            [PgParameter.Int32(1), codec.Bind([1f, 2f, 3f])],
            [PgParameter.Int32(2), codec.Bind([4f, 5f, 6f])]
        });
    Require(copied.Rows == 2, "Installed package binary COPY failed.");
    db.Execute("CREATE INDEX package_vector_idx ON package_vectors USING hnsw(embedding vector_l2_ops)");
}
var vectorCodec = PgCodecs.Vector(db.GetTypeInfo("vector"));
Require(db.Query("SELECT id FROM package_vectors ORDER BY embedding <-> $1 LIMIT 1", vectorCodec.Bind([1f, 2f, 3f])).Get<int>(0, 0) == 1,
    "Relocated pgvector module/index query failed.");
using (var exported = new MemoryStream())
{
    var exportedCopy = await db.CopyToAsync("COPY (SELECT id FROM package_vectors ORDER BY id) TO STDOUT", exported);
    Require(exportedCopy.Rows == 2 && System.Text.Encoding.UTF8.GetString(exported.ToArray()) == "1\n2\n", "Installed package COPY TO failed.");
}
Require(!NativeLibrary.TryGetExport(host, "vector_in", out _), "pgvector symbols escaped into the host global scope.");
Console.WriteLine("PASS: package-copy-vector-consumer");

if (mode == "write")
{
    // Prove the packaged PL/pgSQL module can actually load from its relocated path.
    db.Execute("CREATE FUNCTION pkg_answer() RETURNS integer LANGUAGE plpgsql AS 'BEGIN RETURN 42; END;'");
    Require(db.Query("SELECT pkg_answer()").Rows[0][0] == "42", "PL/pgSQL module failed.");
    db.Execute("BEGIN");
    db.Execute("INSERT INTO package_probe VALUES (99)");
    // Closing an uncommitted transaction must roll it back.
}
else
{
    Require(db.Query("SELECT pkg_answer()").Rows[0][0] == "42", "Relocated PL/pgSQL module failed after reopen.");
    Require(db.Query("SELECT count(*) FROM package_probe WHERE id = 99").Rows[0][0] == "0",
        "Uncommitted transaction survived shutdown.");
}
Require(!NativeLibrary.TryGetExport(host, "error_context_stack", out _) &&
        !NativeLibrary.TryGetExport(host, "plpgsql_call_handler", out _),
    "PostgreSQL or PL/pgSQL symbols escaped into the host global scope.");
Console.WriteLine("PASS: package-loader-scope");
db.Dispose();
Console.WriteLine("PASS: clean-package-consumer-" + mode);

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
