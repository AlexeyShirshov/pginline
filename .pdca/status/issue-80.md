# Campaign: issue-80

## Campaign state

Status: met — whole-goal ACCEPTED, EXIT (done) at resume-rv4 (candidate b8e20ad; prior unreachable/blocked STOPs below preserved as superseded history)
Form: incremental   Overlay: pdca-dotnet
Goal: second usable engine lifetime after deterministic disposal of first, no overlap (80-A1 + 80-A2)
Global acceptance: 80-A1 two usable non-overlapping lifetimes, distinct data dirs, second serves own DB no inheritance, disposes cleanly, same process; 80-A2 never more than one active engine/shared session, FIFO/shared-session preserved, signatures preserved; 80-A3 failed-startup/poison not mistaken for clean teardown, later open fails closed where reuse unestablished; 80-A4 docs+header describe same sequential-use boundary/failure limits; ABI doc/probe/payload agree if version/semantics change — exact text in frozen plan `.pdca/issue-80/rv1/plan-frozen-initial.md` (r1), not retyped as criteria here
Recipe: count completed usable lifetimes per single process, equivalent supported conditions, payload matching build; baseline zero reopens by contract (probe observed no runtime baseline); task needs one successful reopen (two lifetimes)
Allowed surface: this step 80-K1 read-only (native bridge startup/teardown facts); campaign surface per frozen plan (target `release/0.1.10`, branch `work/0.1.10-issue-80-engine-restart`)
Increment unit: for 80-K1, one decision-relevant teardown knowledge fact with file:line evidence + conditions/limits; campaign increment unit is one credited lifetime-progress or knowledge step per frozen plan
Floor: next decision (knowledge credit for 80-K1)   Target: baseline + one successful reopen (two lifetimes) on a permitted compatible host + matching payload
Preparation ref: preparation_ref@r1 → `.pdca/issue-80/rv1/plan-frozen-initial.md`
Commit policy: auto (granted by explicit user "автокомит" + AGENTS.md exception; push never; status file itself never auto-committed)
Constraints: one active engine/shared session; FIFO + shared-session transactions; public API extend-only (no signature changes); ABI doc/probe/payload agreement if version changes; CRLF (native/** LF per .gitattributes); tests via declared runners; no push/merge-to-main; K1 makes NO product behavior change
Effort accounting: no estimate supplied (autonomous mode, never a cutoff); elapsed values accounting only
Baseline evidence: supplied-facts baseline below; probe `.pdca/issue-80/rv1/probe/issue-80-probe-status-copy.md` + `01/02/03` logs (outcome (c))
Evidence root: `.pdca/issue-80/rv1/` (step 80-K1 under `.pdca/issue-80/rv1/k1/`)
Steps: 80-K1 → basis: supplied zero-reopen + probe (c) → credited: queue-readiness knowledge (bridge work slot ready post-close, `finding-80-k1-addendum-r2.md`) → verdict: accepted → evidence: `.pdca/issue-80/rv1/k1/05-close-trace-r2.log`, `check-verdict-r3-accept.md`
Current step: 80-K1   Phase: ACT   Cycle: 1   Plan revision: r1   Attempt: 1/3   ACT record: completed (rv2 terminal STOP outcome recorded; retrospective persisted `.pdca/issue-80/rv1/resume-rv2/campaign-retro-report-resume-rv2.md` sha256 `f761c38c…` — see Lessons learned completed entry; rv4 ACT record completed at whole-goal ACCEPTED/EXIT, retrospective persisted `.pdca/issue-80/rv1/resume-rv4/campaign-retro-report-resume-rv4.md` sha256 `e3c084fa…` — see Lessons learned rv4 completed entry)
Next-step seed: planner boundary call decides — candidates: upstream-body acquisition via pinned-revision fetch if permitted; compatible-host live probe (glibc ≥2.39 + matching payload); next restart-design step
Accepted knowledge: bridge request-slot/queue readiness restored after healthy close + join (scope: work baseline files; conditions: healthy close path; evidence: `05-close-trace-r2.log:51-99,107-159`; limits: no live restart, upstream bodies unavailable) → earlier backend-globals-stale claim superseded (reason: overstated vs evidence, withdrawn r1, not accepted)
Assumptions and unknowns: `pgl_native_reset` body is external pinned `pglitec.c` (coverage from bridge call site + baseline docs); runtime second-start viability unverified on this host (glibc 2.35 < 2.38/2.39)
Rejected approaches: latch-only reset as sufficient for reopen — NOT assumed safe, resting on PG-globals-still-unknown (pinned upstream bodies unavailable, `05-close-trace-r2.log:180-192`) + no live restart proof; queue readiness accepted does not show latch-clearing sufficient. Correction (retrospective lesson 3, history preserved): earlier wording citing “backend-globals prerequisite survives healthy close” superseded — that stale-globals claim was withdrawn/not accepted; reject now rests on unknown + unproven, reconsider only with runtime proof
Deferred: live reopen proof and any product change — trigger: compatible host + matching payload and planner step decision
Blockers: live route blocked on this host (glibc); closes only runtime/final-acceptance goals, not the K1 knowledge step
Protected/foreign: none claimed; other dirty work untouched
Decisions: worktree `/home/alex/sources/pginline-worktrees/work-0.1.10-issue-80-engine-restart` on `work/0.1.10-issue-80-engine-restart` from verified `release/0.1.10` tip `b980a92003b22a9ecc4d76a59b17a0202109d113` (release branch not recreated); anchor `5124f7e8ab81c0c30c3e489742fa762a5b5ba933` verified at bootstrap
Defect history: K1-evidence-gap | observed r1/n1 (CHECK rounds 1-2) | fixes applied: 2 (within 2/2) | evidence: `.pdca/issue-80/rv1/k1/check-verdict-r3-accept.md` | last outcome: resolved for this step, escalation not triggered
Checkpoint: CAMPAIGN STOP rv2 (unreachable, not a pause) — terminal PLAN→ACT infeasible-under-constraints persisted at `.pdca/issue-80/rv1/resume-rv2/planner-stop-resume-rv2.md`; accepted basis preserved (80-K1 queue-ready accepted; PG-globals re-entry untested — neither live run reached second native init); resume ONLY on explicit exception in governing project instructions (AGENTS.md §Domain invariants) for sequential same-process lifetimes after deterministic disposal; counters N=1/r=1/n=1/3 preserved. Rv1 blocked STOP preserved below as history (superseded for current disposition, reason: rv2 PLAN terminal + live Route0 evidence)
Pending approval ref / Approval record: not applicable: autonomous mode
Stop verdict: outcome `blocked` (planner STOP, not a pause) — cause: local glibc 2.35 cannot load staged payload and no permitted compatible live route established (blocks 80-A1, hence whole-goal completion); pinned upstream lifecycle sources absent, permitted access not established (no ready static step); evidence: `.pdca/issue-80/rv1/planner-stop-blocked.md`, `k1/05-close-trace-r2.log:180-192`, probe `probe/` outcome (c); residual: 80-A1 unmet/unverified, 80-A2..A4 open/unverified; resume: confirm (a) permitted live route (compatible host + matching payload distinguishing reentry from latch refusal) or (b) permitted access to `pglitec.c`/`ipc.c`/`postgres.c` @06c837c for a bounded step (source alone does not clear live-evidence requirement); resource block, not proof of unreachability; no `PASS`, no `done`

Stop verdict rv2 (appended 2026-12-14, PLAN→ACT terminal; supersedes rv1 blocked disposition above for current state, rv1 text preserved as history): outcome `unreachable` — original task infeasible under the stated constraints (incremental projection of PLAN infeasibility). Cause: governing AGENTS.md §Domain invariants ("One native engine lifetime and one shared session per process — never open a second engine in-process") forbids the second lifetime 80-A1 requires, even after disposal; campaign one-active constraint does not supersede it. Blocker is project authorization, NOT proven technical infeasibility. Evidence: `.pdca/issue-80/rv1/resume-rv2/planner-stop-resume-rv2.md` (planner `ses_d8be326d0ffeBtsOyXWEETNQ4j`, verbatim), `15-route0-probe-stock.log`, `17-route0-probe-exp-retry.log`, `finding-resume-static.md`; CHECK: not run (PLAN→ACT, none required/reconstructed). Residual: 80-A1..A4 unmet/unverified (technical restart unproven — both runs refused at latches before second native init); resume requires explicit exception in governing instructions for sequential same-process lifetimes after deterministic disposal (single-active ownership, FIFO, fail-closed, ABI 8 remain binding); no new step opened; 80-K1 remains accepted; N=1/r=1/n=1/3 preserved; no `PASS`, no `done`. ACT record completed 2026-12-14 after retrospective persisted (see Lessons learned completed entry; report sha256 `f761c38c…`).

Resume rv3 blocker-removal entry (appended 2026-12-14 by DO, resume-rv3 docs-only increment; historical STOPs above preserved unchanged, counters N=1/r=1/n=1/3 preserved, no reset): owner verbatim permission (planner `ses_d8b96c1f2ffeWj9xvJavsgzrIh`, complete original pinned unchanged at `.pdca/issue-80/rv1/resume-rv3/plan-resume-rv3.md`, sha256 `d8630d9a0da58e69aeda3712637d55c10438f2885aa3b7bd29c74ce2a24a1549`) supersedes the AGENTS.md one-life rule — at-most-one-simultaneously-active engine lifetime; sequential lifetimes after deterministic clean disposal allowed. 80-POL1 basis: work-branch `AGENTS.md` §Domain invariants committed `dfafe3f2de53a63ac981a6ad70944f630d90a5d3` on `work/0.1.10-issue-80-engine-restart` (1 line, CRLF preserved) now permits sequential lifetimes only after deterministic clean disposal, forbids overlapping/>1 simultaneously active, retains one shared session per active lifetime, FIFO dispatcher/one dedicated native worker, fail-closed where reuse unestablished (failed startup/poisoned state is not clean disposal), and abi-probe/docs/payload agreement; no runtime/test/ABI change in this increment. 80-POL2 basis: this entry records authorization-blocker removal only; runtime feasibility remains OPEN and unproven (stock probe `ok=1/3` managed-latch refusal, experimental native status 2 refusal, static `exit(99)`/partial reset — safe second native init still untested); whole-goal 80-A1..A4 unchanged (frozen plan r1), 80-K1 acceptance preserved. Next boundary: planner decides the restart-design step under the amended rule; this entry does not dispatch it.

ACT record resume-rv3 (appended 2026-12-14 by ACT, CHECK→ACT accepted local increment only; prior STOPs/K1/history preserved, counters N=1/r=1/n=1/3 unchanged): 80-POL1 met and 80-POL2 met for this docs increment — `AGENTS.md` @ `dfafe3f2de53a63ac981a6ad70944f630d90a5d3` plus this uncommitted status entry. CHECK verdict pinned verbatim at `.pdca/issue-80/rv1/resume-rv3/check-verdict-resume-rv3-accept.md` (checker `ses_d8b925db6ffeVkaTnQrWJvGRDS`, sha256 `604ef69d08c18cb4a6eeb282eb1675fe8e711a872e09fd96c55f64768ccb8db5`; basis deepseek.jsonc:39-43 + self-match, residual assumption noted; handoff r2 sha `07ec11a3…` read through marker :261). Limits/residual: whole-goal 80-A1..A4 remain unverified; policy blocker removed, runtime restart still unproven. Next boundary: runtime restart design — planner decides the next step under the amended rule (not dispatched here). ACT record stays `open` pending retrospective: handoff prepared at `.pdca/issue-80/rv1/resume-rv3/retro-handoff-resume-rv3.md` (sha256 `4ee29de6506da78351b2d1755333733edb2fb6b812480fd9ebfbe901ef52ba0b`, read back through end marker :60) for driver dispatch to `pdca-check` (retrospective, parent-only scope); dispatch NOT run by executor; closure blocker = raw report not yet routed back, no fallback analysis.

Final closure resume-rv3 (appended 2026-12-14 by ACT in the same write as the Lessons learned completed entry above): retrospective report received from `ses_d8b925db6ffeVkaTnQrWJvGRDS`, pinned verbatim at `.pdca/issue-80/rv1/resume-rv3/campaign-retro-report-resume-rv3.md` (sha256 `fe66c989c9e267aea2bfe7235b63932cba6555df6944e25a623e9764299fb13a`). ACT record for the POL increment (local scope only) is now `completed`; frozen outcome unchanged — POL1/POL2 accepted, 80-A1..A4 still unverified whole-goal, runtime restart open; N=1/r=1/n=1/3 preserved; no new commits.

## Original task

Source: GitHub issue #80 fetched verbatim (`gh issue view 80 --json title,body,url`, exit 0) and pinned at `.pdca/issue-80/rv1/sources/issue-80-title-body.txt` / `.pdca/issue-80/rv1/sources/issue-80-gh.json`. Probe dispatch goal sentence (verbatim, from `.pdca/issue-80/rv1/probe/issue-80-probe-status-copy.md` §Original task): "permit a second usable engine lifetime in the same process after deterministic disposal of the first, without overlapping lifetimes." No other verbatim user dispatch text is persisted in this repo; nothing below is a summary or reconstruction.

````text
Second engine lifetime in one process is refused after Dispose (PgInline.Open throws 'Only one engine lifetime per process')
https://github.com/AlexeyShirshov/pginline/issues/80

## Summary

After an engine is opened and disposed in a process, a second `PgInline.Open(...)` in the same process always fails, even with a different data directory. There is no way to run a second sequential engine lifetime (for example between test cases, or when a host tears down and recreates an embedded database) without restarting the host process.

## Environment

- PgInline published package: **0.1.9** (assembly `PgInline, Version=0.1.9.0`, runtime ABI 8)
- Consumer: .NET `11.0.1` / SDK `11.0.101`, target `net11.0`, RID `win-x64`, JIT
- Engine observed: PostgreSQL `17.5` (standalone backend)
- Found while integrating PgInline into Nextorm (issue #461 first slice): the consumer test suite runs several live cases in one test-host process

## Minimal repro

```csharp
using var first = PgInline.PgInline.Open(dir1);
first.Execute("create table t (id int)");
// first.Dispose() here

using var second = PgInline.PgInline.Open(dir2); // throws
```

## Expected vs actual

- Expected: after deterministic disposal of the first engine, a second engine lifetime can be opened in the same process (possibly with the documented constraint that two engines are never open simultaneously).
- Actual: `System.InvalidOperationException: Only one engine lifetime per process is supported. Restart the host to reopen.` — thrown by `PgInline.PgInline.Open` on every subsequent open, including after `Dispose()` and with a fresh data directory.

## Evidence

- Nextorm consumer run log (4 live cases in one process; the first engine lifetime succeeded, later opens failed with the message above): `.pdca/issue-461-462-pginline/rv1/N2-S-461-QUERY/pginline-tests-2.log` in the Nextorm cycle worktree (nextorm #461).
- Stack: `PgInline.PgInline.Open` <- consumer executor constructor, reproduced deterministically on every second-open attempt in the same process.

## Impact on Nextorm #461

Nextorm issue #461 criterion 461.3 (embedded PostgreSQL in-process as a usable consumer path): a host that creates, disposes and recreates an embedded engine — the normal pattern for test suites and short-lived hosts — cannot do so in one process. The Nextorm slice currently documents "one engine lifetime per process" and shares a single engine across its live tests. This ticket does not block the single-lifetime scenario; it limits sequential lifetimes to one per process.
````

## Preparation record

- preparation_ref@r1: `.pdca/issue-80/rv1/plan-frozen-initial.md` (planner `ses_d8c335cadffeOBlH5nucmqP3cX`, complete returned text persisted unchanged; reference only here, never copied into status)
- preparation_state: frozen initial plan; step 80-K1 brief (six blocks) carried by the campaign dispatch that opened this file
- Goal predicate / measurement / increment unit / floor / target: see Campaign state Recipe/Floor/Target (verbatim source: frozen plan)
- Allowed surface / protected areas / hard constraints: see Campaign state
- Result criteria / definition of done: whole-goal acceptance 80-A1..80-A4 in frozen plan; `done` needs final whole-goal CHECK — step acceptance never substitutes
- First step: 80-K1 knowledge (no product change); runtime baseline unmeasured on this host (probe (c))
- Commit policy: auto (explicit user "автокомит"); push never; status never auto-committed

## Baseline record

Supplied-facts baseline (pending step CHECK/ACT acceptance; no runtime measurement taken): **zero completed reopens per single process by contract** — `.pdca/issue-80/rv1/plan-frozen-initial.md`, Measurement. Basis: probe outcome (c) "no permitted compatible host+payload available" (host glibc 2.35 < payload GLIBC_2.38, build-info LIBC glibc 2.39) at `.pdca/issue-80/rv1/probe/`. Frozen identity: anchor `5124f7e8ab81c0c30c3e489742fa762a5b5ba933`, worktree HEAD `b980a92003b22a9ecc4d76a59b17a0202109d113`; target files identical anchor→tip (`.pdca/issue-80/rv1/k1/01-reanchor.log`). No comparable runtime value exists on this host; none is invented. This record is finalized/confirmed by step ACT after CHECK.

## Checkpoint

AUTHORITATIVE (rv4 EXIT, 2026-12-14): campaign `met` — whole-goal ACCEPTED (80-A1..A4 + POL1/POL2), candidate `b8e20ad44f46179cf5e356e173446a3f0566a10f` (runtime `3776779e4c7e705faf9d26ea9e2d84cd611006ef` + A4 docs correction); CHECK verdict pinned `.pdca/issue-80/rv1/resume-rv4/check-verdict-runtime-accept.md` (sha256 `b729ca53…`); retrospective persisted `.pdca/issue-80/rv1/resume-rv4/campaign-retro-report-resume-rv4.md` (sha256 `e3c084fa…`); ACT record `completed` in same write — see `### ACT record resume-rv4` + Lessons learned rv4 entry. NO live dispatch instruction — campaign closed at EXIT; push/PR/merge left to user. Counters N=1/r=1/n=2/3 preserved. Superseded history (preserved below, do not act on): rv2 `unreachable` terminal STOP (`.pdca/issue-80/rv1/resume-rv2/planner-stop-resume-rv2.md`, superseded by rv3 POL exception @ `dfafe3f` + rv4 runtime proof), rv1 `blocked` STOP, bootstrap text.

History (rv1 authoritative, superseded above; reason: rv2 terminal PLAN + live Route0 evidence discharge rv1 resume conditions and establish infeasibility-under-constraints): campaign finalized `blocked` (planner STOP, `.pdca/issue-80/rv1/planner-stop-blocked.md`); accepted basis = 80-K1 queue-ready + PG-globals unknown; NO live dispatch instruction — do not redispatch closed work. Resume ONLY on new user-provided means: (a) permitted compatible live route, or (b) permitted pinned-source access @06c837c for a bounded step. Counters N=1/r=1/n=1/3 preserved.

History (bootstrap text preserved, superseded above; reason: stale DO/open instruction alongside finalized STOP could mislead a recovering reader): Last boundary: campaign opened (bootstrap + step 80-K1 DO in the same dispatch); no prior accepted step. Accepted basis: supplied zero-reopen baseline + probe (c) above (unaccepted as campaign progress until step CHECK/ACT). Current step: 80-K1, Phase DO, Cycle 1, r1, attempt 1/3. Counters/history intact; defect history `none`. Next-step seed: planner boundary after 80-K1 CHECK (full PG-globals reinitialization viability vs process-per-lifetime boundary). Disposition: open. Resume: driver dispatches fresh `pdca-check` with `.pdca/issue-80/rv1/check-k1-handoff.md`; executor does not dispatch CHECK.

## Step records

### Step 80-K1

#### Current state

- task: `issue-80` · step: `80-K1` · form: `incremental` · specialized skill: `pdca-dotnet`
- mode: `autonomous`
- cycle: `N=1` · revision: `r=1` · attempt: `n=1`
- scope: `K1 knowledge only — one named native startup prerequisite post-healthy-close disposition + ruling; no product change` · status path: `.pdca/status/issue-80.md`
- goal: `establish whether a named native startup prerequisite is restored or remains unsatisfied after a healthy close and worker exit, and what that rules in/out for the next lifecycle decision` — the §PLAN record and campaign `## Original task` are authoritative
- phase: `ACT` · record: `completed` · outcome: `accepted (step only)`
- source: `campaign dispatch (frozen initial plan + step brief 80-K1)` · context refs: `.pdca/issue-80/rv1/`
- criteria: `80-K1 step acceptance in frozen plan (entry scope 80-K1)` — exact text in `.pdca/issue-80/rv1/plan-frozen-initial.md` (source: planner `ses_d8c335cadffeOBlH5nucmqP3cX`), not retyped here

#### Original task

Exact reference: campaign `## Original task` in this file (sole verbatim copy; this step demoted record does not duplicate it).

#### PLAN record

##### r1

Exact reference (complete original preserved unchanged, never rewritten): `.pdca/issue-80/rv1/plan-frozen-initial.md` — planner session `ses_d8c335cadffeOBlH5nucmqP3cX`, returned verbatim in the campaign dispatch for this bootstrap. Step scope/criteria identity: 80-K1 (see `#### Current state`).

#### Approval record

`not applicable: autonomous mode`

#### DO result

Unit 80-K1 (`candidate complete, awaiting CHECK` — not `done`, no verdict): named prerequisite = reinitialized PostgreSQL backend globals for a second `pgl_backend_main` startup; disposition after healthy close = **remains unsatisfied** (healthy close runs terminate pump + `pgl_setPGliteActive(0)` + atexit + partial `pgl_native_reset` shm/VFD/WAL only; bridge never reinitializes stale PG globals); poison/failed paths run none of those hooks via `OP_STOP`/failed-open stop. Ruling: latch-only reset ruled out; next decision must prove full globals reinitialization on a compatible host or keep the process-per-lifetime fail-closed boundary. Full finding: `.pdca/issue-80/rv1/k1/finding-80-k1.md` (file:line table + clean-vs-poison table + limits). Evidence (discovery only, exit 0 each; no build/test/engine run): `.pdca/issue-80/rv1/k1/01-reanchor.log` (anchor/tip identity, empty target diff), `02-open-close-paths.log` (open/close/worker excerpts), `03-reset-coverage.log` (reset call sites + docs/managed characterization). Zero product files changed; zero commits.

Addendum r1 (CHECK→DO round 1, action `80-K1-native-state-close-trace`; supersedes narrowly `finding-80-k1.md:15-27`, original kept): traced state **`my_exec_path`** (`native/src/pg_diagnostics.c:27-34`, set at `postgres_bridge.c:432` before backend start `:467-471`; pinned `native/patches/0002:11`). Healthy-close chain (terminate pump `:402-404`, hooks `:407-409`, release `:558-569` + `host_isolation.c:182-197`, join `:924`) never writes it (sole repo write `pg_diagnostics.c:32`) → remains populated, but second open overwrites at `:432` → benign, not the blocker. Broader external-globals claim downgraded to **cannot-resolve-from-static-evidence**; exact missing observation + compatible-host probe named (pinned `pglitec.c`/`ipc.c`/`postgres.c` bodies or readback of `my_exec_path`/`emit_log_hook` + second `pgl_backend_main` 99-vs-fail). Full addendum: `.pdca/issue-80/rv1/k1/finding-80-k1-addendum-r1.md`; trace log `.pdca/issue-80/rv1/k1/04-close-trace.log` (discovery exit 0; loader not rerun). Still zero product files changed; zero commits.

Addendum r2 (gather 2/2 final; appends, history kept): `my_exec_path` dropped (no in-repo emptiness requirement; `rg` only setter+patch). Selected **`worker` thread ownership + work-queue availability** (`postgres_bridge.c:550-555`): startup dependency thread-create+submit `:721-725` → `worker_main:574-606` → backend `:467-471`; healthy close pump `:402-404`, hooks `:407-409` (no worker-var writes), stop/return `:595-604`, join+`worker_created=false` `:688,924` → **RESTORED** (failed/poison also restore thread ownership). Ruling: worker availability not the reopen blocker; upstream PG-globals still-unverified-with-exact-missing-observation (pinned `pglitec.c`/`ipc.c`/`postgres.c` @ `06c837c…` absent, exit-1 diagnostic in log). Full: `.pdca/issue-80/rv1/k1/finding-80-k1-addendum-r2.md`; log `05-close-trace-r2.log`. Zero product files changed; zero commits.

#### CHECK record

Verdict: not accepted (criterion 80-K1 `unverified`; route `CHECK → DO`, action `80-K1-native-state-close-trace` round 1; counters unchanged N=1, r=1, n=1/3). Complete original persisted verbatim at `.pdca/issue-80/rv1/k1/check-verdict-r1.md` (read back before this write) and recorded here unchanged:

````text
Verdict: not accepted — 80-K1 is unverified. Route CHECK → DO for targeted evidence gathering, not a product change. Receipt resolved in owning worktree; end marker check-k1-handoff.md:451; status :20 agrees N=1, r=1, n=1/3. No prior defects.
Criterion 80-K1 UNVERIFIED: baseline excerpts distinguish healthy close from failed startup/poison (successful close_call invokes teardown hooks before worker release+join; failed OP_OPEN and poisoned OP_STOP take release path without those hooks — k1/02-open-close-paths.log:36-48,150-170,184-220). But evidence does not establish the named prerequisite (reinitialized backend globals) REMAINS UNSATISFIED. k1/03-reset-coverage.log:24-33,56-71 shows documented limits of pgl_native_reset and bridge cleanup, but does not trace a startup-required state through terminate pump, exit callbacks, and reset. Supports "do not assume latch-only reopen safe", not "required state known to survive teardown".
Finding (blocking, confirmed evidence gap): post-close state claim in k1/finding-80-k1.md:15-27 stronger than evidence. No implementation defect.
Correction — DO re-gather, action 80-K1-native-state-close-trace, round 1: obtain a baseline-bound observation identifying one concrete native state required by startup and tracing whether successful teardown leaves it restored or unsatisfied, including relevant pinned hook and callback definitions with exact file:line. If unresolvable, identify the exact missing observation for a compatible-host probe. Reuse existing path evidence; do not rerun incompatible loader check or change product code. Counters unchanged.
Limits: no live transition ran here; whole-goal acceptance not decided.
````

Round 2 verdict (complete original persisted verbatim at `.pdca/issue-80/rv1/k1/check-verdict-r2.md`, read back before gathering; counters unchanged N=1, r=1, n=1/3; gather 2/2 final for this proving action):

````text
Verdict: not accepted, CHECK→DO gather 2/2. Handoff r2 resolved, end marker :452, counters agree. Criterion frozen/judgeable, no PLAN defect. 80-K1 UNVERIFIED: trace shows bridge writes my_exec_path before backend startup; distinguishes healthy close (teardown hooks before worker exit) from failed/poison (bypass hooks). But: does not show what invoked upstream code does to my_exec_path; does not establish path must be empty before startup. Addendum withdrew broader stale-state claim without establishing a restored/unsatisfied prerequisite in its place (04-close-trace.log:9-74,96-116; 02:150-170,184-224; addendum:24-35).
Finding K1-evidence-gap blocking confirmed: path setter shows an open reaching it writes fresh runtime path — not post-close value, not whether retention prevents restart. No implementation defect.
Next action 80-K1-native-state-close-trace round 2/2: from permitted pinned sources, ONE actual startup precondition; tie startup dependency to state left by successful termination + exit callbacks + reset + worker exit, exact file:line. Keep my_exec_path ONLY if trace establishes a restart-relevant precondition; otherwise select ANOTHER concrete state. If pinned sources inaccessible, preserve exact diagnostic + identify state + observation needed from compatible host. A second-start return code alone would not establish which prerequisite was restored/unsatisfied.
````

Accepted verdict (complete original persisted verbatim at `.pdca/issue-80/rv1/k1/check-verdict-r3-accept.md`, read back; handoff r3 :452; criterion 80-K1 `MET — Restored`):

````text
Verdict: accepted for 80-K1. Route CHECK → ACT for step closure, then planner campaign decision. Handoff r3 :452; status :20,29-30 confirm N=1/r=1/n=1/3, gather 2/2; handoff matches frozen plan-frozen-initial.md:2; no criteria defect.
80-K1 MET — Restored: bridge native work slot ready for new startup request after healthy close + worker join. Startup depends on OP_OPEN reaching worker_main through that slot. Closing worker consumes pending, publishes completion, unlocks; join_worker clears worker_created. submit replaces request + rearms flags before dispatch. Establishes queue readiness beyond lifetime latch/worker exit. Failed OP_OPEN + poisoned OP_STOP also release worker but skip normal close hooks (k1/05-close-trace-r2.log:51-99,107-159).
Finding K1-evidence-gap resolved for this step: rules out stale bridge request-slot state as reason to add separate queue reset to next restart design. Does NOT show latch-clearing sufficient or upstream PG state reusable.
Limits: no live restart ran; pinned upstream teardown bodies unavailable (05:180-192). Record queue readiness — NOT the earlier backend-globals-stale claim — as accepted increment. Whole-goal acceptance open.
````

#### ACT record

Outcome: **accepted increment credited for step 80-K1** (CHECK verdict above; campaign stays running, whole-goal acceptance open — this is step closure, not campaign close). Accepted increment: **bridge native work slot / queue readiness restored after healthy close + worker join** — `OP_OPEN` can reach `worker_main` through the slot again; closing worker consumes `pending`, publishes completion, unlocks; `join_worker` clears `worker_created`; `submit` replaces request + rearms flags (`k1/05-close-trace-r2.log:51-99,107-159`). Supersede (narrow, with reason): earlier “backend-globals remain unsatisfied” claim (`finding-80-k1.md:15-27`, addendum r1) is superseded by the CHECK-accepted queue-readiness finding; stale-globals state is still unknown (upstream bodies unavailable, `05:180-192`) and is NOT recorded as accepted. Limits: no live restart ran; does not show latch-clearing sufficient or upstream PG state reusable. Handoff: planner boundary call decides next step (queue-ready + latch/queue ruled out as blocker + PG-globals unknown). Step ACT finalized: retrospective persisted below (source `.pdca/issue-80/rv1/k1/retro-report-80-k1.md`); record `completed`; no `done` for the campaign.

#### Lessons learned

Complete original persisted verbatim at `.pdca/issue-80/rv1/k1/retro-report-80-k1.md` (read back) and recorded here unchanged:

````text
## ACT retrospective — 80-K1
Handoff read through end marker k1-retro-handoff.md:335. ACT record confirms N=1, r=1, n=1/3; no counters consumed.
What worked: second gather traced concrete startup dependency through close/join/rearm of native request slot → narrow design conclusion: stale request-slot state does not justify separate queue reset. Preserved healthy-vs-failed/poison distinction without claiming PG restart (05:51-99,107-159; check-verdict-r3-accept.md:2-4).
Defects+lessons: (1) Evidence design — initial finding inferred stale globals from partial evidence; first gather traced my_exec_path without emptiness requirement; both gathers used before concrete prerequisite established (finding-80-k1.md:15-27; verdicts r1/r2). Lesson: start from exact startup dependency, trace teardown remainder; missing observation = unknown, not negative finding. (2) Handoff fidelity — r1 added third disposition absent from frozen criterion; blocked judgment; packaging-only reissue, nothing consumed (r1:445; r2:444-447; status:208). Lesson: carry canonical criterion verbatim; gaps stay in candidate section. (3) Decision-record consistency — ACT supersedes stale-globals claim but campaign summary still cites it as latch-only-reject reason (status:22-24,168); no downstream misuse yet; could mislead next planner. Lesson: align live decision summary with narrower conclusion + limits when superseding.
Limits: no live restart; pinned upstream teardown bodies unavailable (05:180-192); records-only retrospective; frozen outcome unaltered. Retrospective complete — ready for persistence.
````

#### Revision history

`none`

#### Defect history

`K1-evidence-gap | observed r1/n1 | fixes applied: 2 (gathers 1/2 + 2/2 final, within 2/2 budget) | evidence: .pdca/issue-80/rv1/k1/check-verdict-r1.md, check-verdict-r2.md, check-verdict-r3-accept.md; 04-close-trace.log, 05-close-trace-r2.log; finding-80-k1-addendum-r1.md, finding-80-k1-addendum-r2.md | last recurrence/escalation: resolved for this step (accepted), none, escalation not triggered`

#### Changed files

`.pdca/status/issue-80.md → created (campaign status, this write)`; `.pdca/issue-80/rv1/plan-frozen-initial.md → frozen plan pinned verbatim`; `.pdca/issue-80/rv1/probe/* → probe copies pinned (sha256-verified vs main-checkout sources)`; `.pdca/issue-80/rv1/sources/issue-80-* → issue #80 verbatim sources`; `.pdca/issue-80/rv1/k1/* → K1 finding + logs`; `.pdca/issue-80/rv1/check-k1-handoff.md → CHECK handoff`; `r1 re-gather: k1/check-verdict-r1.md → CHECK verdict pinned verbatim; k1/04-close-trace.log + k1/finding-80-k1-addendum-r1.md → traced-state evidence; check-k1-handoff-r1.md → refreshed handoff (new revision, prior kept unchanged)`; `r2: k1/check-verdict-r2.md + 05-close-trace-r2.log + finding-80-k1-addendum-r2.md; check-k1-handoff-r2.md (packaging fix), check-k1-handoff-r3.md (round-2 dispatch)`; `ACT: k1/check-verdict-r3-accept.md → accepted verdict pinned; k1-retro-handoff.md → retrospective handoff prepared (not run)` — no product files changed.

#### Git state

`status path: .pdca/status/issue-80.md — created this cycle · untracked (durable on disk, not committed)` — baseline supplied at creation: anchor `5124f7e8ab81c0c30c3e489742fa762a5b5ba933`, worktree branch `work/0.1.10-issue-80-engine-restart` at `b980a92003b22a9ecc4d76a59b17a0202109d113` (from verified `release/0.1.10` tip, same commit; release branch pre-existing local+remote, not recreated). No stage/commit/push performed; no status auto-commit; product tree unchanged apart from `.pdca/` artifacts above.

#### Progress log

Pointer: shared campaign log `## Progress log` (last section of this file). Step 80-K1, Cycle 1, r1, attempt 1/3. No second chronology.

## Campaign outcome

Outcome: `blocked` (planner STOP finalized in ACT; not `met`, not a pause). Accepted basis preserved: 80-K1 closed-accepted — queue readiness restored post-close, no separate queue reset needed (`05:51-99,107-159`). Cause/evidence/resume: see Stop verdict above + verbatim source `.pdca/issue-80/rv1/planner-stop-blocked.md`:

````text
STOP — blocked. Accepted basis: 80-K1 closed-accepted (queue readiness restored post-close, no separate queue reset needed — 05:51-99,107-159). PG process-global reuse unknown. Preserve N=1, r=1, n=1/3, history; no new step.
Blocking condition: local host glibc 2.35 cannot load staged payload; no permitted compatible live route established → blocks 80-A1, hence whole-goal completion. Pinned upstream lifecycle sources absent; permitted access not established → no ready static step. 80-A2..A4 open. Docs alone would not advance blocked behavior.
Resume condition: confirm either (a) permitted live route with compatible host + matching native payload able to distinguish backend reentry from latch refusal, or (b) permitted access to pglitec.c/ipc.c/postgres.c @06c837c for a bounded knowledge step. Source access alone does not clear live-evidence requirement. Resource block, not proof of unreachability. No product change/commit.
````

Residual: 80-A1..A4 unmet/unverified as above. Campaign-level retrospective pending (handoff prepared, not run here); this outcome is preserved with or without it (closure blocker recorded then).

Rv2 terminal outcome (appended 2026-12-14 by ACT; supersedes rv1 `blocked` disposition above — rv1 outcome preserved as history, reason: rv2 PLAN→ACT infeasible-under-constraints + live Route0 evidence): Outcome `unreachable`. Terminal PLAN STOP verbatim at `.pdca/issue-80/rv1/resume-rv2/planner-stop-resume-rv2.md` (planner `ses_d8be326d0ffeBtsOyXWEETNQ4j`); CHECK: not run. Cause: AGENTS.md §Domain invariants forbids second in-process lifetime required by 80-A1 — authorization blocker, not proven technical infeasibility (stock + experimental runs refused at managed/native latches before second native init; safe teardown/restart unproven either way). Residual: 80-A1..A4 unmet/unverified; resume requires explicit governing-instruction exception for sequential lifetimes after deterministic disposal (single-active, FIFO, fail-closed, ABI 8 binding); no new step; 80-K1 accepted preserved; N=1/r=1/n=1/3. ACT record `completed` 2026-12-14 after retrospective persisted (Lessons learned completed entry; report sha256 `f761c38c…`).

Rv4/EXIT outcome (appended 2026-12-14 by ACT in same write as Lessons learned rv4 completed entry; supersedes rv2 `unreachable` + rv1 `blocked` dispositions above for current state — both preserved as history, reason: rv3 POL exception @ `dfafe3f` removed authorization blocker, rv4 runtime restart proven live on candidate): Outcome `met` — whole-goal ACCEPTED, EXIT (done). Candidate `b8e20ad44f46179cf5e356e173446a3f0566a10f` (runtime `3776779e4c7e705faf9d26ea9e2d84cd611006ef` + A4 docs correction). 80-A1..A4 + 80-POL1/2 met per CHECK verdict (`check-verdict-runtime-accept.md`, sha256 `b729ca53…`). Limits: Linux x64 build9 payload only (no per-RID release qualification), no same-directory in-process proof (outside guarantee), per-lifetime retained allocations. Counters N=1/r=1/n=2/3. Git: branch `work/0.1.10-issue-80-engine-restart` @ `b8e20ad`; commits `b8e20ad` (A4 docs) + `3776779` (runtime) + `dfafe3f` (POL); status path untracked, never auto-committed; push/PR/merge left to user.

## Lessons learned

Complete original persisted verbatim at `.pdca/issue-80/rv1/campaign-retro-report.md` (read back) and recorded here unchanged (campaign-level retrospective completed; finalized `blocked` unchanged):

````text
Campaign retrospective complete; finalized blocked unchanged.
Defect 1 — Status bookkeeping: recovery Checkpoint (:92-98) still reads live (says DO/open, instructs dispatching initial CHECK) alongside finalized STOP (:30-32,202-212,229); a recovering reader could redispatch closed work (none recorded). Proposed: one authoritative recovery checkpoint updated in same write as boundary decision; bootstrap instructions as history.
Defect 2 — Handoff fidelity: r1 recheck packet added third disposition under "step acceptance (unchanged)" absent from frozen plan (r1:443-449); superseded packaging-only by r2 (r2:439-447; status:224); handoff rework only; no judgment under altered wording evidenced. Proposed: build packets from stable criterion ID + exact source ref; verbatim quotes; gaps in separate evidence block.
Transferable: (Recovery) write boundary outcome + recovery instruction together; closed record carries no live dispatch instruction. (Dispatch) criteria immutable to packaging; new evidence changes knowledge, not qualification.
Limits: records establish two orchestration defects, not their cause (template vs instructions vs execution); no separate bootstrap/recovery failure. No new verification/persistence performed. Ready for persistence.
````

Defect-1 correction applied in same write (see `## Checkpoint` authoritative pointer; bootstrap text preserved as History with reason). No history rewritten.

Resume rv2 re-entry entry (appended 2026-12-14 by ACT; prior campaign retrospective above kept unchanged): `pending: retrospective not yet conducted` for the rv2 invocation — handoff prepared at `.pdca/issue-80/rv1/resume-rv2/retro-handoff-resume-rv2.md` for driver dispatch to `pdca-check` (retrospective mode, parent-only scope). Closure blocker: raw retrospective report not yet routed back to executor; ACT record therefore stays `open` with rv2 `unreachable` outcome preserved; no fallback analysis by driver/executor (act.md §Single-writer completion). On report arrival executor persists it verbatim/by exact reference here and publishes `record: completed` in the same write.

Completed entry (appended 2026-12-14 by ACT on report arrival; pending slot above now completed, all prior entries untouched): complete original persisted verbatim at `.pdca/issue-80/rv1/resume-rv2/campaign-retro-report-resume-rv2.md` (checker `ses_d8bde78a3ffeS8vBHkZiJXHt4K`, sha256 `f761c38c5a57b24941e40a24463f77be653a9d84157c79c661819ee7a81761ed`, read back) and recorded here unchanged:

````text
### Campaign retrospective — issue-80 / resume-rv2
Handoff and recovery — Missing end marker blocked closure. First handoff ended line 61 without <!-- end CHECK handoff -->. Retrospective stopped, needed second dispatch. Retry read same file through marker line 62; executor SHA-256 929623f78d80cb08a61adf9a5a9657531e248e38bb53cea4fb1e623860276a85. Proposed: include expected end marker in retrospective handoff template and confirm on executor read-back before dispatch. Evidence does not establish whether omission originated in template or assembly.
Dispatch instructions — First dispatch misstated required payload. Said file contained both check.md and ACT retrospective section, while handoff itself (lines 6-7, 32-34) specified ACT retrospective only. Retry clarified rule. Proposed: make dispatch description mode-specific, align with packaged contract. Mismatch created ambiguity, but recorded blocker was missing marker, not omission of check.md.
Transferable lesson: Before dispatch, check handoff contains contract for assigned mode and ends with required marker. On packaging failure, retry handoff without reopening frozen decision or counting another attempt.
No other campaign-level defect established by supplied evidence. Frozen outcome and counters N=1/r=1/n=1/3 unchanged.
Completion signal: Retrospective analysis complete; report ready for executor persistence in ## Lessons learned.
````

Resume rv3 completed entry (appended 2026-12-14 by ACT on report arrival; prior entries untouched): complete original persisted verbatim at `.pdca/issue-80/rv1/resume-rv3/campaign-retro-report-resume-rv3.md` (retrospective checker `ses_d8b925db6ffeVkaTnQrWJvGRDS`, handoff `4ee29de6…` read through marker :60, sha256 `fe66c989c9e267aea2bfe7235b63932cba6555df6944e25a623e9764299fb13a`, read back) and recorded here unchanged:

````text
ACT retrospective — resume-rv3, parent orchestration only. Defects: (1) Producer-model basis arrived after dispatch — first handoff deferred independence to dispatch, tiers+session ID insufficient; pending until scout profile bindings; propose carry host basis first, state why profile applies/override known; producer per-session model not directly observed. (2) Initial package missed part of criterion + prohibited artifact — initial check missed guarantees, needed gather; retro handoff lists 01-agents-diff.patch under .pdca/ despite CHECK forbidding copied diffs; recheck used targeted log not patch; propose package observations vs exact criterion, keep diffs in checkout; why incomplete/unrelied unclear. (3) First substantive CHECK report not durably referenced in closure packet — retro handoff points to session/summary, no exact ref to complete round-one report (:53,57); closure depends on summary; propose persist raw return/pin ref before gather; absent from packet ≠ unavailable elsewhere. Transferable: bind independence at dispatch; package full-criterion observations without copying artifacts; preserve every substantive return incl intermediate CHECKs. Completion signal ready; frozen outcome/counters unchanged.
````

Resume rv4 completed entry (appended 2026-12-14 by ACT on report arrival; prior entries untouched): complete original persisted verbatim at `.pdca/issue-80/rv1/resume-rv4/campaign-retro-report-resume-rv4.md` (retrospective checker `ses_d8abdce75ffeQx72r73xhlhXwh`, handoff `d19b6bf5…` read through marker :63, sha256 `e3c084fa8b8a70f231a29bb42f7118ff45f137ce25fb1e60616e45aa770b9886`, read back) and recorded here unchanged:

````text
ACT retrospective — Issue #80, resume-rv4. Parent orchestration only. Defects: (1) Independence evidence arrived after dispatch — first rv4 CHECK handoff deferred basis to dispatch, tiers+session ID insufficient, pending until profile observations; propose include host binding + why applies + residual assumption explicitly; why omitted unclear. (2) Intermediate CHECK reports not pinned at routing boundary — retro handoff :54 says first rv4 CHECK report not separately persisted, later summaries only; final has exact ref but first gather rationale unrecoverable verbatim; propose pin each consequential return before acting, mark absent not summary; packet gap not transcript loss. (3) Recovery fields lagged behind re-entry/closure — status :5,102 still unreachable + old STOP authoritative while :302-312 record re-entry/ACT state; recovering driver could stop at superseded instruction; none observed; propose keep one authoritative current checkpoint updated at re-entry/closure, old STOPs explicitly superseded. Transferable: at phase boundary record current instruction + raw justifying report + dispatch prerequisite together; summary not substitute. Completion signal ready; N=1/r=1/n=2/3 unchanged.
````

Closure note (same write): defect-3 recovery-field lag corrected above (Campaign state Status + Checkpoint authoritative now current; old STOPs explicitly superseded, preserved). ACT record rv4 flipped `completed`; Campaign outcome `met`/EXIT (above). Changed files this ACT: this status file (append revisions + fields above); `resume-rv4/check-verdict-runtime-accept.md` pinned; `resume-rv4/campaign-retro-report-resume-rv4.md` pinned; `resume-rv4/retro-handoff-resume-rv4.md` prepared (dispatch not run by executor; report routed back by driver). Git: branch `work/0.1.10-issue-80-engine-restart` @ `b8e20ad44f46179cf5e356e173446a3f0566a10f`; commits `b8e20ad` + `3776779` + `dfafe3f`; status untracked, never auto-committed; no new commits this ACT. Evidence refs: `logs/27a,27b,27c,27d,30,32,35*,36a,36b,37,38a,39*,40` + `do-report.md` + `38b-docs-boundary-observation.md` (sha `0a863b7b…`).

## Resume revision rv2 (2026-12-14, appended; history above preserved)

Counters preserved N=1/r=1/n=1/3 (no reset, no bump); K1 closed work not redispatched. Resume conditions met and used:
(a) permitted compatible live route — new WSL Ubuntu-24.04 (glibc 2.39) installed `--web-download` exit 0 after one
`RegisterDistro/WSAETIMEDOUT` exit 255 (`.pdca/issue-80/rv1/resume-rv2/04-route0-install.log`, `05-…`); verified root/no-OOBE
24.04.5 + GLIBC 2.39 (`09-…`, `10-…`). WSL interop from Ubuntu-22.04 is bursty (`UtilAcceptVsock 110` exit 1 /
`WSAETIMEDOUT` exit 255, healthy windows exit 0; cmd-wrapper + retries used, logs `02/07/08/14-…`).
(b) pinned-source access authorized ("доступ к апстрим исходникам разрешаю") — postgres-pglite@06c837c… + pglite-rs@0062c8c…
shallow-fetched (exit 0, `11-fetch-upstream.log`) to `resume-rv2/upstream/` (uncommitted scratch, not vendored).

Live results (stock linux-x64 payload sha `a0021a18…` tar / `ecbfccf…` .so, SDK 11.0.101 in-distro, build exit 0):
stock probe life1 PASS (pid=892, own-DB readback) + clean dispose, life2/life3 managed-latch refusal `ok=1/3` (`15-…`);
experimental staging-copy probe (managed latch bypassed in copy only, product untouched, stock payload) life1 PASS
(pid=621) + dispose, life2/life3 NATIVE refusal `Only one PostgreSQL engine lifetime is supported (native status 2)` (`17-…`).
Static: healthy close skips PG `proc_exit` via `exit(99)` trampoline; `pgl_native_reset` clears only flags/MyProcPort/
shmem-ptrs/fd/xlog; bridge `state` latch (`postgres_bridge.c:718,926`) always ends healthy close at state=2 — full
finding `.pdca/issue-80/rv1/resume-rv2/finding-resume-static.md`; DO report `.pdca/issue-80/rv1/resume-rv2/do-report-resume-rv2.md`.
Disposition: resume conditions discharged with live evidence; 80-A1 still unmet (two latches + PG-globals re-entry
untested); next step = planner candidate direction (fail-closed dual-latch relax + native rebuild in 24.04 + decisive
≥2-lifetime probe). Campaign remains blocked pending that direction (STOP above preserved as history, not rewritten).
Git: branch `work/0.1.10-issue-80-engine-restart` @ `b980a92…`, product diff empty, commits none, status never auto-committed.

### ACT finalization rv2 (2026-12-14, appended)

Route `PLAN → ACT` (terminal, no new step, no DO/CHECK verdict by ACT). Originating outcome recorded unchanged:
original task infeasible under stated constraints → campaign `unreachable`; CHECK: not run (marked absent, never
reconstructed); no `PASS`, no `done`. STOP original pinned verbatim: `.pdca/issue-80/rv1/resume-rv2/planner-stop-resume-rv2.md`
(planner `ses_d8be326d0ffeBtsOyXWEETNQ4j`, sha256 `bddfb64d8f8a96901942215e5de50805cd999a99f52b7f28386be47bd780cb28`).
Prior resume artifacts preserved: `do-report-resume-rv2.md`, `finding-resume-static.md`, `11-fetch-upstream.log`
(pinned SHAs postgres-pglite@06c837c…, pglite-rs@0062c8c…), `15-route0-probe-stock.log`, `17-route0-probe-exp-retry.log`.
Git state: branch `work/0.1.10-issue-80-engine-restart` @ `b980a92003b22a9ecc4d76a59b17a0202109d113`; product diff empty;
commits this ACT: none; status path `.pdca/status/issue-80.md` untracked, never auto-committed. Changed files (this ACT):
this status appends (Campaign state/Checkpoint/Stop verdict/Campaign outcome/Lessons pending/this subsection/progress line);
`resume-rv2/planner-stop-resume-rv2.md` → STOP pinned; `resume-rv2/retro-handoff-resume-rv2.md` → retrospective handoff prepared.
Retrospective: handoff ready for driver dispatch (§Lessons learned pending entry); DISPATCH NOT RUN by executor;
closure blocker = raw report not yet routed back — ACT record stays `open`, outcome preserved, no fallback analysis.
Residuals for user: resuming requires explicit AGENTS.md §Domain-invariants exception for sequential same-process
lifetimes after deterministic disposal; single-active/FIFO/fail-closed/ABI 8 remain binding thereafter.

Final closure (2026-12-14, appended): retrospective report received from checker `ses_d8bde78a3ffeS8vBHkZiJXHt4K`,
pinned verbatim at `.pdca/issue-80/rv1/resume-rv2/campaign-retro-report-resume-rv2.md` (sha256
`f761c38c5a57b24941e40a24463f77be653a9d84157c79c661819ee7a81761ed`) and recorded in `## Lessons learned`
completed entry (prior retrospective + pending entry preserved). ACT record `completed` published in same write;
outcome unchanged `unreachable`; CHECK: not run; N=1/r=1/n=1/3; no commits (status never auto-committed), product diff empty.

## Resume revision rv4 — runtime-restart step opened (2026-12-14, appended by DO; history above preserved)

Counters preserved N=1/r=1/n=1/3 (no reset, no bump); POL1/POL2 accepted @ dfafe3f and 80-K1 acceptance preserved; historical STOPs preserved unchanged. Checkpoint/predecessor verified before first product write: branch `work/0.1.10-issue-80-engine-restart` @ `dfafe3f2de53a63ac981a6ad70944f630d90a5d3`, product diff empty (only this untracked status file). Runtime-restart step opened as sole writer under this entry: scope = second usable engine lifetime same process after deterministic disposal, no overlap (80-A1), single-active/shared/FIFO/signatures (80-A2), failed/poison fail-closed (80-A3), docs+header sequential boundary + ABI 8 agreement only once proven (80-A4). Frozen brief pinned unchanged at `.pdca/issue-80/rv1/resume-rv4/plan-runtime-restart-rv4.md` (planner `ses_d8b8cdef9ffeoiAMV9y0z4n9yx`, sha256 `a233dc214b26914b24b19316145aa22a86654129d2e5b78c4deedf8d2807b036`); evidence root `.pdca/issue-80/rv1/resume-rv4/`. Candidate design to prove live: dual-latch relax fail-closed (managed lifetime state reusable only after clean dispose; bridge `state`→0 only after proven-healthy OP_CLOSE) + per-lifetime bridge resets proven necessary; decisive ≥2-lifetime probe in Ubuntu-24.04 vs rebuilt candidate payload decides (guard-pass alone insufficient). No CHECK dispatched by DO.

### DO result — runtime-restart step (2026-12-14, candidate complete awaiting CHECK; counters N=1/r=1/n=1/3 preserved)

Design proven live: dual-latch relax fail-closed (managed `LifetimeState` reusable only after clean dispose, bridge `state`→0 only after proven-healthy OP_CLOSE; Active/Poisoned reject before FS mutation) + patch 0006 cache resets at healthy close (relcache incl. critical*Built flags/in_progress/EOXact, relfilenumbermap, typcache, namespace, smgr force-close/destroy, ipc atexit re-register) + cancel-watermark reset at open + postmaster-alive fds forgotten at close. Latch-only disproven (life2 SIGSEGV gdb1); bt-guided chain gdb6→gdb10 in logs. Candidate `3776779e4c7e705faf9d26ea9e2d84cd611006ef` on `work/0.1.10-issue-80-engine-restart` (13 product files, status never committed, no push). Decisive probe vs rebuilt Ubuntu-24.04 glibc-2.39 payload build9 (bridge sha `4755b21d…`): mode A exit 0 — life1/life2/life3 PASS own-DB (pid 12207), overlap rejected, response-limit poison → fail-closed; mode B exit 0 — failed-startup status 4 → fail-closed. Tests: unit 194/194 exit 0 (×2), solution/smoke/integration host builds 0 warnings, integration in-distro 39/39 exit 0 (dotnet-run MTP form). Smoke single-lifetime expectation updated to sequential contract (authority: issue Expected + frozen 80-A1 + POL; unit/integration baselines untouched, fixture comment only). Full report `.pdca/issue-80/rv1/resume-rv4/do-report.md`; design `finding-design.md` + Addendum; evidence `logs/` (27a/27b PASS). Residuals: same-dir reopen unproven (out of 80-A1 scope), per-lifetime leaks, plpgsql/fmgr/plan-cache depth + Win/macOS payloads unproven here, full smoke pipelines not run. No CHECK dispatched.

### ACT record resume-rv4 (2026-12-14, appended by ACT; CHECK→ACT whole-goal ACCEPTED, EXIT-ready pending retrospective)

Route `CHECK → ACT` accepted (local + whole-goal). Verdict pinned verbatim at `.pdca/issue-80/rv1/resume-rv4/check-verdict-runtime-accept.md` (checker `ses_d8abdce75ffeQx72r73xhlhXwh`, sha256 `b729ca536b35bce5859642c2004a52745274ee39fb4ddf26d3fd1a23d0ecfcb6`; independence deepseek.jsonc:39-43 + self-match with residual assumption; handoff r4 `6124ed4a…` read through marker :401). Candidate `b8e20ad44f46179cf5e356e173446a3f0566a10f` (runtime `3776779` + docs correction) meets all six frozen criteria: 80-A1 met (27a 3 lifetimes distinct dirs own-DB dispose; stock refused 2nd), 80-A2 met (36a transition/overlap/FIFO/TXN; 4 targeted integration PASS; API identical net10/11 683; suites 194/194 + 39/39), 80-A3 met (27a/27b poison/failed fail-closed, no dir created), 80-A4 met (40 correction lifecycle/ABI/txn/parity/header match distinct-dir + no-overlap/fail-closed; provider-contract:42 PoC not conflicting; header/ABI agree build9 ABI8/16-byte exit0 36b), 80-POL1 met (rv3 03 log + AGENTS.md @dfafe3f), 80-POL2 met (this status: STOPs/counters preserved, history append-only). Evidence reuse accepted: docs/header-comment delta only, no rebuild/rerun needed, build9 receipts applicable (not a fresh-build claim). Limits/residual: no same-directory in-process proof (outside guarantee by corrected docs), no per-RID release qualification, per-lifetime retained allocations; push/PR/merge left to user (never auto). Counters N=1/r=1/n=2/3 preserved; historical STOPs/K1/POL records preserved unchanged above. ACT record `completed` 2026-12-14 on retrospective arrival (driver-routed raw report from `ses_d8abdce75ffeQx72r73xhlhXwh`, pinned `.pdca/issue-80/rv1/resume-rv4/campaign-retro-report-resume-rv4.md` sha256 `e3c084fa…`, handoff `d19b6bf5…` read through marker :63; dispatch was NOT run by executor). Campaign EXIT (done) published in same write as Lessons learned rv4 completed entry + Campaign state/Checkpoint/outcome updates above. Git: branch `work/0.1.10-issue-80-engine-restart` @ `b8e20ad44f46179cf5e356e173446a3f0566a10f`; commits `b8e20ad` + `3776779` + `dfafe3f`; status untracked, never auto-committed; no new commits this ACT. Changed files (ACT): this status file; `resume-rv4/check-verdict-runtime-accept.md`; `resume-rv4/campaign-retro-report-resume-rv4.md`; `resume-rv4/retro-handoff-resume-rv4.md`. Push/PR/merge left to user.

## Progress log

2026-12-14T09:18:17Z | DO | r1 | n1 | campaign bootstrap: anchor + release/0.1.10 verified, persistent worktree created (branch from release tip), probe/plan sources pinned | .pdca/issue-80/rv1/k1/01-reanchor.log
2026-12-14T09:19:23Z | DO | r1 | n1 | step 80-K1 DO candidate complete (discovery only, exit 0); finding persisted, CHECK handoff prepared (not dispatched) | .pdca/issue-80/rv1/k1/finding-80-k1.md
2026-12-14T09:23:20Z | CHECK→DO | r1 | n1 | CHECK verdict not accepted (80-K1 unverified) persisted verbatim; defect K1-evidence-gap recorded (fixes 0→1 pending re-gather) | .pdca/issue-80/rv1/k1/check-verdict-r1.md
2026-12-14T09:23:20Z | DO | r1 | n1 | re-gather action 80-K1-native-state-close-trace round 1 complete (discovery exit 0, loader not rerun); my_exec_path traced, addendum supersedes finding:15-27 narrowly, refreshed handoff prepared | .pdca/issue-80/rv1/k1/finding-80-k1-addendum-r1.md
2026-12-14T09:25:23Z | DO | r1 | n1 | handoff packaging correction only (no new gather, gather count unchanged): r2 reissued with exact frozen 80-K1 criterion, addendum as candidate evidence only + honest unverified note; r1 superseded, priors untouched | .pdca/issue-80/rv1/check-k1-handoff-r2.md:452
2026-12-14T09:27:17Z | CHECK→DO | r1 | n1 | CHECK verdict round 2 (not accepted, gather 2/2 final) persisted verbatim before gathering; K1-evidence-gap fix attempt 2 | .pdca/issue-80/rv1/k1/check-verdict-r2.md
2026-12-14T09:27:17Z | DO | r1 | n1 | gather 2/2 complete (discovery exit 0, absence exit 1 recorded); worker-thread state RESTORED traced, my_exec_path dropped, upstream bodies absent diagnostic kept, handoff r3 prepared | .pdca/issue-80/rv1/k1/finding-80-k1-addendum-r2.md
2026-12-14T09:29:24Z | ACT | r1 | n1 | CHECK accepted (80-K1 MET Restored); step ACT closure recorded, K1-evidence-gap resolved (fixes=2), stale-globals claim superseded narrowly, retrospective handoff prepared (not run); campaign running, disposition open | .pdca/issue-80/rv1/k1/check-verdict-r3-accept.md
2026-12-14T09:31:23Z | ACT | r1 | n1 | step retrospective persisted verbatim + lesson-3 summary correction (latch reject rests on PG-globals-unknown/no-live-proof); step ACT finalized closed-accepted; campaign running, disposition open | .pdca/issue-80/rv1/k1/retro-report-80-k1.md
2026-12-14T09:34:02Z | ACT | r1 | n1 | planner boundary STOP persisted verbatim; campaign finalized blocked (not a pause), N=1/r=1/n=1/3 preserved, no new step; campaign retro handoff prepared (not run) | .pdca/issue-80/rv1/planner-stop-blocked.md
2026-12-14T09:35:29Z | ACT | r1 | n1 | campaign retrospective persisted verbatim; Defect-1 checkpoint correction (one authoritative recovery pointer, bootstrap preserved as history); final ACT bookkeeping complete, nothing awaits a gate | .pdca/issue-80/rv1/campaign-retro-report.md
2026-12-14T10:32:12Z | DO | r1 | n1 | resume rv2 Route0: Ubuntu-24.04 (glibc 2.39) installed+verified, stock probe life1 PASS/life2-3 managed refusal ok=1/3, exp copy probe native-latch refusal status2, pinned upstream fetched+static finding; N=1/r=1/n=1/3 preserved, no product change/commits | .pdca/issue-80/rv1/resume-rv2/do-report-resume-rv2.md
2026-12-14T10:37:46Z | ACT | r1 | n1 | resume rv2 PLAN→ACT terminal finalized: outcome unreachable (infeasible-under-constraints, AGENTS.md authorization blocker), STOP pinned verbatim, CHECK not run, ACT record open pending retrospective (handoff prepared, not dispatched by executor), N=1/r=1/n=1/3 preserved, no commits | .pdca/issue-80/rv1/resume-rv2/planner-stop-resume-rv2.md
2026-12-14T10:38:51Z | ACT | r1 | n1 | packaging-only fix (no counter consume): appended `<!-- end CHECK handoff -->` to retro handoff (prefix byte-identical, sha b3019fbb…→929623f7…), read back through marker line 62; retrospective mode omits check.md per handoff.md:18-19; ACT record stays open pending retrospective | .pdca/issue-80/rv1/resume-rv2/retro-handoff-resume-rv2.md
2026-12-14T10:39:57Z | ACT | r1 | n1 | final closure: retrospective persisted verbatim (sha f761c38c…), Lessons learned completed entry appended (prior entries preserved), ACT record completed, outcome unreachable unchanged, N=1/r=1/n=1/3, no commits | .pdca/issue-80/rv1/resume-rv2/campaign-retro-report-resume-rv2.md
2026-12-14T12:00:21Z | DO | r1 | n1 | resume rv3 docs-only blocker-removal: planner brief pinned (sha d8630d9a…), AGENTS.md domain-invariant amended (at-most-one-active, sequential after deterministic clean disposal, fail-closed retained), committed AGENTS.md only dfafe3f on work branch, status entry appended after historical STOPs (preserved), N=1/r=1/n=1/3 preserved, runtime feasibility still open, CHECK handoff prepared not dispatched | .pdca/issue-80/rv1/resume-rv3/plan-resume-rv3.md
2026-12-14T12:03:19Z | DO | r1 | n1 | resume rv3 CHECK→DO gather 80-POL1-retained-invariants round 1/2 (evidence only, no product change/commit, counters unchanged): candidate dfafe3f vs parent b980a92 AGENTS.md:74 guarantee comparison persisted (exit 0), DO-report addendum appended | .pdca/issue-80/rv1/resume-rv3/03-retained-invariants.log
2026-12-14T12:04:01Z | DO | r1 | n1 | resume rv3 recheck handoff r2 packaged (packaging only, no product change/commit, counters unchanged): complete check.md inline + candidate/evidence/independence refs, read back through end marker :261 | .pdca/issue-80/rv1/resume-rv3/check-handoff-resume-rv3-r2.md
2026-12-14T12:05:35Z | ACT | r1 | n1 | resume rv3 CHECK→ACT accepted (local only, POL1+POL2 met): verdict pinned verbatim (sha 604ef69d…), ACT record appended after rv3 entry (STOPs/K1/history preserved, N=1/r=1/n=1/3, 80-A1..A4 unverified), retrospective handoff prepared not dispatched (ACT open, closure blocker recorded), no new commits | .pdca/issue-80/rv1/resume-rv3/check-verdict-resume-rv3-accept.md
2026-12-14T12:06:37Z | ACT | r1 | n1 | resume rv3 final closure: retrospective persisted verbatim (sha fe66c989…), Lessons learned completed entry appended (prior entries preserved), ACT record completed for POL increment, outcome unchanged (80-A1..A4 unverified, runtime open), N=1/r=1/n=1/3, no new commits | .pdca/issue-80/rv1/resume-rv3/campaign-retro-report-resume-rv3.md
2026-12-14T12:14:11Z | DO | r1 | n1 | resume rv4 runtime-restart step opened: checkpoint verified @ dfafe3f product-clean, frozen brief pinned (sha a233dc21…), plan ready logged before DO start, evidence root resume-rv4/, counters N=1/r=1/n=1/3 preserved | .pdca/issue-80/rv1/resume-rv4/plan-runtime-restart-rv4.md
2026-12-14T12:14:11Z | DO | r1 | n1 | resume rv4 DO started (sole writer, runtime-restart step only): dual-latch fail-closed candidate design under live-probe decision, no CHECK dispatched | .pdca/issue-80/rv1/resume-rv4/plan-runtime-restart-rv4.md
2026-12-14T15:52:00Z | DO | r1 | n1 | resume rv4 candidate complete: dual-latch + patch0006 cache resets proven live (probeA lives-ok=3/3 + poison fail-closed exit0, probeB failed-startup exit0, unit194/194, integration39/39 in-distro), committed 3776779 product-only, CHECK handoff prepared not dispatched | .pdca/issue-80/rv1/resume-rv4/do-report.md
2026-12-14T16:09:55Z | DO | r1 | n1 | resume rv4 CHECK->DO gather 1/2 (evidence only, candidate unchanged @3776779, no commits): modeC transition/overlap/FIFO/txn-after-reopen PASS exit0, API surface identical net10/net11 (683 lines, zero diff), ABI8 live receipt vs build9 + docs observations incl. provider-contract:42 mismatch recorded; addendum appended to DO report | .pdca/issue-80/rv1/resume-rv4/do-report.md
2026-12-14T16:10:49Z | DO | r1 | n1 | resume rv4 recheck handoff r2 packaged (packaging only, no product change/commit, counters unchanged): complete check.md + coder/dotnet sections verbatim, candidate 3776779 + prior/new gather refs incl. independence deepseek.jsonc:39-43 self-match, read back through end marker :403, not dispatched | .pdca/issue-80/rv1/resume-rv4/check-handoff-runtime-restart-rv4-r2.md
2026-12-14T16:13:31Z | DO | r1 | n1 | resume rv4 round 2/2 observation pinned + recheck handoff r3 packaged (pin/packaging only, no product/docs edit or commit, counters unchanged): scout docs-boundary observation pinned (docs unqualified by directory, same-dir runtime unproven), DO-report round2 addendum appended, handoff r3 read back through end marker :406, not dispatched | .pdca/issue-80/rv1/resume-rv4/38b-docs-boundary-observation.md
2026-12-14T16:17:07Z | DO | r1 | n2 | resume rv4 A4 corrective edit n=1->2 (docs/header only, committed b8e20ad on 3776779): sequential boundary qualified to different data directories (bootstrap:17,19,31 native-abi:8,35,45 transactions:5 parity header:52-56), fail-closed/no-overlap preserved, provider-contract:42 kept, comment-only header (no __LINE__) so no rebuild and build9/ABI8 evidence reused; correction handoff r4 prepared not dispatched | .pdca/issue-80/rv1/resume-rv4/logs/40-a4-correction.log
2026-12-14T16:18:39Z | ACT | r1 | n2 | resume rv4 CHECK->ACT whole-goal ACCEPTED (local+whole-goal PASS, EXIT-ready): verdict pinned verbatim (sha b729ca53...), ACT record appended (A1-A4+POL1/2 met, counters N=1/r=1/n=2/3, STOPs/history preserved, limits: no same-dir proof, no per-RID qualification), retrospective handoff prepared not dispatched (ACT open pending raw report, closure blocker recorded), no new commits | .pdca/issue-80/rv1/resume-rv4/check-verdict-runtime-accept.md
2026-12-14T16:19:41Z | ACT | r1 | n2 | resume rv4 EXIT (done): retrospective pinned verbatim (sha e3c084fa...), Lessons learned rv4 completed entry appended (priors untouched), ACT open->completed + Campaign outcome met/EXIT + Campaign state/Checkpoint authoritative updated (old unreachable STOPs explicitly superseded, preserved), counters N=1/r=1/n=2/3, candidate b8e20ad, no new commits, push/PR left to user | .pdca/issue-80/rv1/resume-rv4/campaign-retro-report-resume-rv4.md
