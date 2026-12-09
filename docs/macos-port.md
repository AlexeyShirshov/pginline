# macOS native port — first 0.1.8 increment

Tracks #18. After the verified Windows x64 NuGet increment, this begins the Darwin port on both actual Apple Silicon and Intel hosts. The pinned upstream build supports Darwin's Apple libtool and Mach-O archives. This increment reuses that source recipe, not downloaded binaries or Rust, and applies the same PgInline patches as the other platforms.

## Native source and SQL acceptance

On a non-root macOS host with Xcode command-line tools, Git, Python 3, Bison and Flex:

~~~bash
bash scripts/build-native-macos-port.sh osx-arm64 artifacts/macos-port
bash scripts/smoke-macos-port.sh artifacts/macos-port
~~~

Use osx-x64 on Intel. The workflow rejects mismatched architectures and Rosetta. It records compiler/SDK, source pins, patch hashes, native archive/host hashes, Mach-O headers, dynamic dependencies, exports and the archive undefined-symbol inventory. The linked executable must run PostgreSQL 17.5 in its own PID, check the cluster system identifier, execute DDL, Unicode DML, PL/pgSQL, unique-violation recovery and relative PostgreSQL file reads, shut down cleanly and reopen the same persisted database in a second independent process. Only the test harness runs initdb before native host execution; it does not launch a database server.

## Acceptance boundary

This is a **disposable feasibility executable**, not a loadable libpginline.dylib or a managed provider. Upstream process-global startup/teardown is still unsafe for a general multithreaded host. Mach-O force_load and export_dynamic are used for this test executable only, not as a production export policy. Do not load this archive into CLR or promote the executable into a runtime asset.

Next increments must isolate actual backend file paths and descriptor/stream ownership, audit Mach-O symbol routing, provide engine-private environment, locale, signals/timers and kernel resources, support secure no-replace bootstrap and crash recovery, integrate the common ABI and reviewed extension loader/pgvector, and pass native JIT and Native AOT host-state/installed-package tests on both architectures. No process-wide chdir/restore, external database server or WASM fallback is permitted for the consumer provider. The audit inventory is not proof of isolation.

The macOS foundation workflow is an intermediate gate, separate from the existing three-RID package. Linux and Windows release gates remain intact. No macOS RID is advertised or packaged and #18 remains open. CI must pass before counting this increment as verified. See [runtime validation](runtime-validation.md).
