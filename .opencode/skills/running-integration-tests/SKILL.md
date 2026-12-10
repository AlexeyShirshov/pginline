---
name: running-integration-tests
description: Run pginline's live tests against the real embedded PostgreSQL engine and the stock-PostgreSQL parity reference (in-process native payload by default; disposable reference container only inside the parity script). Use for smoke-script selection, serial execution, and PASS-line reconciliation.
---

# Run pginline integration tests

PgInline has no external database to connect to: the live dependency is
the embedded PostgreSQL 17.5 native engine itself, exercised by the xUnit
integration project (`tests/PgInline.IntegrationTests`, one shared engine
lifetime per testhost) and by executable smoke programs through the shell
scripts in `scripts/`. This skill adapts the generic live-test workflow to
those routes; the scripts remain the entry points for cross-process and
packaging scenarios — do not replace them with ad-hoc `dotnet run`
invocations.

## Choose the runtime

- **In-process native payload is the default route.** Smoke scripts build
  (or reuse) a staged native payload and point the managed host at it via
  `PGINLINE_NATIVE_PATH` / `PGINLINE_RUNTIME_PATH`. One engine lifetime
  per process: a second `Open` in the same process is never a test route.
- **The xUnit integration project** (`tests/PgInline.IntegrationTests`)
  runs the same embedded engine in one shared lifetime per testhost
  process (sequential `Engine` collection only — see its `EngineFixture`)
  and needs the same staged-payload env vars. Pipeline wiring sets them
  from each job's staged payload (Linux inside `scripts/smoke-linux.sh`,
  macOS/Windows in their workflow steps). Cross-process and packaging
  scenarios still run through the smoke scripts, not this project.
- **Reference PostgreSQL exists only for differential parity.**
  `scripts/smoke-reference-postgres.sh` runs stock `postgres:17.5-bookworm`
  in a disposable, network-less container, captures `tests/parity/pg17.sql`
  output, and compares it with the PgInline host and the committed stock
  snapshot (`tests/parity/pg17.expected.jsonl`). The traced PgInline host
  never connects to that server.
- **Containers are not a general test route.** Do not substitute Docker
  PostgreSQL for the embedded engine; a skipped group is not evidence the
  group passed.
- **CI is unchanged.** Use bounded affected scripts for local regression
  checks; a separately declared release gate (per-RID candidate/publish
  workflows) stays complete and runs only through its owning acceptance
  process.

## Run serially

1. **Build the affected smoke project once** (scripts do this with an
   explicit `--output` staging dir). Freeze that build and reuse it for
   each group; do not rebuild between groups of one run.
2. **Select affected paths from the scripts/fixtures.** Pick the smallest
   script covering the change: `scripts/smoke-linux.sh` (managed + native
   regression on Linux), the per-platform `smoke-*-port.sh` /
   `smoke-nuget-*.sh` for RID/package changes,
   `scripts/smoke-reference-postgres.sh` for SQL-surface/parity changes.
   Verify the script actually ran the intended suites (its `PASS:` lines)
   before claiming coverage.
3. **Serialize runs that share state.** Hold a lock file
   (`/tmp/opencode/integration/run.lock`) throughout a run that reuses a
   staged payload or data directory, and check for competing test hosts
   before starting. Engine lifetimes are per-process, so parallel hosts
   against one data dir are invalid, not merely flaky.
4. **Bound the run.** Apply a timeout to the selected script/group.
5. **Record the run.** Keep the staged-payload identity (`build-info.txt`
   in the staging dir), the selected script/scope, command, exit code and
   log together. A git identity alone does not prove which prebuilt binary
   ran.

Completion criterion: every selected suite has exactly one recorded
terminal outcome (`PASS:` lines present, exit code 0), and cleanup claims
match verified ownership (scripts delete their fixture data dir on
success and keep evidence on failure — do not delete failure evidence).

## Connect to existing instances

There is nothing to connect to: no connection strings, no endpoints, no
credentials. Payload selection is by env var only:

1. Dev/smoke runs: `PGINLINE_NATIVE_PATH` points at the staged native
   library and `PGINLINE_RUNTIME_PATH` at its runtime dir (the template
   zip + manifest). Scripts set both; a bare `dotnet run` of a smoke exe
   without them runs against whatever happens to be resolvable and proves
   nothing.
2. Installed-package runs (`smoke-nuget-*.sh`, `PgInline.PackageConsumer`):
   resources resolve from the application output; no env vars required or
   accepted as evidence.
3. Parity runs: the reference-server identity is pinned in
   `scripts/smoke-reference-postgres.sh` (image digest + `server_version_num`
   170005 check + `--stock` snapshot reproduction). If the image cannot be
   pulled or the version mismatches, that group is blocked — report it and
   run the other groups independently.

## Reconcile by PASS lines (no test IDs)

- There are no native xUnit test IDs in this project. The receipt of a run
  is its stdout `PASS: <step>` lines plus the process exit code: every
  expected step must appear exactly once, in order, with exit code 0.
  Report missing, duplicated, failed and not-run steps separately — a
  missing `PASS:` line is not a pass. Smoke-mode selection
  (`--write`, `--read`, `--bad-startup`, `--control`, `--reference-parity`)
  is part of the recorded scope; the parity mode is a separate disposable
  host, never a second engine lifetime in one process.
- Require all selected steps to finish with no failures before claiming
  the group passed. There is no skip budget file; a step that did not run
  stays outstanding, it is not silently skipped.
- Record build/configuration, staging `build-info.txt`, the exact script
  and arguments, the `PASS:` receipt and logs, plus cleanup status. Keep
  evidence separate if the payload changes unless reuse is justified by
  equivalent inputs (identical `build-info.txt`).

## Keep full acceptance separate

This local workflow does not authorize a full-suite run. When a release
scope requires the canonical gates, their owning process runs the complete
per-RID CI workflows (`.github/workflows/native-candidate.yml`,
`publish-nuget.yml`) with their existing commands. Do not replace that
gate with bounded local groups, and do not run it for a narrow scope that
does not declare it.

## Containers only inside the parity script

The only container in the local workflow is the disposable stock
PostgreSQL inside `scripts/smoke-reference-postgres.sh`; it is already
removed by the script's trap. Do not add container routes for the embedded
engine. Leave pre-existing instances on the machine untouched and record
their ownership as external; remove only disposable infrastructure owned
by this run, and claim cleanup only if verified.
