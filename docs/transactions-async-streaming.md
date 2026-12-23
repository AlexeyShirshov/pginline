# Transactions, asynchronous commands and streaming: 0.1.4

## One default session, with gated independent sessions

The engine still supports one native PostgreSQL worker and at most one active engine lifetime per host process; after a clean disposal a further lifetime may start sequentially in the same process using a different data directory or reopening the same data directory whose previous lifetime closed cleanly (while a lifetime is active, or after a failed/poisoned close, reopening fails closed). On the default path there is one shared session (`PgInline` itself) and no connection pool or distributed transactions. With the gated Linux child transport (`PGINLINE_SPAWN_CHILD_PROTOTYPE=1`), `PgInline.OpenSession()` returns independent `PgSession` objects (at most 5 connections including the default session), each with isolated managed transaction state; buffered execution is serialized per session in submission order and runs concurrently across gated sessions (issue #98), while the default session keeps the FIFO dispatcher below. Live per-RID validation of the gated path is CI-pending, and Windows remains gated off. On the default path all public synchronous and asynchronous commands, including prepared statements, share a FIFO. One managed dispatcher thread blocks in interop; async callers receive Tasks and do not allocate a ThreadPool worker per native command on that path (gated session exchanges run the blocking native call on a threadpool thread). Async does not mean simultaneous SQL execution on the default session. Open/bootstrap remains synchronous.

## Transactions

~~~csharp
await using var transaction = await db.BeginTransactionAsync(PgIsolationLevel.Serializable);
await transaction.ExecuteAsync("INSERT INTO items(id) VALUES($1)", default, PgParameter.Int32(1));
await transaction.SavepointAsync("before_change");
await transaction.ExecuteAsync("UPDATE items SET id=$1 WHERE id=$2", default,
    PgParameter.Int32(2), PgParameter.Int32(1));
await transaction.RollbackToAsync("before_change");
await transaction.ReleaseAsync("before_change");
await transaction.CommitAsync();
~~~

BeginTransaction/BeginTransactionAsync support ReadUncommitted (native PostgreSQL semantics), ReadCommitted, RepeatableRead, Serializable and read-only mode. Commit, Rollback, Savepoint, RollbackTo and Release have sync/async forms. The provider quotes savepoint identifiers and limits them to 63 UTF-8 bytes. Dispose rolls back an active handle; disposal after commit or rollback is harmless. The provider rejects nested handles. PostgreSQL ReadyForQuery I/T/E (Idle/Active/Failed) updates TransactionState even after SQL errors; a fatal transport error or session disposal gives Unavailable. A failed transaction cannot be committed through the managed handle; roll back or recover using a savepoint. Raw SQL commands on the same database/prepared statements participate in the same transaction. Coordinate access explicitly; do not mix raw BEGIN/COMMIT/ROLLBACK with managed handles or assume thread-local transactions. Transaction control accepts queued cancellation only. Once dispatched, finish the native boundary and report its real outcome.

## Async and cancellation

~~~csharp
using var cts = new CancellationTokenSource();
var options = new PgCommandOptions(cts.Token, TimeSpan.FromSeconds(5));
var result = await db.QueryAsync("SELECT $1::int + 1", options, PgParameter.Int32(41));
~~~

QueryAsync, ExecuteAsync, ExecuteNonQueryAsync, ScalarAsync, PrepareAsync, prepared execution and async readers use the same FIFO. The dispatcher encodes positional parameters into request bytes and copies them before scheduling. Queued cancellation completes that queued task without executing the SQL; later work is unaffected. Timeout starts when dispatched, not while waiting in the FIFO. Running cancellation is request-scoped and cooperative. The host publishes an ID; only the PostgreSQL worker sets its interrupt flags. The worker checks cancellation at PostgreSQL safe points and private latch waits, with 50 ms internal polling slices. This does not use a process-global signal, SIGALRM or host timer. A PostgreSQL 57014 associated with a cancellation token becomes OperationCanceledException; one associated with the command timeout becomes TimeoutException. Other SQL errors remain PgSqlException. Buffered completion wins over a late cancellation when no 57014 was returned. In an explicit transaction, a cancelled SQL statement usually leaves the transaction Failed; roll back or use a savepoint. No cancellation is a guarantee of rollback or non-commit. Uninterruptible native calls or unsupported extensions may delay cancellation; PostgreSQL's native statement_timeout/lock_timeout timer mechanisms are not enabled.

DisposeAsync stops accepting new work, drains accepted buffered commands, cancels/discards an outstanding reader, then closes the worker. Dispose waits for the same task. An independent process can reopen persisted data. Callers must respect the native fatal-error limitations.

## Sequential reader

~~~csharp
await using var reader = await db.OpenReaderAsync("SELECT id, label FROM items ORDER BY id");
do
{
    while (await reader.ReadAsync())
    {
        int id = reader.Get<int>(reader.GetOrdinal("id"));
        string? label = reader.GetText(1);
    }
} while (await reader.NextResultAsync());
~~~

OpenReader(string)/OpenReaderAsync(string) use simple query protocol and can consume several result sets; overloads with PgCommandOptions and PgParameter values, and prepared statement OpenReader/Async, use extended protocol for one statement. A reader exclusively reserves the session from scheduling until the final ReadyForQuery is consumed or it is disposed. Other commands reject while it owns the session instead of deadlocking on their own reader. It is forward-only. Fields, FieldCount, GetOrdinal, Get<T>, GetNullable<T>, IsNull and GetText expose each result and current row. CommandTag/AffectedRows apply after CommandComplete; DML-only results expose zero columns. NextResult drains unread rows of the current result. The application must consume all results or dispose the reader even if only one result is expected.

The native worker produces wire bytes into a fixed 256 KiB ring; the interop dispatcher copies chunks of at most 64 KiB into a bounded eight-chunk managed channel. Backpressure stops the producer. No CLR callback executes on the isolated native worker, and the transport does not retain the entire result. The buffered row path materializes one row at a time as strings (plus the current frame while decoding); large individual text/bytea values can exceed 16 MiB but on that path still need row-sized managed allocations and are subject to PostgreSQL/CLR per-message and memory limits. `ReadFieldChunk`/`ReadFieldChunkAsync` stream one field's wire bytes in portions of at most one transport chunk without materializing the row. The buffered Query API retains its 16 MiB cap. This is not a server-side cursor with multiple concurrently open portals. The native engine can still allocate sort/hash/materialization memory according to PostgreSQL execution semantics.

Normal early disposal drains the remaining SQL to ReadyForQuery, without promising to suppress side effects of unread statements. It reports SQL errors encountered while draining. Cancel(), cancellation of the command/read token, or timeout stops row delivery, requests cooperative native cancellation, discards bytes while the engine recovers, and releases ownership only after that boundary. The reader can report cancellation even if SQL has already committed; no automatic retry is safe for arbitrary DML. Do not rely on timing to distinguish commit outcomes. Use one reader consumer at a time. Session disposal also cancels an outstanding reader so a backpressured native worker cannot block shutdown.

## Verification and follow-ons

ABI v5 (0.1.4) and later require matched managed/native/runtime assets. CI must execute the real JIT Linux x64 engine tests for transaction state, savepoint rollback, committed persistence, queued/running cancellation, CPU and latch waits, late cancellation, large text/bytea and result sets, multi-result reads, early drain, cancelled reader and pending disposal. A C callback test verifies caller affinity and unchanged host state; the clean NuGet consumer independently uses transaction, async and streaming APIs. The earlier bind, scalar codec, PL/pgSQL, bootstrap, isolation and persistence gates remain mandatory.

No Native AOT execution, hard deadlines for arbitrary native code or additional platforms are claimed. Independent `PgSession` sessions are claimed only for the gated Linux child-transport prototype (see above); their live validation is CI-pending, not established by this document. See the 0.1.6 [COPY and pgvector](copy-and-pgvector.md) for streaming COPY and its cancellation semantics. See the 0.1.5 [complex types and batches](complex-types-batches.md) for the later API. #20 tracks Native AOT validation of these APIs.
