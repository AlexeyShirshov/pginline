# Standalone PgInline data provider: design contract

This document proposes a 0.1.0 architecture, not a finished provider. PgInline is a standalone .NET PostgreSQL-specific data provider. It does not depend on Npgsql, ADO.NET abstractions or an external server.

## Boundaries

| Layer | Responsibility |
|---|---|
| PostgreSQL C engine | SQL semantics, optimizer, catalog, storage, WAL, MVCC, engine types, extension execution |
| PgInline native bridge | Initialization, engine/thread ownership, native error boundary, exchange/cursor buffers, cancellation and shutdown |
| PgInline managed provider | Public session/command/parameter/result/transaction API, type codecs, statement reuse, row streaming, async coordination, capability discovery |

No SQL parser, query planner or storage engine is rewritten in C#. No implementation of DbConnection, DbCommand, DbDataReader, DbParameter or DbTransaction, even internally. No Npgsql, sockets, child postgres server, WASM or Rust runtime. System.IO and ordinary .NET primitives are allowed. The 0.1.2 design uses external initdb only at package/source-build time to prepare a pristine catalog template. Runtime Open initializes from that template in-process and assigns a new identity. See [bootstrap and lifecycle](bootstrap-lifecycle.md); this is not a port of upstream initdb main.

## Provider API shape

Illustrative signatures; names and final ABI remain subject to the lifetime and native-boundary tasks (#6, #8). Do not publish placeholder implementations as supported APIs. The first public API remains synchronous-first; async does not imply concurrent PostgreSQL execution.

```csharp
// Standalone use, with no ORM.
using var database = PgInline.Open("./data");
// Future: a provider-owned session (initially at most one active backend).
using var session = database.OpenSession();
using var tx = session.BeginTransaction();
using var statement = session.Prepare(
    "INSERT INTO test(id) VALUES ($1) RETURNING id");
using var rows = statement.Query(PgParameter.Int32(42));
while (rows.Read())
{
    int id = rows.GetInt32(0);
}
tx.Commit();
```

The example is a target API. The database/session split remains unimplemented. 0.1.3 introduced positional parameters, native prepared statements and buffered typed getters. 0.1.4 provides transaction handles, async execution and `PgRowReader` with sequential typed rows and multiple simple-query result sets. 0.1.5 adds explicit composable complex-type codecs, catalog discovery and ordered batches with native transaction/savepoint boundaries. 0.1.6 adds native binary/text/CSV COPY and the pinned pgvector extension with native vector codecs. See [parameters and typed results](parameters-and-results.md), [transactions, async and streaming](transactions-async-streaming.md), [complex types, batches and procedures](complex-types-batches.md) and [COPY and pgvector](copy-and-pgvector.md) for the concrete API.

| Capability | Proposed provider-native contract |
|---|---|
| Open/create | Explicit data directory; create empty cluster or open existing compatible cluster. Runtime assets resolved by provider. Options for create policy and supported session configuration. No implicit replacement of existing data. |
| Ownership | Database owns native engine resources; session owns transaction and prepared objects. One engine lifetime per process. The default session is the single `--single` backend; independent `PgSession` sessions (issue #88) additionally exist only over the gated Linux child transport, with live isolation validation CI-pending — never emulate them on the default backend (see the Transactions row). Caller-owned vs provider-owned lifetimes explicit. |
| Commands | Execute nonquery (affected count and command tag), scalar, reader and optional materialized result. Raw SQL supports single and multi-result commands as appropriate. Sync and async counterparts. |
| Bind | Positional `$1` etc., typed parameter with PostgreSQL OID/name and NULL semantics, optional inferred type, explicit format, UTF-8 and binary. Do not interpolate values into SQL; do not rewrite tokens in literals/comments. |
| Prepare | Reusable native statement/portal or equivalent; rebind values without reparsing; dispose/invalidate on schema changes, errors, or closing session. Distinguish cached SQL plans from session-owned executable statements. |
| Reader | Read/ReadAsync, NextResult/NextResultAsync, ordinal/name, column PostgreSQL type identity, format, null state, affected row metadata. Typed getters and explicit generic codec path; no reflection-only dispatch. |
| Sequential access | Bounded buffers for large rows/LOB/COPY. Borrowed spans valid only within documented read step, managed ownership when retained. Early dispose drains or aborts safely. No public pointer to PostgreSQL internals. |
| Transactions | Begin with supported isolation levels, commit/rollback, savepoint/rollback-to/release, current/aborted state. A transaction belongs to a session; never emulate independent transactions on the same backend. Disposal policy defined; failed transaction requires rollback unless savepoint recovery applies. |
| Batch | Ordered commands and per-command outcomes/results, explicit transaction/atomicity policy, repeated bindings, safe cleanup after partial failure. |
| Raw/procedures | Parameterized raw SQL and CALL/function result semantics, multi-result/OUT/INOUT according to PostgreSQL, not SQL Server or Npgsql-specific output conventions. |
| COPY | Native binary/text/CSV import and export session, chunked read/write, completion, affected rows, abort/disposal and cancellation. JSON export only when the engine supports it. |
| Errors | Managed PostgreSQL exception carries SQLSTATE, severity, message and available detail/hint/position/schema/table/constraint metadata. Distinguish unsupported feature, startup/transport error, query error, cancellation and unrecoverable engine state. |
| Async | Serialized requests on engine-owned execution thread, queued and running cancellation, explicit timeout budget. Async readers keep ownership until consumed/disposed. No concurrent calls into backend globals. |
| Capabilities | Actual engine version, enabled extension/version, supported native operations, platform/RID and lifecycle limits. Version and extension gates enforced before dispatch. |

## Types and data ownership

Define independent provider type identities and codecs. Cover bool, signed/unsigned PostgreSQL types as applicable (including xid/oid/tid), integer widths, real/double, numeric/decimal, text, bytea, UUID, date/time/timetz/timestamp/timestamptz, interval, JSON/JSONB, enum, arrays, ranges, multiranges and composite records. Preserve NULL versus empty; distinguish SQL NULL from JSON null at the native boundary. Preserve precision, bounds, encoding, infinity and timezone semantics; reject unrepresentable values explicitly. Intervals retain separate month/day/microsecond components. Range wrappers and vector/halfvec/sparsevec/bit codecs must not depend on Npgsql. Discover extension OIDs, never hardcode install-specific OIDs.

Choose PostgreSQL binary encodings where supported, text when necessary, and explicit fallback for unknown types. Native request inputs are borrowed during calls only; retained requests and results have explicit owners. The C ABI remains versioned and pointer-free for public managed consumers. Keep all PostgreSQL longjmp/exit containment inside native frames; an uncontained PANIC/signal can still terminate the host until #6 is resolved. No production safety guarantee until tested.

SQL-native behavior comes from the actual PostgreSQL engine; PgInline implements driver primitives (execution, binding, result materialization) rather than duplicate SQL renderers or a query planner. Remote topology, external DbConnection/DbTransaction and Npgsql-only signatures require provider-neutral equivalents or an explicit scope decision; no silent feature drop or fake ADO.NET adapters. Native engine concurrency is a real architectural constraint, not merely a missing wrapper.

## Version and extension gates

- Pin the proven PostgreSQL 17.5 source initially. For each engine upgrade, rerun native build, host-state, persistence, type/protocol, extension tests. The build lock is not a promise of later engine compatibility.
- Version gates on the pinned 17.5 engine: filtered aggregates require 9.4; array_sort and UUIDv7 require explicit 18+; array_reverse is rejected. Preserve those semantics instead of claiming blanket feature support.
- Features gated at 19+ (window null treatment, temporal random, TID accessors, error_on_null, ON CONFLICT DO SELECT, range_minus_multi/multirange_minus_multi table functions and native JSON COPY including FORCE_ARRAY) must not be advertised by the 17.5 engine. Other feature gates must be checked against the actual engine version.
- Check COPY text/CSV options, row-image RETURNING, EXPLAIN options, query advice, new CRC functions and related versioned features against the actual engine. Do not infer availability from test names.
- pgvector, pgcrypto and other extensions require matching native builds, catalog/codec discovery and tests. The mere presence of extension SQL files is not a capability claim. Consumer extension files may be hash-verified and staged into the runtime layout by the managed Open overload, but that staging alone is not a loading capability claim; native acceptance per RID remains required (Linux: staged-identity acceptance, linked against `libpginline.so`, with live CI proof pending; macOS: staged-identity acceptance authored in the Darwin loader, live proof pending CI restaging/run behind the authored bounded provider export gate (ABI 9); Windows: staged-identity acceptance authored in the Windows loader, live proof pending CI restaging/run behind the authored bounded provider export gate (ABI 9)).
- Upgrade source/patch revisions only after a compatible upstream implementation is selected. Track version-specific gaps in #22. Do not substitute emulated features without explicit agreement.

## Compatibility and performance

Default ordinary .NET JIT, optional Native AOT with identical managed API and native libraries. Required OS targets are Windows/Linux/macOS. Verify x64/ARM64 coverage and the libc baseline separately. Use LibraryImport, explicit data formats and AOT-safe codecs. No runtime IL generation required by the provider. Keep buffer copies, string conversions and per-row allocations measurable; use bounded streaming and span/memory interfaces only with well-defined lifetimes. Benchmark bind/rebind and row read after correctness. No claim of faster performance than Npgsql or a supported platform without real measurements.

## Acceptance and release discipline

The provider contract is the design baseline for #6 to #22. The Linux x64 JIT package and scalar binding/result baseline are implemented incrementally in 0.1.x; the full target API above remains a roadmap. Broader distribution and platform coverage remain in #21. See [native source build](native-source-build.md) and [host-state audit](host-state-audit.md).
