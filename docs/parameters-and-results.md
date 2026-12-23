# Parameters, prepared statements and typed buffered results: 0.1.3

## Native protocol

One synchronous exchange contains Parse (SQL and positional parameter OIDs), Bind (separate lengths, format codes, NULL or bytes), Describe, Execute and a final Sync. No value is interpolated, no SQL tokens are rewritten, and no separate server or ADO.NET/Npgsql layer exists. The native bridge validates frame boundaries, the supported message sequence, format codes and complete Sync before dispatch; PostgreSQL validates semantics. One-shot parameterized statements use the unnamed statement/portal. Named statements are prepared by PostgreSQL, described to obtain actual inferred OIDs and executed with Bind/Describe/Execute/Sync. Dispose sends Close/Sync for the named statement; disposing after database closure is harmless.

The same native worker serializes operations; 0.1.4 adds the FIFO managed dispatcher. PostgreSQL owns cached plans, dependency invalidation, transaction state and error recovery. SQLSTATE errors with a completed Sync do not poison the engine. A native fatal/transport failure poisons the lifetime. Requests and buffered responses are limited to 16 MiB. For larger results use the 0.1.4 [sequential reader](transactions-async-streaming.md); see the dedicated [COPY API](copy-and-pgvector.md) for bulk streaming.

## API

~~~csharp
using PgInline;
using Engine = PgInline.PgInline;

using var db = Engine.Open("./data");
db.Execute("CREATE TABLE IF NOT EXISTS items(id int PRIMARY KEY, name text)");
var affected = db.ExecuteNonQuery(
    "INSERT INTO items VALUES($1,$2) ON CONFLICT DO NOTHING",
    PgParameter.Int32(42), PgParameter.Text("O'Reilly"));

using var query = db.Prepare("SELECT id, name FROM items WHERE id=$1");
var result = query.Query(PgParameter.Int32(42));
if (result.Rows.Count != 0)
{
    int id = result.Get<int>(0, 0);
    string name = result.Get<string>(0, 1);
    uint oid = result.Fields[0].TypeOid;
}
~~~

- Query(sql) and Execute(sql) preserve the simple-query API. Query(sql, parameters) uses the extended protocol and accepts exactly one SQL statement; ExecuteNonQuery returns a nullable DML row count and Scalar<T> reads the first field. Result.CommandTag preserves the PostgreSQL tag. A zero-row command has a zero count, not NULL.
- Prepare(sql, PgType...) accepts explicit types or inference. PrepareWithOids accepts raw OIDs. ParameterTypeOids are obtained from PostgreSQL, and a prepared bind must match the count and resolved OIDs (inferred text or NULL may specify OID zero). The named statement is session-owned; disposing releases it. Do not manually DEALLOCATE or replace provider-owned statement names. If a schema change makes the result shape incompatible, PostgreSQL may return SQLSTATE 0A000; dispose and prepare again. Compatible dependency invalidation/replanning is native.
- PgResult retains Columns and Rows (raw text, NULL as null) for compatibility. Fields contains name, origin table OID/attribute, type OID/size/modifier and wire format. Get<T> requires the mapped CLR type, rejects NULL, and fails explicitly for unsupported OIDs. Use IsNull, GetNullable<T> for structs, or GetText for raw unknown types and nullable text. Managed results and copied parameter payloads survive native exchanges and disposal.

## Scalar codecs

| PostgreSQL | CLR / parameter factory |
|---|---|
| bool, int2, int4, int8 | bool, short, int, long / Boolean, Int16, Int32, Int64 |
| int4[] | int[] / Int32Array parameter factory and PgCodecs.Int32Array codec |
| float4, float8, numeric | float, double, decimal / Float32, Float64, Numeric |
| text, varchar, bpchar | string / Text or FromText with explicit OID |
| bytea, uuid | byte[], Guid / Bytea, Uuid |
| date, time | DateOnly, TimeOnly / Date, Time |
| timestamp, timestamptz | unspecified DateTime, DateTimeOffset / Timestamp, TimestampTz |
| timetz, interval | PgTimeTz, PgInterval / TimeTz, Interval |
| oid, xid, xid8, tid | uint, uint, ulong, PgTid / Oid, Xid, Xid8, Tid |

PgParameter.Int32Array(int[]?) binds a CLR int[] as int4[] in text format, exactly as the PgArray<int> codec path does: a null array is a typed SQL NULL and an empty array is a non-NULL empty int4[]. Read results with PgCodecs.Int32Array through result.Get<int[]>(row, ordinal, PgCodecs.Int32Array) (or GetValue for the PgValue<int[]> NULL contract); see [complex types](complex-types-batches.md) for the empty/NULL-element/multidimensional limits. Fixed-width scalar values, bytea, UUID and temporal values bind in PostgreSQL's binary format; numeric/text use invariant UTF-8. PgParameter.FromText(oid, value) supports text fallback, Inferred(value) passes OID zero, FromBinary(oid, bytes) requires an explicit OID, and Null(oid) supplies a SQL NULL. Construction copies parameter buffers. The provider rejects text NUL and malformed UTF-16. The engine is started with ISO/YMD date output, ISO-8601 intervals, hexadecimal bytea, UTC timezone and round-trip float precision. Results are text mode by default; the scalar decoders rely on those output settings. Setting <c>PgCommandOptions.ResultFormat</c> to <c>PgFormat.Binary</c> requests binary-format results instead: fields of the scalar, temporal and vector types that have binary codecs (the inverses of the binary parameter definitions above) decode through them, binary fields have no text representation (<c>GetText</c> refuses and <c>Rows</c> carries null for them; <c>IsNull</c> and the typed getters are authoritative), arrays, ranges, multiranges and composites decode through their <c>PgCodecs</c> complex codecs (see [complex types](complex-types-batches.md)), recursing through the supplied element/field codecs to the same values as the text codecs, enum/domain fields decode through a managed catalog mapping (label payload validated against the catalog label set for enums, domain OID -> base OID for domains; production fetch is text pg_catalog on the buffered path, cached per engine lifetime, and streaming reads use only mappings already cached in the lifetime), a custom codec without a binary decoder refuses with <c>NotSupportedException</c> when read rather than returning silently misdecoded values, and an absent/incomplete catalog mapping refuses the same way — including for a nested enum/domain element, bound or field read through a catalog-bound result. The binary decoders include the scalar cohort inverses above, the complex codecs' inverses of the PostgreSQL binary layouts (array dimensions/lower bounds and element bytes; range flag byte and finite bounds; multirange count plus length-prefixed ranges; composite field OIDs and bytes — malformed layouts refuse with <c>FormatException</c>; generic scalar reads cover only int4[]/1007 among complex types, ranges and composites need their codecs because the payload carries no range subtype OID or composite field names), plus numeric (base-10000 digits, exact to <c>System.Decimal</c>; PostgreSQL NaN/Infinity refuse as unrepresentable), text/varchar/char (raw UTF-8, verbatim), and JSON/JSONB/JsonObject (UTF-8 text; JSONB carries its `0x01` version byte); malformed binary payloads refuse with <c>FormatException</c> (malformed JSON with <c>JsonException</c>) rather than returning a silently wrong value. If the caller changes formatting GUCs, restore the documented settings before typed reads or use raw text. PostgreSQL timestamps have microsecond resolution. The decoders reject sub-microsecond CLR values and mismatched DateTime.Kind instead of converting them. Timestamptz retains the instant, not the original offset. DateTimeOffset rejects nonrepresentable offsets. The scalar codecs do not map BC dates, infinities for CLR temporal/numeric types, 24:00 TimeOnly or out-of-range values. Raw text remains available. Decimal conversion rejects any precision loss. PgInterval retains months, days and microseconds independently, including mixed signs; do not silently flatten calendar months into TimeSpan.

## Validation and remaining work

The 0.1.3 native ABI was v4; 0.1.4 uses v5, 0.1.5 uses v6 and 0.1.6 uses v7. The managed assembly, native engine and manifest must match. The integration smoke covers direct C frames, invalid frame/Sync rejection, text and binary parameters, injection-like strings, repeated placeholders, NULL/empty values, Parse/Bind/Execute errors and recovery, prepared plan reuse and schema changes, DML counts, typed metadata, finite scalar round trips under a non-English CLR culture, precision rejection, transaction rollback and concurrent callers. The installed-package consumer independently prepares/binds/reads using the actual NuGet candidate. The existing initialization, host isolation, PL/pgSQL and persistence tests remain mandatory. This describes the 0.1.3 scalar baseline; 0.1.4 adds [async/streaming](transactions-async-streaming.md) and 0.1.5 adds [complex codecs and ordered batches](complex-types-batches.md). No production, Native AOT, cross-platform or end-to-end arbitrary extension loading claim is made; managed consumer-extension staging is documented in [the README](../README.md#consumer-supplied-extensions-managed-staging), including the Linux staged-only native acceptance (live CI proof pending), the macOS staged-identity acceptance authored in the Darwin loader (live proof pending CI restaging/run behind the authored bounded provider export gate (ABI 9)), and the Windows staged-identity acceptance authored in the Windows loader (live proof pending CI restaging/run behind the authored bounded provider export gate (ABI 9)). Binary result formats are decoded at the managed boundary for the supported scalar, temporal, vector and complex types, with live per-RID CI validation.
