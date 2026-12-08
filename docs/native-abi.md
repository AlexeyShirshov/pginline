# Native ABI v4 (0.1.3)

ABI v4 adds complete bounded extended-query exchanges; v3 introduced the seed-copy preparation entry point and exact managed/runtime pairing check. Check `pginline_abi_version() == 4` and `pginline_buffer_size() == sizeof(pginline_buffer)` before opening an engine. The current supported native target is Linux x64/glibc, JIT .NET 10, with a matching PostgreSQL 17.5 cluster (C/POSIX libc locale), initialized from a packaged pristine template or opened from existing compatible data. No ADO.NET, Npgsql, WASM, Rust or external database server is used.

## Boundary and ownership

- The C header is `native/include/pginline.h`. Calling convention is C; status is signed 32-bit, ABI version and layout size unsigned 32-bit. Buffers contain a pointer and a native-width byte count (`size_t` / `nuint`).
- One engine lifetime per process. Native calls are serialized and dispatched to a dedicated native worker. Managed synchronous calls from different caller threads serialize on the same session gate. This does not imply async/cancellation or multiple sessions.
- Open accepts absolute NUL-terminated UTF-8 data and runtime paths. Requests borrow bytes only until the call returns. A request is either one simple Query or one of `Parse/Bind/Describe(portal)/Execute/Sync`, `Parse/Describe(statement)/Sync`, `Bind/Describe(portal)/Execute/Sync`, or `Close(statement)/Sync`. Every frame and complete sequence is validated before dispatch. Only unnamed portals, all-row execution, text results and text/binary Bind values are supported. COPY and external Terminate remain unsupported.
- Every output is initialized to null/zero; non-null data is an independent caller-owned allocation, including failure diagnostics. Release exactly once with `pginline_free`, not a platform/managed allocator. Null is safe. Results survive subsequent requests and close. SQL errors are part of a successful wire exchange, not a transport status.
- Status codes: 0 success, 1 invalid argument/frame, 2 invalid state, 3 allocation failed, 4 startup failure, 5 engine failure, 6 isolation failure, 7 response limit, 8 seed preparation failed. The current response/request cap is 16 MiB. On nonzero status the output is a bounded UTF-8 diagnostic or null on allocation failure.

## Errors

The native pglite-rs trampoline is entered before backend startup, request execution, recovery/flush and shutdown. Expected internal exit/longjmp statuses are handled natively; no PostgreSQL jump crosses managed frames. A recoverable query ERROR is returned with ReadyForQuery; extended messages after an error are discarded by PostgreSQL until the final Sync. The worker must not be reentered before that boundary. The embedded trampoline recomputes readiness after native error recovery sets the skip-until-Sync state; the bridge rejects responses without exactly one terminal ReadyForQuery. The managed parser independently enforces the same response boundary. The managed `PgSqlException` copies all ErrorResponse fields, with SQLSTATE, severity, detail, hint, position and object names as convenience properties. `PgNativeException` carries a numeric native status and diagnostic (startup and fatal PostgreSQL SQLSTATE/message when the log hook supplies them). A nonrecoverable engine error poisons the lifetime. Close joins the worker; restart the entire host to retry.

FATAL can be contained when it follows the patched exit path. PANIC/abort, _exit, memory corruption, synchronous hardware faults and unreviewed extensions may still terminate or corrupt the host; we do not catch signals or promise safe recovery from these. Fatal protocol and invalid-config startup tests run in disposable independent host processes. This is not a security sandbox for hostile SQL.

## Host isolation

Linux `unshare(CLONE_FS | CLONE_FILES)` on the native worker isolates cwd, umask and the kernel descriptor table while retaining the same process ID. The worker drops copies of unrelated host descriptors via close_range; the host retains its own descriptors and the kernel closes remaining private descriptors at worker exit. If unsupported or sandboxed, open fails with status 6; there is no shared-cwd fallback. The host's managed thread and other tasks retain their own cwd.

GNU linker wrappers on the static engine isolate PostgreSQL's environment, C/POSIX locale settings, getopt state and signal registrations; process-title rewriting is bypassed. The PgInline-specific startup patch prevents reading host stdin; host stdio is never redirected. PostgreSQL's native timer shim and the additional clear-timer wrapper do not alter host interval timers. Only worker-local SIGURG latch wakeups and non-signaling PID liveness probes are supported; query cancellation and statement/lock timeouts remain unimplemented. Program execution via the upstream popen callback is refused. No claim is made about arbitrary SQL extensions, libc internals, all process resource limits, or unsupported OS/platforms.

The host probes check cwd, relative file I/O, locale/environment values, stdin/stdout/stderr, signal masks/dispositions and an independent active host timer. Managed descriptor counts remain diagnostic; actual targets and inode/flags metadata are logged against a warmed control. A pure C test asserts unchanged host descriptor identities on supported shutdown/error paths. Same-process reopen, full PostgreSQL heap reclamation, independent sessions and async/cancellation remain future work.

## Template initialization

`pginline_prepare_seed` validates and re-identifies only a private unpublished copy of the exact bundled clean template. Its result has the same owned diagnostic ABI. This does not run upstream initdb in the application or repair existing clusters. See [bootstrap and lifecycle](bootstrap-lifecycle.md) for the staging, atomic publication and unsupported cases.

## Verification

Run `bash scripts/smoke-linux-x64.sh`. Besides the original PID, UTF-8/NULL, persistence and shutdown checks, the suite exercises SQL syntax and unique-constraint diagnostics, subsequent successful queries, repeated ownership/free calls, a retained result after shutdown, normal host I/O and signal/timer probes, isolated bad-config startup and fatal protocol paths. CI is the acceptance authority; no platform or capability is declared validated before the corresponding tests pass.
