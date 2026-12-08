# Windows native port: foundation and acceptance boundary

This is the second increment of milestone 0.1.8, after the verified Linux x64 and ARM64 Native AOT work in PR #51. It does **not** make the Windows runtime identifier available to NuGet consumers or claim that #17 is complete.

## What this increment builds and tests

The pinned source recipe already contains a MinGW/UCRT64 Windows backend path. The Windows CI job checks out both exact source revisions from native/upstream.lock, verifies the gitlink, applies the same local patches and the reviewed upstream patches, and compiles PostgreSQL 17.5, its matching resources and the native libpglite archive. No prebuilt engine or Rust is required. The C probes execute on a real Windows x64 runner, not WSL or a Linux cross-compile.

The internal win_files layer holds a logical, owner-thread directory and tracks only the Win32 handles and CRT descriptors opened or duplicated through that context. UTF-8 paths become UTF-16 absolute paths; relative paths resolve against the stored directory, not the process cwd. Ambiguous drive-relative paths, device namespaces, malformed UTF-8, wildcard/ADS syntax and final-component reparse points in the Win32 handle opener are rejected. The layer does not call SetCurrentDirectory or enumerate/close arbitrary process handles. The CRT adapter is a starting point for integrating PostgreSQL's own pgwin32_open semantics; it is not yet a replacement for every PG file primitive.

The native Windows seed-preparation component reuses the same PostgreSQL control and WAL-format validation as Linux in seed_format.h. It validates a clean private template's marker, absence of postmaster.pid, control version/catalog/layout/CRC and matching WAL headers, obtains random identity/nonce using BCryptGenRandom, updates the actual WAL long-page system identifiers and control CRC, and flushes modified files. Opened directories remain held without delete sharing until preparation is finished. This assumes a private staging tree controlled by the caller; it is not a filesystem sandbox or a repair API. The caller must discard the whole staging tree on failure. Final-component reparse checks do not protect against a hostile actor mutating arbitrary ancestor paths. The secure Windows staging ACL and no-replace durable publication remain separate work.

The Windows C smoke checks:
- A worker's logical directory and Unicode file operations while another thread changes the host cwd.
- Refusal to close, duplicate or read caller-owned resources or use a context from the wrong thread.
- Cleanup of deliberately retained engine-owned handles/descriptors, preserving caller files.
- Two copies of a real clean initdb template have distinct system identifiers, the original is unchanged, pg_controldata accepts their checksums, and the matching standalone backend accepts the rewritten seed and persists a table across independent process opens.
- Missing marker, live-cluster marker and corrupted control inputs are rejected.
- The native archive links to a separate disposable C executable and executes PostgreSQL in that executable's own process: version 17.5, backend PID, expected seed identity, CREATE/INSERT/SELECT, shutdown and persistence on independent process reopen.

The standalone postgres executable and the archive probe are **CI tests only**. The archive probe still uses the upstream process-global startup/teardown contract. It is not a host-safe provider and does not get packaged, loaded by CLR, or exposed as PgInline.Open. Its successful result is evidence of native engine feasibility, not evidence that the final Windows isolation boundary works.

## What remains before publishing a Windows RID

The actual provider must integrate the path and ownership context into every reviewed PostgreSQL filesystem/CRT/native-handle path (including pgwin32_open/stat, stdio, directory enumeration, shared memory, latch/event, cleanup and extensions). Audit actual imports and indirect function pointers; preserve PostgreSQL sharing and retry semantics. The provider may not use process-wide chdir/restore, indiscriminate handle closing, global environment/locale/exception-handler changes or external server fallback. The host signal/timer and error-trampoline paths need Windows-specific review and tests. PL/pgSQL and pgvector must resolve to the same engine, without accidental process-global DLL registration. Windows UTF-16 bootstrap publication, data locking, manifests/ABI/PE/asset selection, full C and managed JIT/AOT tests and exact installed-package consumer tests on real Windows runners are still required.

Linux CI and release gates are unchanged. The Windows foundation CI is intentionally separate from published-RID readiness. No automatic release or issue closure occurs from this work branch. macOS #18 and Nextorm integration #21/#22 remain open. See [runtime validation](runtime-validation.md) for the other boundaries.
