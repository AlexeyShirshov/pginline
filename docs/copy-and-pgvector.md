# Native COPY, bulk import and pgvector: 0.1.6

## COPY FROM/TO streaming

~~~csharp
using var csv = File.OpenRead("items.csv");
var imported = await db.CopyFromAsync(
    "COPY items FROM STDIN (FORMAT csv, HEADER true)", csv,
    new PgCommandOptions(cancellationToken, TimeSpan.FromMinutes(2)));

using var output = File.Create("items-export.csv");
var exported = await db.CopyToAsync(
    "COPY (SELECT * FROM items ORDER BY id) TO STDOUT (FORMAT csv, HEADER true)", output);
Console.WriteLine(exported.Rows);
~~~

CopyFrom/CopyFromAsync and CopyTo/CopyToAsync exist on the database and transaction handles. The SQL must contain exactly one matching native COPY FROM STDIN or COPY TO STDOUT statement. Do not pass server file paths, PROGRAM, unrelated statements or COPY through Query/Execute or a batch member. PostgreSQL parses and executes the command, validates options and produces the actual COPY row count. The raw Stream APIs accept the exact payload selected by SQL (binary, text or CSV); the caller controls the byte encoding, header, quoting, delimiter, NULL representation and stream position. The provider does not close, rewind or flush the caller's streams.

The native worker produces output through its existing 256 KiB ring and receives one demand-driven CopyData frame of at most 64 KiB. Both application I/O callbacks run on the interop dispatcher, never on PostgreSQL's worker. COPY TO strips wire framing and writes payload chunks to the destination. COPY FROM wraps source chunks into native frontend messages. The complete operation is one FIFO entry; no other managed command can interleave with it. No aggregate 16 MiB transfer limit applies. PostgreSQL's own per-row memory and protocol limits apply.

PgCopyResult contains Rows (native CommandComplete count), BytesTransferred, Format, ColumnCount and CommandTag. Optional IProgress<long> receives cumulative payload bytes, not a commit notification or an estimate of rows. A synchronous callback or custom Stream/enumerator must not reenter the same session. Use cancellation-aware streams; synchronous application code that ignores cancellation can delay recovery.

## Typed binary COPY FROM

~~~csharp
var imported = await db.CopyBinaryAsync(
    "COPY items(id,label,amount) FROM STDIN (FORMAT binary)",
    new uint[] { (uint)PgType.Int32, (uint)PgType.Text, (uint)PgType.Numeric },
    Enumerable.Range(1, 100000).Select(id => new[]
    {
        PgParameter.Int32(id),
        PgParameter.Text("item-" + id),
        PgParameter.Numeric(12.345m)
    }));
~~~

The column OIDs must match the actual target columns in COPY order, including user-defined OIDs. The native engine checks the format, column count and each real target OID before asking for source data. The provider generates PostgreSQL's binary header, row/field lengths, NULL markers and trailer lazily. Input is an IEnumerable<PgParameter[]> enumerated on the interop dispatcher. The provider encodes parameters one row at a time (16 MiB maximum encoded row for this helper). Use explicit typed NULL parameters, not C# null elements. Existing binary scalar parameter factories and any explicit binary codec can be used, including vectors. UTF-8 text/varchar/bpchar/json, jsonb versioned binary, and exact finite CLR decimal numeric base-10000 encoding are also supported. Supply other text-only parameter formats with an explicit matching binary codec, or use the raw text/CSV API. There is no implicit text-to-binary coercion for arbitrary PostgreSQL types.

A source enumerator or stream error sends CopyFail; native SQL errors stop the import and PostgreSQL rolls back the statement. In an explicit transaction, failure retains the native I/T/E transaction status. Use rollback or rollback to a savepoint after failure. The provider preserves the original source error when the backend returns query-canceled. Destination I/O failure requests cooperative cancellation and drains/discards the remaining protocol. A destination can already contain partial output; the provider does not undo external writes. Use temporary output files and rename after success if atomic file publication is required.

PgCommandOptions cancellation covers queuing, execution and cooperative application stream I/O. Timeout starts when dispatched and covers the COPY operation. Cancellation uses the existing native request ID and worker-safe interrupt mechanism; the importer can send CopyFail when cancellation interrupts a source read. Successful completion can win a late cancellation, and external effects are not guaranteed rolled back. Session disposal cancels queued/running COPY and closes after native recovery. No background postgres process, psql, Npgsql, network transport or ADO.NET is involved.

PostgreSQL 17.5 supports binary, text and CSV, HEADER/HEADER MATCH, delimiter/NULL/quote/escape and supported native conversion options including ON_ERROR ignore for text/CSV. REJECT_LIMIT is not available in this engine; native JSON COPY and FORCE_ARRAY are not advertised. Use SQL queries plus ordinary COPY when appropriate; do not claim support for later-version syntax.

## Bundled pgvector 0.8.2

The Linux x64 package contains the pinned pgvector module and SQL resources, built from source against the exact embedded PostgreSQL headers. The loader keeps it local and linked to the same private libpginline.so; no second PostgreSQL installation is loaded. It is not preinstalled in the clean catalog seed. Enable it explicitly in the current database:

~~~csharp
db.Execute("CREATE EXTENSION IF NOT EXISTS vector");
var extension = db.GetExtensions().Single(x => x.Name == "vector");
var vector = PgCodecs.Vector(db.GetTypeInfo("vector"));

db.Execute("CREATE TABLE IF NOT EXISTS items(id int PRIMARY KEY, embedding vector(3))");
db.Execute("INSERT INTO items VALUES($1,$2) ON CONFLICT DO NOTHING",
    PgParameter.Int32(42), vector.Bind([1f, 2f, 3f]));
db.Execute("CREATE INDEX IF NOT EXISTS items_hnsw ON items USING hnsw(embedding vector_l2_ops)");

var result = db.Query("SELECT id,embedding FROM items ORDER BY embedding <-> $1 LIMIT 5",
    vector.Bind([1f, 2f, 3f]));
float[] embedding = result.Get(0, 1, vector);
~~~

GetExtensions/GetExtensionsAsync queries native pg_available_extensions, reporting default and installed versions and whether the extension is reviewed by this package. The supported bundled extensions are PL/pgSQL and pgvector 0.8.2. pgcrypto is not bundled or validated (requires a separate OpenSSL-enabled native build and dependency/license/host-isolation audit); background workers and parallel index building are not supported. Consumer-supplied extension files can be hash-verified and staged into the runtime layout through the managed consumer-extension Open overload (see the README). On Linux the native engine accepts a staged library only by staged identity (canonical path in the runtime `lib/postgresql` plus the tracking record for the data directory; the library must be linked against `libpginline.so`), with live CI proof pending; on macOS the Darwin loader applies the same staged-identity rule to a consumer `.dylib` (authored; live proof pending CI restaging/run behind the authored bounded provider export gate (ABI 9), unstaged loads rejected), and on Windows the Windows loader applies the same staged-identity rule to a consumer `.dll` (authored; live proof pending CI restaging/run behind the authored bounded provider export gate (ABI 9), unstaged loads rejected). The build compiles the reviewed vector binary without host-specific -march=native and keeps PostgreSQL parallel worker counts at zero.

| Type | CLR and codec |
|---|---|
| vector | float[], PgCodecs.Vector |
| halfvec | Half[], PgCodecs.HalfVector |
| sparsevec | PgSparseVector (logical dimension, sorted zero-based nonzero indices and float values), PgCodecs.SparseVector |
| bit / varbit | string of 0/1, PgCodecs.BitVector |

Discover each actual OID using GetTypeInfo in the target database after CREATE EXTENSION. Vector, halfvec and sparsevec use their reviewed native binary input format and canonical text results; bit/varbit use PostgreSQL's packed binary input and text output. Dense vector dimensions are 1..16000; sparse vectors use 1..1,000,000,000 logical dimensions with at most 16,000 sorted unique finite nonzero elements. PostgreSQL/pgvector enforces the SQL typmod and index-specific dimension limits. Arrays compose with PgCodecs.Array and discovered array OIDs, using nested PostgreSQL type text. Sparse SQL text indices are one-based; the CLR/binary representation is zero-based. The codecs reject NaN, infinity and invalid bit strings. Raw unknown OIDs retain GetText support. The provider uses native HNSW/IVFFlat access methods and pgvector distance operators, not managed approximations.

## Verification

ABI v7 requires the matching managed/native/runtime payload. CI verifies the pinned module's private loader scope and package assets/license, native C callback affinity, binary scalar/vector bulk import and raw binary export/import, transfers larger than 16 MiB, CSV/header/NULL/ON_ERROR, failed column validation before reading input, transaction rollback, source/destination failures, queued/running cancellation and subsequent commands. Native index plans and nearest-neighbor results are checked for HNSW and IVFFlat before and after independent process reopen. The installed-package consumer independently creates and uses the extension and COPY. Earlier regression gates remain mandatory.

Native AOT execution, additional operating systems, pgcrypto's separate OpenSSL-enabled native build, native acceptance of consumer-staged extension libraries, binary query result formats, version-gated COPY options remain separate work. CI is the acceptance authority.
