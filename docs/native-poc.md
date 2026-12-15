# Native PostgreSQL proof of concept

The objective is to validate the native engine with the smallest meaningful scenario: open an initialized database, CREATE TABLE, INSERT 42, SELECT 42, then close. The smoke test also compares pg_backend_pid() with the .NET process ID. No ADO.NET, Npgsql, TCP, WASM or Rust runtime is used.

## Upstream

The original experiment consumed the prebuilt position-independent static archive from [pglite-rs engine-06c837c6a303-p3](https://github.com/Midwess/pglite-rs/releases/tag/engine-06c837c6a303-p3), which is built from [postgres-pglite](https://github.com/electric-sql/postgres-pglite) and native embedding patches. The original PoC archive carried a checksum pin. The 0.1.0 baseline replaces that download with a [pinned source build](native-source-build.md). The transport/startup approach follows the [upstream C smoke test](https://github.com/Midwess/pglite-rs/blob/f1bf157a857fdbf623439da804139d9c6ea37361/native/smoke.c) and Rust engine implementation, with a new C bridge and C# wire-protocol parser. Upstream license terms apply. Redistribution requires a license/dependency audit and a notice bundle.

The build links the static archive into libpginline.so. Managed code calls the bridge through LibraryImport. The bridge owns the buffers and calls the engine on the opening thread.

## Explicit limitations

- Linux x64, JIT only for this first integration attempt. Windows, Linux ARM64, macOS and Native AOT remain target requirements, not validated features.
- The smoke script prepares the database using external initdb, which can run a transient bootstrap postgres process. PgInline.Open only opens an already-initialized data directory. `PgInline.Open` uses no separate process for SQL execution. Fully in-process first-time initialization is a separate requirement that remains open.
- Only a single engine lifetime in an isolated host process, on the opening thread. The engine changes process-global environment, cwd, signal handling and other native state; fatal error containment and cleanup are not proven. Do not embed this experiment in a production application.
- Simple query protocol, text results, one row set, small bounded output. No public API stability, async, concurrency, parameters, extensions or pooling.
- No distribution of upstream binaries in the repository. The original PoC passed Linux x64 JIT CI. Verify the source-built regression suite independently.

## Acceptance

The test must run the actual engine and return id = 42, identify itself as PostgreSQL, report the same process ID as the managed host, exit successfully after shutdown, and read the row in a fresh host. The new baseline also checks text/NULL/empty results, process tracing and host-state probes. The ABI-only smoke test is not sufficient. Run from a non-root Linux x64 environment:

```sh
bash scripts/smoke-linux-x64.sh
```
