# PgInline

Native in-process PostgreSQL for .NET, with the original PostgreSQL 17.5 C engine embedded in the application process. No separate database server, Docker, TCP connection, ADO.NET, Npgsql, WebAssembly or Rust runtime.

**Status:** Experimental preview: Linux x64/ARM64, Windows x64 and macOS x64/ARM64 (0.1.8 preview). Not production-ready. The standalone release requires the full native and installed-package CI gates on every advertised RID.

## Requirements

- Linux x64 or ARM64 with glibc 2.39 or later (Ubuntu 24.04 is the CI reference), Linux kernel 5.9+ and a filesystem supporting atomic rename and directory fsync. The host must permit private native-thread filesystem and file-descriptor tables.
- Windows x64 on a local fixed drive (Windows Server 2022 is the CI reference). Windows preview path roots are limited to 700 UTF-8 bytes; no UNC/reparse-point database directories.
- macOS 13.0+ on native Apple Silicon or Intel (macOS 15 is the CI reference). Local filesystem, 700 UTF-8-byte path limit; consumer extension files can be staged by the managed API; the macOS loader's staged-identity acceptance for a consumer `.dylib` is authored with the bounded provider export gate at ABI 9 and live proof pending CI restaging/run (see below), unstaged loads remain rejected, and there are no parallel backend workers. Ordinary ad-hoc signed hosts are tested, not hardened/notarized app bundles.
- .NET 10 or .NET 11, regular JIT by default; Native AOT is optional. On Linux install the system zlib shared library (`zlib1g` on Ubuntu).
- Run as an unprivileged user with a writable data directory. Windows ARM64, musl, loading of unstaged consumer extensions (native acceptance, see below), and single-file packaging are not supported by this candidate.

## Install

For this preview, once [PgInline 0.1.8](https://www.nuget.org/packages/PgInline/0.1.8) has been published, install or update it in a .NET 10 project:

```bash
dotnet add package PgInline --version 0.1.8
```

See the [GitHub releases](https://github.com/AlexeyShirshov/pginline/releases) for exact versions and update commands. The package includes native Linux x64, Linux ARM64, Windows x64, macOS Intel x64 and macOS ARM64 engines, PostgreSQL runtime resources, the clean cluster template and third-party notices. No native compiler or PostgreSQL installation is required by the consumer.

## Quick start

```csharp
using PgInline;
using Engine = PgInline.PgInline;

using var db = Engine.Open("./data");
db.Execute("CREATE TABLE IF NOT EXISTS example (id int PRIMARY KEY)");
db.Execute("INSERT INTO example VALUES ($1) ON CONFLICT DO NOTHING", PgParameter.Int32(42));
using var statement = db.Prepare("SELECT id FROM example WHERE id=$1", PgType.Int32);
var result = statement.Query(PgParameter.Int32(42));
Console.WriteLine(result.Get<int>(0, 0)); // 42
```

`PgInline.Open` initializes a missing or empty data directory inside the application by copying the packaged, matching clean catalog template and assigning an independent cluster identity. No runtime initdb or postgres executable is launched. Existing compatible clusters are not reinitialized. Package runtime resources resolve automatically from the application output; no environment variables are required.

Recoverable PostgreSQL errors expose SQLSTATE and diagnostic fields:

```csharp
using PgInline;

try
{
    db.Execute("SELEC 1");
}
catch (PgSqlException ex)
{
    Console.WriteLine(ex.SqlState);
    Console.WriteLine(ex.Message);
}
```

## Transactions and async streaming

~~~csharp
await using (var tx = await db.BeginTransactionAsync())
{
    await tx.SavepointAsync("before_insert");
    await tx.ExecuteAsync("INSERT INTO example VALUES ($1) ON CONFLICT DO NOTHING",
        default, PgParameter.Int32(43));
    await tx.CommitAsync();
}

await using (var reader = await db.OpenReaderAsync("SELECT id FROM example ORDER BY id"))
{
    while (await reader.ReadAsync())
        Console.WriteLine(reader.Get<int>(0));
}

var options = new PgCommandOptions(Timeout: TimeSpan.FromSeconds(5));
var count = await db.ScalarAsync<long>("SELECT count(*) FROM example", options);
~~~

See [transactions, async and streaming](docs/transactions-async-streaming.md) for session ownership, cooperative cancellation, timeouts, multiple results and disposal.

## Complex types and ordered batches

~~~csharp
var intArray = PgCodecs.Array(db.GetTypeInfo("integer[]"), PgCodecs.Int32);
var ids = intArray.Bind(PgArray<int>.Vector(42, 43, PgValue<int>.Null));

var batch = await db.ExecuteBatchAsync(new PgBatchCommand[]
{
    new("INSERT INTO example VALUES ($1) ON CONFLICT DO NOTHING", PgParameter.Int32(44)),
    new("SELECT id FROM example WHERE id = ANY($1) ORDER BY id", ids)
});

Console.WriteLine(batch.Results[0].AffectedRows);
Console.WriteLine(batch.Results[1].Rows.Count);
~~~

Complex codecs compose with native positional bindings and typed readers: JSON/JSONB, enum/domain, rectangular arrays with lower bounds and SQL NULL elements, ranges/multiranges, composites and explicitly mapped records. Type identity is discovered from the current database catalog. Batch execution is atomic by default (transaction or savepoint); sequential mode retains completed command outcomes on failure. Native CALL output rows use ordinary typed results. See [complex types, batches and procedures](docs/complex-types-batches.md).

## Native bulk COPY and pgvector

~~~csharp
db.Execute("CREATE EXTENSION IF NOT EXISTS vector");
db.Execute("CREATE TABLE IF NOT EXISTS embeddings(id int, embedding vector(3))");

var vector = PgCodecs.Vector(db.GetTypeInfo("vector"));
await db.CopyBinaryAsync("COPY embeddings FROM STDIN (FORMAT binary)",
    new uint[] { (uint)PgType.Int32, vector.TypeOid },
    new PgParameter[][] {
        [PgParameter.Int32(1), vector.Bind([1f, 2f, 3f])]
    });

var nearest = db.Query(
    "SELECT id FROM embeddings ORDER BY embedding <-> $1 LIMIT 1",
    vector.Bind([1f, 2f, 3f]));
~~~

The package ships the pinned pgvector 0.8.2 extension, including HNSW and IVFFlat. Native COPY FROM/TO supports binary, text and CSV streams; the typed binary importer validates target OIDs and encodes rows lazily. See [COPY and pgvector](docs/copy-and-pgvector.md) for cancellation, stream ownership, version limits and codec examples.

## Consumer-supplied extensions (managed staging)

The overload `PgInline.Open(dataDirectory, runtimeDirectory, extensions)` accepts an explicit, hash-pinned set of consumer files — there is no auto-discovery and no network access. Each `PgConsumerExtensionFile` declares a source path, a destination file name, a kind (`Library`, `Control`, or `Sql`), and the expected SHA-256 of its bytes:

~~~csharp
using System.Security.Cryptography;
using PgInline;

static string Sha256(string path) =>
    Convert.ToHexString(SHA256.HashData(File.OpenRead(path))).ToLowerInvariant();

var set = new PgConsumerExtensionSet([
    new PgConsumerExtensionFile("/path/to/myext.so", "myext.so", PgConsumerExtensionFileKind.Library, Sha256("/path/to/myext.so")),
    new PgConsumerExtensionFile("/path/to/myext.control", "myext.control", PgConsumerExtensionFileKind.Control, Sha256("/path/to/myext.control")),
    new PgConsumerExtensionFile("/path/to/myext--1.0.sql", "myext--1.0.sql", PgConsumerExtensionFileKind.Sql, Sha256("/path/to/myext--1.0.sql")),
]);
using var db = PgInline.PgInline.Open("./data", null, set);
~~~

On every such Open — including an existing cluster — the declared files are verified and staged before the native engine starts: libraries into `lib/postgresql` and control/SQL files into `share/postgresql/extension` of the resolved runtime, copies pass through a temporary file in the destination directory and are hash-checked again after placement, previously staged files for the same data/runtime directories that are not in the new set are removed, and one managed `dynamic_library_path` line (`$libdir`, the runtime library directory, and any pre-existing entries, without duplicates) is written to `postgresql.conf` in the data directory. Repeating the same set is idempotent. Files PgInline did not stage are never deleted, bundled extension files cannot be shadowed by a consumer file name, and any missing source, hash mismatch, unsafe destination, or unwritable target fails the Open before native startup. An empty set removes the previously staged files and the managed configuration line. The shipped runtime manifest (schema 1) is unchanged; staged files are tracked in `.pginline-consumer-extensions.json` in the data directory. The legacy `Open(dataDirectory, runtimeDirectory?)` signature is unchanged and performs no consumer staging.

Trust warning: a consumer library (`.so`/`.dylib`/`.dll`) is native code running in your process if the engine loads it. Only stage trusted files whose SHA-256 you verified out of band; PgInline is not a sandbox for them.

Native acceptance on Linux is staged-only: the engine loads a consumer library only when its canonical path lies directly in the runtime `lib/postgresql` directory and that exact relative path is recorded in the staging tracking record for this data directory (hash verification happened during staging; loaded code is not sandboxed). The reviewed bundled `plpgsql`/`vector` modules keep their previous path. Any other load — a file manually placed in `lib/postgresql`, an absolute path outside staging, or `LOAD '$libdir/<name>'` without staging for this data directory — is rejected before loading. On Linux a consumer `.so` must also be linked against `libpginline.so` (`DT_NEEDED`, like the bundled vector/plpgsql relinks), because backend symbols are private to the embedded engine instance; a stock PostgreSQL-module build with no backend link fails closed at load. The Windows loader now has the analogous staged-identity path for a consumer `.dll` (canonical path directly in the runtime `lib/postgresql` plus the tracking record for this data directory, with symbol lookup bound to the accepted module's handle), authored in step C with the step D bounded generated PG export gate at ABI 9 (a consumer `.dll` links the provider import library for `pginline_native.dll`); live proof is CI-pending restaging/run on that gated surface. Unstaged Windows loads remain rejected before loading, and the bundled `plpgsql`/`vector` modules keep their previous static path. The macOS Darwin loader now has the analogous staged-identity path for a consumer `.dylib` (canonical path directly in the runtime `lib/postgresql` plus the tracking record for this data directory, with symbol lookup bound to the accepted module's own handle), authored in step B with the step D bounded generated PG export gate at ABI 9 (a consumer `.dylib` links `libpginline.dylib`); live proof is CI-pending restaging/run on that gated surface. Unstaged macOS loads remain rejected before loading, and the bundled `plpgsql`/`vector` modules keep their previous static path. End-to-end live proof of the Linux acceptance runs in CI (authored test fixture) and is not asserted by staging alone; treat `CREATE EXTENSION` for a consumer extension as unproven until the CI gate for your RID passes.

## Native AOT validation (0.1.8)

The release candidate requires native execution of the installed multi-RID NuGet package under JIT and Native AOT on Linux x64/ARM64, Windows x64, and macOS x64/ARM64. JIT remains the default. Each architecture must pass its own CI gate. The verified [candidate run](https://github.com/AlexeyShirshov/pginline/actions/runs/48477131492) also passed all ten installed JIT/AOT combinations of the 17-case SQL differential fixture against stock PostgreSQL 17.5. This does not establish exhaustive SQL parity; publication still requires the exact release commit to pass. See [runtime and regression validation](docs/runtime-validation.md).

## Current limitations

One native engine lifetime per process. On the default path the engine has one shared session: sync and async commands share a FIFO dispatcher and a dedicated native worker, and transactions begun on `PgInline` belong to that default session, not a caller thread. With the gated Linux child transport (`PGINLINE_SPAWN_CHILD_PROTOTYPE=1`), `PgInline.OpenSession()` additionally provides independent sessions with isolated transaction state (at most 5 connections including the default; buffered commands are serialized per session and run concurrently across gated sessions) — live validation is pending per-RID CI and Windows remains gated off. A streaming reader reserves its session until drained or disposed. Dispose closes the lifetime and an independent process can reopen persisted data. After a deterministic clean disposal (Dispose or DisposeAsync), a later lifetime in the same process may reopen the same data directory as well as a different one; while a lifetime is active, or after a failed startup or poisoned close, reopening fails closed and the host process must restart. Binary query result formats can be requested with <c>PgCommandOptions.ResultFormat</c> and decode for the scalar, temporal and vector types that have binary codecs; other types refuse explicitly in binary mode. COPY supports STDIN/STDOUT streams (not server files or PROGRAM); only PL/pgSQL and pgvector are reviewed bundled extensions. Consumer-supplied extension files can be declared and staged by the managed Open overload described above; Linux native acceptance of staged libraries is staged-only (see above) with live CI proof pending; macOS staged acceptance is authored on the same identity rule with the bounded provider export gate at ABI 9 and live proof pending CI restaging/run; Windows staged acceptance is authored on the same identity rule with the bounded provider export gate at ABI 9 and live proof pending CI restaging/run. Complex codecs bind in text (custom binary parameter encoders are supported); in binary result mode arrays, ranges, multiranges and composites decode through their PgCodecs codecs to the same values as the text codecs — including nested combinations — while enum/domain types decode through a managed catalog mapping (production: text pg_catalog fetch on the buffered path, cached per engine lifetime; streaming uses mappings already cached in the lifetime or refuses explicitly; an incomplete catalog refuses) and custom codecs without a binary decoder refuse explicitly (JSON/JSONB decode from their binary UTF-8, versioned-for-JSONB, form). Buffered queries retain the 16 MiB request/response cap; the reader streams bounded transport chunks without that aggregate response cap, materializes one row at a time on the buffered row path, and streams individual fields via `ReadFieldChunk` without row-sized allocations. Cancellation and command timeouts are cooperative, not hard deadlines; uninterruptible native code can delay recovery. See [parameters and typed results](docs/parameters-and-results.md) for supported scalar codecs and precision limits. Native PANIC, abort and hardware faults are not safely recoverable. This is not a security sandbox for hostile SQL.

See [initialization and lifecycle](https://github.com/AlexeyShirshov/pginline/blob/main/docs/bootstrap-lifecycle.md), [native ABI](https://github.com/AlexeyShirshov/pginline/blob/main/docs/native-abi.md) and [architecture](https://github.com/AlexeyShirshov/pginline/blob/main/docs/architecture.md).

## Build from source

See the [native source build](https://github.com/AlexeyShirshov/pginline/blob/main/docs/native-source-build.md). The CI path builds pinned PostgreSQL and native C embedding patches, prepares the template at build time, verifies SQL and host isolation, packs the native assets and tests installation in a separate clean .NET consumer.

```bash
bash scripts/build-native-linux.sh artifacts/native-local
bash scripts/smoke-linux.sh artifacts/native-local
# On a packaging host, collect the tested package/ directory from each real RID runner
# under artifacts/combined/<rid> for linux-x64, linux-arm64, win-x64,
# osx-x64 and osx-arm64. The historical pack-linux.sh name is retained.
bash scripts/pack-linux.sh artifacts/combined 0.1.8 artifacts/nupkgs
bash scripts/smoke-nuget-linux.sh artifacts/nupkgs 0.1.8
```

## License

PgInline's own source is licensed under the [MIT License](https://github.com/AlexeyShirshov/pginline/blob/main/LICENSE). Bundled PostgreSQL, pglite-rs and pgvector components retain their own licenses. The package includes original license notices and source/build provenance. See the [NuGet release workflow](https://github.com/AlexeyShirshov/pginline/blob/main/docs/nuget-publishing.md).
