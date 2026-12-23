# Architecture

## Requirements

- Embed the original native PostgreSQL engine within the application process.
- Default to regular .NET JIT execution; support Native AOT without a separate managed implementation.
- Target Windows, Linux and macOS.
- No separate database server, TCP transport, Docker, WASM or JavaScript/Rust runtime.
- Own managed API; ADO.NET is out of scope.

## Layers

```text
.NET application (JIT / Native AOT)
    PgInline managed API
        Internal LibraryImport bindings
            Stable native C ABI
                PostgreSQL engine (C)
                    Operating system
```

The C ABI and engine are intended to reside in one shared library per platform, subject to upstream build constraints. The C boundary owns native allocations and error handling. PostgreSQL error jumps must never cross managed frames. Investigate engine lifecycle, thread affinity, global state, fatal errors, initialization, persistence and extension loading before you promise isolation or multiple instances.

## Platform targets

Windows x64/ARM64, Linux x64/ARM64 and macOS x64/ARM64 are proposed targets. The design requires Windows, Linux and macOS. Architecture coverage and Linux libc variants remain unverified.

NuGet runtime-specific assets distribute the native binaries. Native AOT may use the same shared libraries. Static linking is not required.

## Implementation milestones

1. Build and load the native ABI probe on all target operating systems, using both JIT and Native AOT.
2. Select and pin the upstream PostgreSQL source and native embedding patches; review licenses and dependencies.
3. Build the actual PostgreSQL engine as a shared library, initialize a database and execute a minimal SQL query entirely in-process.
4. Define the C ABI for query execution, results, errors, memory ownership and engine shutdown. Validate lifecycle limitations before fixing the public API.
5. Add the managed API, parameterized queries, transactions, persistence and integration tests.
6. Validate platform matrix, packaging and extension compatibility (including pgvector).

The default scaffold implements the ABI probe. [native-poc.md](native-poc.md) describes a separate experimental Linux x64 engine-enabled build and a minimal managed query API. The original Linux x64 JIT experiment passed in CI. Other documents describe the 0.1.0 source-build baseline, the standalone provider contract, and the host-state audit: [native source build](native-source-build.md), [provider contract](provider-contract.md) and [host-state audit](host-state-audit.md). Other platforms and the future provider API remain unverified.

## ABI v9, host isolation and initialization

See [native ABI v9](native-abi.md) for the single-worker Linux/glibc contract, owned buffers, SQL errors, tested invariants and remaining fatal-path and extension restrictions.

The 0.1.2 candidate adds [in-process template initialization and deterministic single-session lifecycle](bootstrap-lifecycle.md) and a Linux x64 NuGet package. 0.1.3 adds native extended-query parameter binding, reusable prepared statements and buffered typed scalar results. 0.1.4 adds shared-session transaction objects, a FIFO interop dispatcher, cooperative cancellation and a bounded native ring for sequential streaming. The ring crosses the native worker boundary without running CLR code on that worker. 0.1.5 adds catalog-discovered composable complex codecs and ordered batches guarded by PostgreSQL's raw parse tree; the complete batch is one FIFO operation. Native CALL/function output rows remain ordinary PostgreSQL results. 0.1.6 adds native COPY input demand/response streaming and pinned pgvector 0.8.2, linked to the same private engine as PL/pgSQL. The managed FIFO owns each COPY until its real ReadyForQuery boundary. 0.1.7 adds Linux ARM64 and a single multi-RID NuGet package, with architecture-specific library, resources, seed and manifest selection. Windows and macOS require distinct host-isolation ports. The first 0.1.8 increment adds required installed-package Native AOT execution on both existing Linux targets, executable version gates, public API performance samples and a stock PostgreSQL 17.5 differential fixture. See [runtime validation](runtime-validation.md). Independent `PgSession` support (issue #88) is gated on the Linux child-transport prototype with live validation CI-pending; the default-session behavior described above is unchanged.
