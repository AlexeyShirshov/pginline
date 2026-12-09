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

## 0.1.8 private Darwin pathname routing

The original archive and build tools stay untouched. Both real CI archive inventories show the same reviewed path operations, with Darwin ABI spelling differences (Intel stat/lstat/opendir INODE64 and realpath DARWIN_EXTSN). LLVM objcopy renames only undefined archive-external pathname references to the explicitly implemented C adapter. The audit rejects missing/unknown variants, unintended definition changes and unexpected undefined-symbol changes, then links the rewritten private archive into the disposable host.

A thread-local logical cwd resolves relative paths to absolute paths before OS calls; there is no process-wide chdir or save/restore fallback. The adapter routes actual open/stdio/directory/stat/access/rename/symlink/readlink operations and preserves relative symlink targets and POSIX traversal semantics. It rejects attempts to redirect standard streams. This is not a filesystem access sandbox and a concurrent external rename of the logical cwd is not supported. The host test independently reads a relative sentinel and verifies real cwd throughout startup, SQL and shutdown. Actual archive call counters must show private cwd changes, relative paths, file opens and directory opens. Both process reopen and the existing SQL assertions remain mandatory.

This increment does not isolate descriptor ownership, non-file handles, environment, process signals, timers, mmap or dynamic extension loading. The residual symbol inventory guides those follow-ups. The existing test PL/pgSQL module still uses the disposable host's export-dynamic boundary. No consumer dylib or macOS RID is advertised. CI must verify the changes on both native architectures.

## Private Darwin resource ownership increment

The actual ARM64 and Intel external symbol inventories from #62 identify close/fclose/closedir/readdir, dup/dup2, pipe, kqueue, socket/accept, shm_open, fcntl, fflush and setvbuf. The same private archive routing now intercepts these along with pathname creators (open/fopen/opendir). A thread-owned registry tracks descriptors, FILE* and DIR*; freopen is allowed only for an owned stream. Cleanup closes only resources recorded in this registry, without scanning the process descriptor table. A capacity probe may duplicate a standard descriptor without taking ownership of its original; dup2 cannot overwrite a foreign descriptor. Global fflush(NULL) is blocked, and only explicit stdout/stderr diagnostic flushes are allowed. The fcntl adapter supports the reviewed no-argument and integer commands, not arbitrary variadic requests. Unknown creator/transfer imports must be audited.

Both real SQL write/reopen processes keep foreign host resources alive throughout startup, execution and shutdown. Direct calls to the same redirected functions must reject foreign fd/stream/directory close, dup/dup2, fcntl, buffering and directory iteration. Four deliberately retained engine resources must be released, actual resource totals must balance, and host file/stream/directory operations must still succeed. This is a candidate pending native CI.

This is ownership of the reviewed creators and destructive operations, not a complete descriptor-access sandbox. Read/write, mmap, kqueue events and other non-creating operations, process-global signals/timers/environment and dynamically loaded modules still need audit and isolation. No public dylib or macOS NuGet RID follows from this increment.

## Private Darwin environment, locale and argument state

The actual #63 archive imports include getenv/setenv/unsetenv, environ, setlocale, localeconv, localtime, strftime, getopt and its plain data globals, and _NSGetArgv. These references now route only within the private archive. A single-owner environment vector implements POSIX case-sensitive names and overwrite/unset without inheriting host variables. C/POSIX locale is selected with uselocale and restored on the owner thread; unsupported global locale changes are rejected. localeconv_l/strftime_l explicitly use the private locale, and the libc localtime used for localized date-name formatting returns worker-local UTC. PostgreSQL SQL timezone handling is unchanged.

A Darwin-only source patch guards embedded save_ps_display_args so it cannot relocate host environ or replace the actual process argv pointer. Standalone build tools retain their original behavior. The residual _NSGetArgv import returns a private slot. PostgreSQL's own pinned getopt.c is separately compiled with renamed parser symbols and private data state. No TLS replacement is used for ordinary Mach-O data relocations. The provider remains single-engine.

The native SQL host seeds distinct real host PGUSER, LC_ALL, TZ, locale, argv/environ pointers and getopt state. An independent thread monitors them during actual startup, SQL and shutdown, including locale-aware month formatting, current_user, error recovery and persisted reopen. Private environment counters and owner locale restoration are required in both architectures. CI must verify this increment. Process signals, timers, umask, fork/exit handling, mapped-memory ownership and dynamic extension isolation remain outstanding. No macOS consumer dylib or package is advertised.
