# Linux x64 host-process state audit (#23)

Scope: the C bridge and the exact PostgreSQL/pglite-rs revisions in [native/upstream.lock](../native/upstream.lock). This is an audit and reproducible baseline, **not an isolation fix**. The first integration is still a single engine on the opening thread in an isolated test host. The following findings are supported by the pinned source; runtime observations are emitted as AUDIT/AUDIT-CHANGED by the smoke executable and must be inspected in CI. A passing SQL smoke is not evidence that the side effects are safe.

| Priority | Resource | Source-confirmed behavior / risk | Probe / follow-up |
|---|---|---|---|
| Critical | Process exit / fatal paths | pglite-rs native trampoline catches selected `exit` statuses while a trampoline is active. Its fallback calls real `exit`. PostgreSQL quickdie uses `_exit(2)`; PANIC and native faults may bypass the boundary. Startup/flush/reset calls also need coverage. | Existing normal shutdown check; destructive/fatal scenarios in isolated hosts under #25/#6. Never allow longjmp across managed frames. |
| High | Current working directory | Bridge saves getcwd; PostgreSQL PostgresMain setup calls ChangeToDataDir; bridge restores cwd only during normal close. Host-relative paths can resolve inside the database during the session. | cwd and relative/absolute sentinel before/open/query/close. #4 must eliminate process-wide chdir dependency, including failure paths. |
| High | Environment / locale | Bridge calls libc setenv for PGDATA, PGUSER, PGDATABASE, TZ, PGTZ, PGCLIENTENCODING, LANG. No restoration on close; locale/timezone library state may also be global. | Read libc getenv for those keys in all phases, not only the managed environment view. #4 replaces process-wide settings with explicit engine state. Audit setlocale/tzset and other upstream callers. |
| High | Standard streams | Bridge calls pgl_freopen("/dev/null", "r", 0); pglitec.c forwards it to real freopen on stdin; pgl_exit closes pgl_stdin/pgl_stdout when set. File descriptor 0 can be redirected or closed, affecting unrelated .NET code. | Supply a known input file and inspect /proc/self/fd/0,1,2. #4 replaces process stdio with owned streams/buffers; test unrelated host stdin/stdout/stderr. |
| High | Signal dispositions and masks | postgres.c installs pqsignal handlers for SIGINT, SIGTERM, SIGQUIT, SIGPIPE, SIGUSR1/2, SIGFPE, SIGCHLD and others on startup. They are process-wide; thread signal masks have separate semantics. Direct overwrite can interfere with CoreCLR and host shutdown/cancellation. | /proc/self/status SigBlk/SigIgn/SigCgt masks at each phase; masks do not prove handler identity, so follow-up must audit sigaction handler ownership and test safely in isolated processes (#4/#13). |
| High | Timers | Native compatibility layer maps setitimer to a no-op in the patched backend; pglitec clear_setitimer may call real setitimer. Statement timeout and host timer ownership must not be assumed. | Linux getitimer for REAL, VIRTUAL, PROF before/open/query/close. #4/#13 require safe cancellation and timer semantics; this probe does not set timers or deliver signals. |
| High | Static state and callbacks | Native bridge has global state, input/output buffers, argv and saved cwd; pglite native trampoline depth and callbacks are process globals; backend has global state, exit hooks and reset functions. Managed s_started deliberately forbids reopening in the same process. | One lifetime per traced host; persistence tested by a fresh second host. #6/#8 define ownership, error cleanup, thread affinity and supported session lifetimes. |
| Medium | File descriptors / pipes / memory | pgl_native_setup creates a pipe; pgl_native_reset resets selected globals and calls shared-memory/fd reset hooks. PostgreSQL file descriptors, shared memory, memory contexts and exit hooks require leak/ownership review. | Report /proc/self/fd count and stdio links; fd count can fluctuate with CLR activity and is not proof of leakage or its absence. #4/#8 add targeted resource tests. |

Primary source anchors:
- [PgInline C bridge](../native/src/postgres_bridge.c): pginline_open/exchange/close.
- [pglitec.c at pinned PostgreSQL revision](https://github.com/electric-sql/postgres-pglite/blob/06c837c6a30335169df786c610ed224bc51d81c0/pglite/src/pglitec/pglitec.c): stream, exit, atexit, timer, and longjmp wrappers.
- [postgres.c](https://github.com/electric-sql/postgres-pglite/blob/06c837c6a30335169df786c610ed224bc51d81c0/src/backend/tcop/postgres.c): ChangeToDataDir, signal setup and quickdie.
- [ipc.c](https://github.com/electric-sql/postgres-pglite/blob/06c837c6a30335169df786c610ed224bc51d81c0/src/backend/storage/ipc/ipc.c): proc_exit and atexit callbacks.
- [Native trampoline](https://github.com/Midwess/pglite-rs/blob/0062c8c2fec03e389f8c2e8cad18391ecf0d53bd/native/pglite_native.c) and [reset/pump](https://github.com/Midwess/pglite-rs/blob/0062c8c2fec03e389f8c2e8cad18391ecf0d53bd/native/pglite_reset.c).

## Reproduce and inspect

```bash
bash scripts/smoke-linux-x64.sh 2>&1 | tee smoke.log
grep '^AUDIT-CHANGED ' smoke.log
python3 scripts/verify-parity.py --log smoke.log
```

`HostStateProbe.cs` records before, active, after-query and closed states in a temporary working directory. It compares process state, checks absolute host file I/O survives, and prints deltas. Known global-state changes are diagnostic in this milestone; #4 will turn the appropriate invariants into hard assertions. The test deliberately avoids raising destructive signals or touching application timers. `strace` verifies that the .NET SQL hosts do not execute or create child processes (native CLR threads are allowed); external initdb is outside this trace. The fixture and traces are retained on failure. Runtime evidence must be taken from actual CI logs, not inferred from the source audit.

## Remediation order

1. #25/#6: contain recoverable errors and specify fatal/error/ownership boundaries.
2. #4: replace process cwd, environment and stdio dependencies; isolate signal/timer behavior; test unrelated host I/O during active execution.
3. #24/#5: eliminate external bootstrap executable at runtime.
4. #26/#8: serialize native operations on owned thread and verify resource cleanup, supported reopen and session constraints.
5. #13: implement cancellation and timeouts with an engine-owned mechanism; no process-global timer/signal assumptions.

Until these changes are validated, do not embed the PoC in a production application or claim isolation.

## 0.1.2 descriptor ownership

See [bootstrap and lifecycle](bootstrap-lifecycle.md#resource-ownership) for private worker fd tables, the warmed CLR control and the native descriptor identity assertions. The 0.1.1 numeric +5 was not enough to prove ownership; actual descriptor targets are now captured.
