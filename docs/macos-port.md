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

## Private Darwin signals and cooperative statement timers

Actual #64 archive inventories contain sigaction, sigprocmask, kill, raise, setitimer and kevent. Route these only within the private archive. The owner maintains logical signal actions/masks; no real process handler or timer is installed. Nonzero kill/raise are denied except the owner's local SIGURG latch request (no OS signal). The reviewed kqueue latch uses EVFILT_USER rather than observing host SIGURG. The single-owner engine checks its latch in bounded polling slices.

A checked patch to the pinned upstream timer stub preserves standalone behavior and routes embedded calls through the private setitimer adapter. One-shot monotonic deadlines are serviced by the existing cooperative interrupt hook, including latch polling; PostgreSQL's own alarm handler processes timeout reasons. No asynchronous timer thread is needed. Unsupported periodic private timers fail.

The probe keeps a real repeating host SIGALRM timer and host SIGURG handler active, checks actual owner signal masks, denies direct attempts to signal the application, requires SQLSTATE 57014 for pg_sleep and an active aggregate, then runs a normal query. It verifies host timer progress and dispositions across startup, query and shutdown. CI must verify both architectures.

Mapped memory ownership, umask and other process-global calls, extension linkage, bridge and bootstrap remain outstanding. The consumer bridge must compose the timer poll with request-scoped cancellation, not overwrite the hook. No macOS dylib/package claim follows.

The first #65 CI run exposed a missing boundary in the alarm callback: PostgreSQL's own StatementTimeoutHandler and LockTimeoutHandler use kill(MyProcPid, SIGINT), and optionally a process-group kill. The private signal adapter correctly denies those OS-directed requests. The Darwin embedded-only postinit patch now invokes PostgreSQL's original StatementCancelHandler on the owner (die for authentication timeout) instead, preserving timeout indicators and SQLSTATE reporting. Standalone behavior and other-platform sources are unchanged. Both SQL timeout assertions now require the actual statement-timeout message, not merely a generic cancellation. Failure output reports private timer arm/fire/denied/wakeup counters without weakening the gate.

## Private Darwin mapping ownership and remaining process operations

The verified #65 ARM64 and Intel symbol inventories show real mmap and a defined upstream pgl_munmap stub that discards its arguments. The Darwin-only source patch makes the native shim call real munmap, which the private archive redirects to the same owner registry as mmap. Whole mappings and exact lengths are recorded; foreign descriptors, partial unmaps and MAP_FIXED are rejected. Cleanup unmaps retained engine regions without touching host mappings. Standalone tools now perform native unmaps as expected; Linux/Windows and WASM behavior is unchanged.

The archive also routes umask to a private mask initialized to 0077. open/mkdir and fopen creation apply this mask before the OS operation; fopen uses native open and fdopen, not a transient permissive mode or chmod on an existing file. The caller's real umask may further restrict permissions; the embedded engine never changes it. Creating freopen is not supported. The current single-engine port explicitly selects file-backed dynamic_shared_memory_type=mmap and rejects global POSIX shm_open/shm_unlink. fork, waitpid and setsid are denied; the unused standalone srandom import cannot reseed the caller's PRNG. This is a deliberate restricted embedded contract, not arbitrary multi-process PostgreSQL support.

The native probe keeps a writable host mapping, verifies a foreign file descriptor cannot be mapped and a foreign mapping cannot be unmapped or replaced, checks actual upstream pgl_munmap releases an owned mapping, retains another until scope cleanup, and requires real backend mapping activity in addition to the direct probes. An independent host thread also creates files with a distinct real umask throughout execution; private open/fopen mode and retained VM cleanup are verified. Both architecture SQL and persistence checks remain mandatory.

System V semaphores, remaining process-global syslog/exit paths and extension linkage still require review before enabling the consumer dylib and bootstrap. The scope is not a memory-safety sandbox. CI validation remains pending.

## Private Darwin semaphores and process services

Both #66 native symbol inventories identify semget/semctl/semop in pg_sema.o and process-wide openlog/closelog/syslog, popen/pclose, and _exit. The private archive now redirects these imports, not the host or standalone build tools. A single-owner in-memory semaphore registry supports the pinned SysV calls (exclusive create, key lookup, SETVAL, GETVAL, GETPID, IPC_RMID and a single semop). It never creates, finds or removes a real System V semaphore, even on cleanup. An unavailable nonblocking decrement returns EAGAIN; a blocking operation that would require another worker fails with EDEADLK. Multi-process/parallel PostgreSQL and arbitrary SysV semantics remain unsupported. The regression probe retains its own private set and a real host kernel semaphore, checks the real backend allocates and uses additional private sets, and verifies host ownership and cleanup.

Syslog is redirected to private stderr diagnostics without mutating the host syslog identity/connection. Real SQL uses stderr,syslog in the disposable test to exercise that path. The upstream popen/pclose fallback rejects external commands and caller streams even when callbacks are absent. Explicit C _exit uses the current native trampoline; the test checks its distinct exit status without crossing managed frames. Unhandled abort/native memory faults and calls outside a trampoline remain fatal, not a general isolation guarantee.

The next increments must review remaining descriptor I/O and dynamic extension linkage, integrate the shared bridge and seed publication, and verify actual managed JIT/AOT. No consumer dylib or macOS package is advertised yet. Native CI must verify this candidate on both architectures.

## Owned Darwin descriptor I/O and static PL/pgSQL

The actual #67 arm64/x64 residual import inventories identify read/write/pread/pwrite, vectored I/O, sync/truncate/stat/seek, poll/select, stdio and raw socket fallback calls. The private archive now routes them through the existing resource registry. An owned FILE or DIR grants descriptor I/O access without transferring close ownership. Host stdin reads and foreign descriptor/stream operations are rejected; only explicit stdout/stderr diagnostics remain shared. Socket creation, listening, connection, raw send/receive and peer operations are denied. The normal PostgreSQL wire protocol uses callbacks; this is not a network-server provider. Tests exercise real owned I/O and reject mutations/reads of caller-owned files, waits and raw socket callback fallbacks.

Build the same configured PL/pgSQL object files into the private archive before symbol routing; link the disposable host without export-dynamic. The loader registry recognizes only the exact canonical pkglib_path/plpgsql.dylib locator and the eight reviewed PL/pgSQL entry points. No native dlopen/dlsym fallback. Test setup uses standalone initdb, then temporarily replaces the installed PL/pgSQL module with a non-executable locator and restores the original at exit. Real SQL DO and a temp table prove the linked extension works; LOAD of an unreviewed locator must fail and the next query must succeed. Both native architectures must pass CI. This is a prerequisite for the production dylib, not the final package or general native extension support. pgvector, common ABI/worker/bootstrap and managed JIT/AOT are still outstanding.

The first #68 native smoke failed at startup. The pinned initDummyPort sets s.sock to literal 1 (caller stdout), which the new kqueue ownership check correctly refuses to register. The Darwin-only embedded source patch now creates an unnamed AF_UNIX socketpair through the private archive and records both ends in the existing cleanup registry. No real network listener, connection or raw protocol traffic is allowed; the readiness pair is not a protocol transport. The gate requires exactly one engine-local pair. Standalone startup and the host's descriptors remain unchanged. Startup diagnostics now distinguish backend, protocol and trampoline failures. Both native architectures must revalidate.

## Common C ABI dylib candidate

The verified #68 archive and static PL/pgSQL registry are now linked into an actual libpginline.dylib on both native architectures. The existing common postgres_bridge.c, pg_diagnostics.c, seed.c and cancel.c are reused; only the worker scope adapter, Darwin stack reservation, private timer hook composition and Darwin CSPRNG selection are platform-specific. The worker uses an explicit 8 MiB stack and releases only the scopes that successfully initialized. It retains the single-engine lifetime contract. No separate server or alternative protocol bridge is introduced.

An explicit Mach-O export allowlist matches all 13 ABI 8 functions, hiding PostgreSQL internals, adapter symbols and extension entry points. Native source CI checks architecture, dependencies and exact exports. The common C ABI smoke is reused with a Darwin libproc descriptor inventory: the shared process table may contain additional worker resources while active, but pre-existing descriptors must survive and the inventory must return to baseline on close, fatal error and failed startup. It checks actual shared-process SQL, PL/pgSQL with only its non-executable locator, statement_timeout on request ID zero, owned buffers, extended frames, streaming/COPY callbacks on the caller, controlled cancellation, and persisted reopen in another process. Tests are against disposable clusters prepared outside the application; no managed or NuGet acceptance claim yet.

The seed ABI is linked using Darwin arc4random_buf, but seed re-identification/publication, crash-recovery validation, pgvector and clean installed JIT/AOT on both RIDs remain separate acceptance increments. Native CI must verify this candidate before merge.

### ABI smoke descriptor regression

The first common dylib runs passed archive routing, ABI exports, real SQL, PL/pgSQL, statement timeout, extended protocol, streaming, cancellation and COPY on ARM64 and Intel. Both then failed the exact host descriptor-inventory gate after close: an extra fd 25 (device/inode zero, flags zero) remained. The inventory is not relaxed. Apple Libinfo implements process-lifetime cached network-source control sockets in lookup.subproj/si_compare.c, and its address sorting can run even for numeric lookups. The actual residual imports and pinned pg_hba.conf parser show a plausible source: getaddrinfo/freeaddrinfo/getnameinfo. The private Darwin archive now parses/formats numeric IPv4/IPv6 without invoking Libinfo or resolving hostnames/services. The reviewed HBA parser requires only numeric addresses; arbitrary network authentication is unsupported. A direct IPv4/IPv6 probe plus the real pg_hba_file_rules view verify this contract. Diagnostic snapshots now record proc_fdtype; exact restoration after normal/fatal/startup close remains mandatory. The next native CI must establish whether the residual descriptor is eliminated.

## Managed JIT and in-process bootstrap

The macOS build now targets a documented macOS 13.0 deployment baseline and creates a pristine PostgreSQL 17 seed ZIP at build time using the matching standalone initdb. This is a build artifact only. The .NET consumer extracts it into a private same-volume staging directory, re-identifies pg_control/WAL through the native seed ABI, flushes files/directories and publishes with Darwin renameatx_np(RENAME_EXCL). Existing nonempty, incompatible and symlink destinations are rejected without replacement. Extracted directories/files are owner-only.

The managed RID detector supports native osx-arm64 and osx-x64 processes. NativeMethods loads the exact libpginline.dylib supplied by the development runtime override. The macOS CI then builds and executes a separate net10.0 JIT consumer through public PgInline.Open, Query and Dispose APIs. It checks new-cluster bootstrap, same backend/host PID, persisted reopen in a second process, statically linked PL/pgSQL, statement_timeout recovery, host cwd/relative I/O/environment/culture, private permissions and clean shutdown. Both architectures must pass.

This increment is a development JIT acceptance gate. It does not yet stage or publish macOS NuGet assets, produce a package manifest, integrate pgvector, or validate Native AOT. Those remain explicit #16, #20 and #21 work.
