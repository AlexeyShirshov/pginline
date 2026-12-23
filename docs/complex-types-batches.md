# Complex types, ordered batches and procedures: 0.1.5

## Discover types from PostgreSQL

Use GetTypeInfo/GetTypeInfoAsync by type name or OID. The code resolves names, including schema-qualified names, using native to_regtype with a bound parameter, not identifier substitution. PgTypeInfo contains type kind, schema/name, array/element OIDs, element delimiter, domain base type, composite relation and range/multirange associations. GetCompositeFields/Async returns live attributes in physical attribute order, omitting dropped fields. GetEnumLabels/Async returns enum labels in catalog order.

Catalog results are snapshots, not a global cache. Discover user-defined and extension OIDs in the current database before constructing codecs and refresh after DDL, reconnect or restoring a different database. Discovery runs on the default session (`PgInline`); do it before opening a streaming reader.

## Explicit, composable codecs

~~~csharp
var codec = PgCodecs.Array(db.GetTypeInfo("integer[]"), PgCodecs.Int32);
var input = new PgArray<int>(
    new PgArrayDimension[] { new(2, -2), new(2, 7) },
    new PgValue<int>[] { 1, PgValue<int>.Null, 3, 4 });
var result = db.Query("SELECT $1", codec.Bind(input));
var array = result.Get(0, 0, codec);
Console.WriteLine(array.GetValue(-1, 8).Value); // 4
~~~

PgCodec<T> has an explicit PostgreSQL OID, text encoder and decoder, and optional binary parameter encoder. Bind and BindNull produce ordinary immutable positional parameters. PgValue<T>.Null is SQL NULL; its default value is null and Value throws when absent. PgResult and PgRowReader have Get and GetValue overloads accepting a codec, checking the actual column OID. Unknown values still support raw GetText. The native worker uses no implicit reflective registry or converter callback.

| Value | Codec / representation |
|---|---|
| Built-in scalar types | PgCodecs.Int32, Text, Uuid, Numeric, Date, Interval, etc.; existing PgParameter scalar factories remain available |
| JSON/JSONB | PgParameter.Json/Jsonb, PgCodecs.Json/Jsonb, JsonElement typed getter |
| CLR JSON mapping | PgCodecs.JsonObject<T>(JsonTypeInfo<T>, jsonb) with explicit or source-generated metadata |
| Enum | PgCodecs.EnumLabel or Enum<T> with explicit label conversion |
| Domain | PgCodecs.Domain with matching base codec; PostgreSQL enforces constraints |
| Array | PgCodecs.Array(type, element), PgArray<T> |
| int4[] as CLR int[] | PgParameter.Int32Array(value), PgCodecs.Int32Array |
| Range / multirange | PgCodecs.Range/Multirange(type, subtype), PgRange<T>/PgMultirange<T> |
| Named composite | PgCodecs.Composite(type, fields), PgComposite |
| Anonymous record | PgCodecs.Record(fields), decode with an explicit shape |
| Custom type | new PgCodec<T>(discoveredOid, encodeText, decodeText, optionalEncodeBinary, optionalDecodeBinary counterpart) — binary results need the decode counterpart; encode-only codecs bind binary parameters but refuse binary reads explicitly |

For a domain result, PostgreSQL may describe the underlying base type rather than the domain OID. Read using the matching base codec when that is the actual OID. For named composite values, PgComposite.Fields retains the declared field types; for text results PgComposite.Values are individual owned text values, while a composite decoded from a binary field retains the field bytes and typed reads decode them through the field codec (GetText returns converted text when available and otherwise refuses). Use Get(ordinal, fieldCodec) for typed nested access, or construct a value from the shape and text produced by the appropriate codecs. Decode anonymous records with an explicit shape. PostgreSQL does not accept arbitrary anonymous record input.

Array codecs support rectangular shapes of rank one through six, row-major flattening, non-one lower bounds, NULL elements and empty arrays (rank zero). Discovery reads PostgreSQL array delimiters, including the semicolon used for box arrays. Nested composite, enum, bytea, range and other element types compose via their codecs. Non-null elements are escaped in PostgreSQL type text, never inserted into SQL. Ragged or mismatched declared dimensions fail validation.

For the common one-dimensional int4[] case, PgParameter.Int32Array and PgCodecs.Int32Array accept and return a CLR int[] without constructing PgArray<int>:

~~~csharp
var result = db.Query("SELECT $1", PgParameter.Int32Array(new[] { 1, 2, 3 }));
int[] values = result.Get<int[]>(0, 0, PgCodecs.Int32Array);
PgValue<int[]> maybeValues = result.GetValue(0, 0, PgCodecs.Int32Array);
~~~

Binding uses the same int4[] OID (1007), text format and element data as the PgArray<int> codec path. A null int[] binds as a typed SQL NULL; an empty int[] binds as a non-NULL empty int4[] and reads back as a zero-length int[]. A SQL NULL result follows the existing PgValue<int[]> contract (HasValue is false; Get throws) and is never converted to an empty array. A result containing a NULL element, or a multidimensional result, fails with InvalidOperationException instead of dropping, substituting or flattening elements — use the PgArray<int> codec for those shapes. One-dimensional lower bounds are visible only through PgArray<int>; int[] retains values in order. Multidimensional CLR binding is out of scope for this shortcut.

Ranges distinguish empty, unbounded and finite bounds with inclusivity. Multiranges preserve PostgreSQL's returned ordering and canonicalization, including merging adjacent or overlapping ranges. SQL NULL, JSON null, an empty container and a string "NULL" are distinct values. JSON decoding clones a JsonElement before disposing the temporary document. Source-generated JsonTypeInfo can map CLR payloads without reflection-only serialization; use the JsonElement codec for JSON null or BindNull for SQL NULL.

Complex codecs use PostgreSQL type text for input and text output. In binary result mode the Array/Int32Array, Range/Multirange and Composite/Record codecs decode the PostgreSQL binary layouts — array dimensions, lower bounds and element bytes; the range flag byte with finite-bound bytes; the multirange count plus length-prefixed ranges; composite field OIDs and bytes — by recursing through the supplied element/field codecs, so a binary value equals its text-oracle value and nested complex values compose the same way (arrays of composites or ranges, composites of arrays, ranges and composites). The JSON/JSONB/JsonObject codecs decode binary results as UTF-8 text (JSONB with its `0x01` version byte). Enum/domain types decode in binary mode through a managed catalog mapping bound by the result/reader: an enum label payload (PostgreSQL enum_send transmits the label text) is validated against the catalog label set and then decoded through the supplied enum codec, and a domain payload decodes through its base codec when the catalog maps the domain OID to that base (including nested as an array element, range bound or composite field read through a catalog-bound result). Production populates the mapping with text pg_catalog queries after a buffered result materializes (per engine lifetime, keyed by type OID; the catalog queries are never binary); a streaming reader cannot fetch mid-read because it exclusively owns the session, so production streaming enum/domain reads use mappings already cached in the lifetime or refuse explicitly. Custom codecs without a binary decoder still refuse explicitly with `NotSupportedException` when read, as do enum/domain reads with an absent or incomplete mapping, and malformed binary layouts refuse with `FormatException`. Generic scalar reads (`Get<T>` without a codec) cover only int4[] (OID 1007) among the complex types: a range payload carries no subtype OID and a composite payload carries no field names, so ranges, multiranges and composites are read through their codecs. The binary decoders are validated at the managed boundary with synthetic wire frames; live binary delivery still depends on the native boundary (see [native ABI](native-abi.md)). The engine's scalar binary parameter factories are unchanged. Output relies on the documented ISO/YMD, ISO-8601 interval, UTC, hexadecimal bytea and float formatting settings; array input requires array_nulls=on. Keep those settings when using typed codecs. PostgreSQL/CLR representable-value and precision restrictions of the scalar codecs apply. The parser reads native canonical type output, not SQL syntax. The 0.1.6 [pgvector codecs](copy-and-pgvector.md) use native binary binding and the same composable text result codecs.

## Ordered batches

~~~csharp
var batch = await db.ExecuteBatchAsync(new PgBatchCommand[]
{
    new("INSERT INTO items(id,label) VALUES($1,$2) RETURNING id",
        PgParameter.Int32(42), PgParameter.Text("O'Reilly")),
    new("UPDATE items SET label=$1 WHERE id=$2",
        PgParameter.Text("updated"), PgParameter.Int32(42)),
    new("SELECT id,label FROM items ORDER BY id")
}, PgBatchMode.Atomic);

long? affected = batch.Results[0].AffectedRows;
string? label = batch.Results[2].GetText(0, 1);
~~~

ExecuteBatch/ExecuteBatchAsync also exist on PgTransaction. The dispatcher snapshots and encodes commands before scheduling; the complete batch is a single FIFO entry, and no other managed command can interleave between members. Each member is exactly one PostgreSQL extended-query statement with its own Parse/Bind/Describe/Execute/Sync; this is ordered batching, not pipelined wire messages or plan reuse across batch invocations. Mixed DDL, DML and SELECT have one PgResult per member, including command tag, affected rows, metadata and buffered rows. Native PostgreSQL rejects multiple SQL statements in one member. The raw parse-tree guard rejects transaction-control SQL and COPY even when hidden behind comments. It does not attempt to sandbox arbitrary trusted SQL.

Atomic mode (default) starts an explicit transaction when idle or a private savepoint inside an active transaction. Success commits the transaction or releases that savepoint. Failure stops before later members and rolls back only its own transaction/savepoint, leaving an outer transaction active if cleanup succeeds. Sequential mode stops at the first error, with each successful member retaining its normal PostgreSQL commit/transaction semantics. Inside an existing transaction, a failed sequential member can leave it aborted. Transactions are shared-session objects, not caller-thread-specific.

PgBatchException exposes FailedIndex, CompletedResults, Rollback, TransactionState and CleanupError; InnerException is the original SQL, timeout or transport failure. A failure at the final transaction boundary has index equal to the member count. CompletedResults describe executed members, not proof of durable effects. Rollback is RolledBack when confirmed, NotRequested in sequential mode or Unknown when the outcome cannot be established. Do not retry unknown outcomes blindly. Rollback does not restore PostgreSQL sequences or external/nontransactional effects.

PgCommandOptions cancellation covers queuing and the current member; cancellation before the final atomic commit triggers rollback. Ordinary user cancellation uses cancellation task semantics when cleanup is successful, while failures of cleanup or unknown atomic outcomes surface PgBatchException. Timeouts apply per member after dispatch and surface as the inner TimeoutException; boundaries finish without cancellation once started. The buffered batch limits are 1024 statements, 64 MiB total encoded request and the existing 16 MiB per-member request/response cap. Result memory is cumulative across completed members. For large or multi-statement streaming results use PgRowReader instead. The reader reserves the session and prevents concurrent batch execution.

## Native procedures and row-producing functions

~~~csharp
db.Execute("""
    CREATE PROCEDURE example_proc(IN n int, INOUT label text, OUT doubled int)
    LANGUAGE plpgsql AS $$ BEGIN label := label || n::text; doubled := n*2; END; $$
    """);

var output = db.Query("CALL example_proc($1,$2,$3)",
    PgParameter.Int32(21), PgParameter.Text("item-"), PgParameter.Null(PgType.Int32));
int doubled = output.Get<int>(0, 1);
~~~

CALL returns the native PostgreSQL OUT/INOUT row with ordinary result metadata. Pass explicit SQL NULL for an OUT argument when required; no mutable ADO.NET output parameter or SQL Server-style procedure semantics. Prepared CALL, parameterized SELECT from set-returning functions, INSERT/UPDATE/DELETE RETURNING, unnest(array) and jsonb_to_recordset are ordinary SQL on the same engine. Procedures that manage their own transactions cannot do so inside an atomic batch's explicit transaction; normal PostgreSQL restrictions apply. Parameterized raw SQL uses a single extended statement; multiple simple-query result sets are available via the reader introduced in 0.1.4.

## Verification and follow-ons

The matching package ABI is v6. The smoke suite checks native catalog identity/DDL refresh, multidimensional arrays and lower bounds, escaped and null elements, non-comma delimiter, enum/domain, range normalization, JSON/SQL NULL, nested composites with dropped fields, explicit record shape, custom text/binary-bind codecs and sequential typed reading. It also checks mixed batches, FIFO ordering, atomic/sequential failure, savepoint rollback, native batch guards, timeout rollback, direct/prepared CALL and array/JSON row sources. The clean NuGet consumer independently uses a discovered array codec and batch. All prior bootstrap, isolation, extended-query, cancellation, streaming and packaging tests remain mandatory.

Native AOT execution (#20), additional extensions, additional platforms and live binary query result delivery are not validated by this milestone (managed binary result decoding is instead unit-validated at the managed boundary). See the 0.1.6 [COPY and pgvector](copy-and-pgvector.md) increment. CI is the acceptance authority.
