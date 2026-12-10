# Runtime and regression validation — 0.1.8

## Scope and acceptance

The standalone 0.1.8 preview extends the 0.1.7 Linux JIT release to five RIDs and optional Native AOT. [PR #75 and its successful candidate run](https://github.com/AlexeyShirshov/pginline/actions/runs/48477131492) establish native and installed-package test evidence for every advertised RID and both execution modes. Release and publication still require testing the exact merged commit. All existing JIT, C ABI, host isolation, differential SQL and installed-package gates remain mandatory. Nextorm integration is tracked separately in [#76](https://github.com/AlexeyShirshov/pginline/issues/76).

## Native AOT

The package remains a single managed provider plus its architecture-specific PostgreSQL shared libraries, resources and catalog templates. Applications choose PublishAot; the default is ordinary JIT. No static PostgreSQL linkage or separate provider implementation is needed.

~~~bash
dotnet publish -c Release -r linux-x64 -p:PublishAot=true
~~~

For ARM64 select linux-arm64 on a native ARM64 build host. The CI job restores from an isolated cache with an exact PgInline version sourced solely from the candidate .nupkg. Only explicitly mapped Microsoft SDK/compiler/runtime dependencies can use NuGet.org. It copies the full managed smoke suite into a fresh package-reference project, publishes self-contained Native AOT with trimming and AOT warnings treated as errors, checks the ELF architecture and matching runtime resources, and runs the native executable (not dotnet) from unrelated working directories.

The test checks RuntimeFeature.IsDynamicCodeSupported and IsDynamicCodeCompiled, same PID, fresh bootstrap, rejected paths, persistent rows and vector indexes on independent process reopen, SQLSTATE diagnostics, native parameter/prepared execution, scalar/complex codecs including source-generated JSON, transactions/savepoints, cancellation/timeouts, large sequential results, batches, native COPY, pgvector, pending disposal and host-state diagnostics. An additional process tests invalid configuration. strace requires exactly one expected executable and only thread creation; C ABI fatal and descriptor tests remain part of the ordinary native suite. The manifest gates and hash checks are unchanged.

Run on the actual target architecture (with .NET 10 SDK, clang, zlib1g-dev, strace and binutils):

~~~bash
bash scripts/smoke-aot-linux.sh artifacts/nupkgs <candidate-version>
~~~

The artifact logs include the compiler output and individual control/write/read/startup traces and regression evidence. A failed gate blocks source release and NuGet publication through the existing reusable native candidate workflow. There is no automatic issue closure based solely on a partial test matrix.

## SQL compatibility and measurements

The x64 AOT job also runs the deterministic tests/parity/pg17.sql fixture through both PgInline and stock PostgreSQL 17.5. A disposable official postgres:17.5-bookworm container is used only as a reference in CI; it has no external network or published ports. The image ID/digest and actual server_version_num are recorded/checked; the exact pulled image is run. The native application never connects to or starts the reference server. The fixture compares 17 named results (including scalar/null/JSON, Unicode, binary/UUID, dates/intervals, arrays/ranges, CTE/window, joins, upsert/RETURNING, savepoint rollback, SQL PREPARE, SQLSTATE and CALL). Results are parsed as JSON with decimal precision and compared by exact case identity. This is a SQL engine regression, not Nextorm/Npgsql functional parity.

Direct managed tests also assert actual SQLSTATE rejections of array_sort, uuidv7, casefold and IGNORE NULLS syntax on the pinned 17.5 engine and subsequent query recovery. These are representative executable version gates, not a complete list of all later PostgreSQL features. To upgrade PostgreSQL, first update the source pins and ABI/seed compatibility policy, audit local embedding and extension patches, update the version-matched reference fixture/image, review version gates, and rerun all native, managed, host, extension, JIT, AOT and package checks. Do not advertise missing version-gated syntax simply because the driver accepts raw SQL.

The normal write smoke emits three warmed samples for each of five cases: simple select, parse/bind/execute, prepared rebind, 100-row buffered typed reads and 100-row sequential typed reads. Each sample checks the answer and reports iterations, elapsed ns/op, total managed allocated bytes/op (including the dispatch thread), RID and runtime mode. Native allocator costs are not measured; runs under strace and shared CI are noisy. There is deliberately no speedup claim or arbitrary timing failure threshold. Use the actual logs as baselines for subsequent optimization, comparing the same RID, execution mode and comparable runner conditions.

## Historical platform-port requirements

The current native contract relies on more than a C compiler and a shared-library suffix. The following table records the original platform-port design requirements; the native Windows x64 and macOS x64/ARM64 implementations subsequently passed the candidate gate.

| Boundary | Existing Linux implementation | Required port work |
|---|---|---|
| Filesystem | worker-private cwd and descriptor table via unshare; close_range on private table | explicit per-engine path resolution or demonstrably private thread cwd; track only engine-owned descriptors/handles; never process-wide chdir/restore |
| Bootstrap | mkdir(0700), renameat2(RENAME_NOREPLACE), directory fsync, getrandom, native control/CRC | platform-equivalent exclusive staging, secure permissions, durable no-replace publication, identity generation and cleanup |
| Native linkage | ELF whole archive, GNU --wrap, -Bsymbolic, RTLD_LOCAL, module linked to same engine | Mach-O and PE link/export/import rules, engine-local environment, libc/CRT, timer and signal shims; no process-global interposition |
| Worker/interrupts | pthreads, epoll/signalfd, worker-local latch and native recovery | actual target latch implementation, cooperative cancellation, no host-wide timer/signal changes, no longjmp through CLR |
| Runtime | glibc detection, .so and architecture-specific manifests | exact RID/ABI/format selection; dylib/DLL dependencies, UTF-8/Unicode path and extension module resolution |
| Regression | /proc inventories, strace and native host probes | real OS-specific host-state, process creation and owned-handle evidence, native JIT and AOT end-to-end execution |

macOS and Windows do not share the Linux CLONE_FILES isolation mechanism. A correct port needs to ensure PostgreSQL cannot close or reuse unrelated host handles and that other application threads continue relative filesystem operations. Compile-only or ABI-only builds do not satisfy #17/#18. The port must include native SQL, bootstrap, independent process reopen, COPY, pgvector, host-state and packaged consumer validation. Do not fall back to a separate server, WASM or unsafe process-global cwd changes.

## Nextorm boundary

The standalone provider remains free of Npgsql/ADO.NET. Nextorm #461 must establish its provider-native execution seam, and #462 must implement and exercise nextorm.pginline on that seam. The current pinned inventory remains a living acceptance contract, not evidence that existing Nextorm LINQ, query planning, materialization and provider tests work through PgInline. For the standalone 0.1.8 release, #21 and #22 cover the verified package and direct PgInline regression matrix. The remaining published-package Nextorm consumption and integration/parity acceptance criteria were transferred to [#76](https://github.com/AlexeyShirshov/pginline/issues/76), which depends on nextorm#461/#462. Their completion is not a prerequisite for publishing the standalone package.

## Five-RID release candidate

The platform-specific ports now have a common ABI 8 and explicit staged package gates for Linux x64/ARM64, Windows x64, and macOS x64/ARM64. The macOS gate uses a thin signed dylib, static PL/pgSQL and pgvector, native resource ownership adapters, private in-process seed bootstrap, and actual JIT source crash-recovery tests. Clean installed macOS package JIT and Native AOT run the shared parameter, complex type, lifecycle, COPY/vector and version-gate tests with strict warning handling. The final release is conditional on every required job passing. The historical remaining-port table above describes the original requirements rather than a claim that those implementations are still absent. Windows ARM64, arbitrary extension loading, hardened app bundle signing, physical power loss and actual Nextorm integration are outside the verified preview scope.

## Five-RID deterministic SQL differential gate

The [#74 candidate CI run](https://github.com/AlexeyShirshov/pginline/actions/runs/48380095692) passed all native and installed-package gates for linux-x64, linux-arm64, win-x64, osx-x64 and osx-arm64, including macOS JIT-to-AOT and AOT-to-JIT crash recovery. This supports the standalone platform and AOT acceptance criteria, not release publication or Nextorm parity.

The stock PostgreSQL 17.5 output from that run is retained verbatim in tests/parity/pg17.expected.jsonl, with its provenance in tests/parity/README.md. Linux x64 Native AOT still independently executes the fixture on the exact digest-pinned official reference server in an isolated CI container and must reproduce the reference snapshot. All ten installed RID/runtime combinations must now run the identical 17-case SQL fixture in a separate fresh process using only their exact candidate package, verify real mode, RID, ABI, matching PID and clean close, and compare typed JSON results (including arbitrary decimal precision and exact case identity) against that snapshot. Linux additionally traces process creation. This is an expansion of the existing direct SQL differential regression, not an assertion that every PostgreSQL feature or the Nextorm dialect/materializer has been tested.

The succeeding [#75 CI run](https://github.com/AlexeyShirshov/pginline/actions/runs/48477131492) passed all ten installed RID/runtime combinations and the independent stock snapshot check. The separate integration follow-up #76 retains the original Nextorm acceptance scope, including the provider-native execution seam and actual LINQ/DML/materialization tests. Do not claim Nextorm parity or change the pinned inventory merely to claim those tests have passed.

### Linux redirected stdout regression

The first five-RID differential run failed all four Linux installed-package cases before SQL execution when the test redirected stdout to a regular log file. The earlier pipe-based source and consumer smoke and the stock reference snapshot passed; Windows and both macOS installed differential cases passed. The pinned upstream embedded dummy connection used descriptor 1 as its socket. On Linux this is invalid for regular-file stdout: epoll does not accept such a descriptor. The Linux-specific patch follows the existing Darwin owned-dummy-port solution: create a local unnamed socketpair only inside embedded startup, use its endpoint for wait-event registration, and leave the wire protocol on the existing callbacks. Both descriptors live in the worker-private descriptor table, released on worker exit; standalone PostgreSQL retains its previous behavior. The native Linux ABI test now explicitly redirects stdout to a real file, in addition to the existing pipe-based managed smoke and the installed reference fixture. The latter records epoll_ctl and process traces. No comparison is bypassed. The #75 candidate run verified the fix on both Linux architectures, including native regular-file stdout, installed JIT and installed Native AOT.
