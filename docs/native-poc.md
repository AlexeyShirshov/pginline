# Native PostgreSQL proof of concept

The objective is to validate the native engine with the smallest meaningful scenario: open an initialized database, CREATE TABLE, INSERT 42, SELECT 42, then close. The smoke test also compares pg_backend_pid() with the .NET process ID. No ADO.NET, Npgsql, TCP, WASM or Rust runtime is used.

## Upstream

The experiment consumes the prebuilt position-independent static archive from [pglite-rs engine-06c837c6a303-p3](https://github.com/Midwess/pglite-rs/releases/tag/engine-06c837c6a303-p3), which is built from [postgres-pglite](https://github.com/electric-sql/postgres-pglite) and native embedding patches. The Linux x64 archive SHA-256 is pinned in the smoke script. The transport/startup approach follows the [upstream C smoke test](https://github.com/Midwess/pglite-rs/blob/f1bf157a857fdbf623439da804139d9c6ea37361/native/smoke.c) and Rust engine implementation, with a new C bridge and C# wire-protocol parser. Upstream license terms apply; a license/dependency audit and notice bundle are required before redistribution.

The static archive is linked into libpginline.so. Managed code calls the bridge through LibraryImport. The bridge owns the buffers and calls the engine on the opening thread.

## Explicit limitations

- Linux x64, JIT only for this first integration attempt. Windows, Linux ARM64, macOS and Native AOT remain target requirements, not validated features.
- The smoke script prepares the database using external initdb, which can run a transient bootstrap postgres process. PgInline.Open only opens an already-initialized data directory. No separate process is used for SQL execution. Fully in-process first-time initialization is a separate requirement that remains open.
- Only a single engine lifetime in an isolated host process, on the opening thread. The engine changes process-global environment, cwd, signal handling and other native state; fatal error containment and cleanup are not proven. Do not embed this experiment in a production application.
- Simple query protocol, text results, one row set, small bounded output. No public API stability, async, concurrency, parameters, extensions or pooling.
- No distribution of upstream binaries in the repository. No claim that this integration compiles or passes until the smoke test is actually run.

## Acceptance

The test must run the actual engine and return id = 42, identify itself as PostgreSQL, report the same process ID as the managed host, and exit successfully after shutdown. The ABI-only smoke test is not sufficient. Run from a non-root Linux x64 environment:

```sh
bash scripts/smoke-linux-x64.sh
```
