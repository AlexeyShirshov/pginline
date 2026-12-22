# issue-90

## Campaign state
Status: running
Form: incremental   Overlay: pdca-dotnet (pdca-coder + project overlay .opencode/skills/dotnet-pdca-overlay/SKILL.md)
Goal: Queries/prepared statements can request binary-format results and decode values through binary codecs, avoiding text serialization round-trips for supported types (verbatim G-90, plan-r1).
Global acceptance: issue #90 Expected (above) for the whole goal; step-1 acceptance is the managed boundary (a) only per PLAN трактовка — live (b) is remainder of the whole goal, not claimed by this step.
Recipe: per-criterion machine receipts at the managed boundary (synthetic wire input / captured request bytes); baseline @8442827 build 0 warnings/0 errors, unit 203/203/0/0 (probe); comparability = same candidate, full unit suite.
Allowed surface: managed layer only (src/PgInline/**/*.cs), new tests in tests/PgInline.Tests, docs statements about binary results; native/ABI untouched.
Increment unit: one accepted step = step-1-binary-smin candidate satisfying D-90-1..5 + R-90-1 at managed boundary (a).
Floor: —   Target: whole-goal #90 (later steps: R types formats + live boundary)
Preparation ref: .pdca/issue-90/rv1/plan-r1.md@r1 (PLAN #90 r1, verbatim) + .pdca/issue-90/rv1/probe-report.md (supplied bounded probe P-90-PROBE-1, verbatim)
Commit policy: none (DO step-1: no commits; integration by patch per AGENTS.md)
Constraints: no ABI/native changes (native needed → stop at PLAN boundary for the live step); baseline tests unchanged (backward-compatible mode, pdca-coder §Existing-test compatibility; no named-test-change authorization); S_min serialize definitions not redefined silently; CRLF; folders 5–7 (max 10); per-criterion receipts.
Effort accounting: no cutoff; elapsed recorded as accounting only.
Baseline evidence: probe baseline @8442827 (build exit 0, 0 warnings/0 errors; unit exit 0, 203 total/203 passed/0 failed/0 skipped) — supplied comparable basis, logs in probe scratch /tmp/opencode/issue90-probe/baseline-build.log and baseline-test.log (2026-12-22 probe session).
Evidence root: .pdca/issue-90/rv1/
Steps: step-1-binary-smin → basis 8442827 → credited: accepted at managed boundary (a) — S_min binary request/wire/decode/refusal/parity, test basis 203→259 → verdict: accepted (CHECK r3) → evidence: .pdca/issue-90/rv1/check-report-r3.md, .pdca/issue-90/rv1/trx-digest-r2.json
Current step: step-1-binary-smin   Phase: ACT   Cycle: 1   Plan revision: r1   Attempt: 2/3
Next-step seed: remainder R types (Numeric, text/varchar/char, JSON/JSONB/JsonObject, Enum/Domain, arrays/ranges/multiranges/composites, custom encode-only codecs) + live boundary (b) under running-integration-tests route.
Accepted knowledge: probe @8442827 — binary path is text-only end-to-end in managed layer (BindValues Count(0) WireRequest.cs:101; ReadFields gate WireResult.cs:111-112; PgField.Format never read; no binary-decode members) → scope: managed layer at 8442827 → evidence: .pdca/issue-90/rv1/probe-report.md → superseded? no.
Accepted knowledge (step-1, CHECK r3): managed binary result delivery works behind `PgCommandOptions.ResultFormat` — all-columns binary Bind codes, opt-in Parse/ReadRowValues acceptance, PgResult.BinaryRows / reader _binaryRow, inverse decoders for the S_min cohort, explicit NotSupported refusals for remainder types; live delivery remains blocked by the native validator (postgres_bridge.c:851) → scope: managed boundary (a) of step-1 → evidence: .pdca/issue-90/rv1/check-report-r3.md, .pdca/issue-90/rv1/trx-digest-r2.json → superseded? no.
Assumptions and unknowns: live engine acceptance of binary result codes unverified (no qualified glibc≥2.39 route in this environment; probe Q5). Known native restriction found by DO on 2026-12-22: native/src/postgres_bridge.c valid_body 'B' returns result-count==0 (:851, comment :804) — live binary delivery requires a separately authorized native change in a later step; step-1 acceptance stays managed-boundary (a) per PLAN.
Rejected approaches: none recorded yet.
Deferred: R-type binary formats → trigger: later step PLAN; live boundary (b) → trigger: authorized native change + qualified live route (glibc≥2.39).
Blockers: live step blocked by native validator restriction (postgres_bridge.c:851) and unqualified local live route; step-1 (managed boundary) not blocked by them.
Protected/foreign: native/**, ABI version; baseline tests (backward-compatible).
Decisions: baseline-test conflict resolved by design without test edits — existing 2-arg WireResult.Parse keeps text-only contract (frame OID Int32/23 in Parse_RejectsBinaryFormatField); binary acceptance lives in a separate opt-in overload/path so the baseline test semantics are preserved verbatim. Producer binding: pdca-executor (DO) session host model Muse Ember 1.1 (opencode-go/muse-ember-1.1); effective reasoning effort not exposed by host in this session (not invented).
Defect history: none.
Checkpoint: —
Pending approval ref / Approval record: DO authorized by driver dispatch for step-1 (PLAN #90 r1) in this session; no separate approval slot (driver brief is the start signal for this step).

## Original task

Issue #90 (https://github.com/AlexeyShirshov/pginline/issues/90) body verbatim:

## Summary

Complex values currently use PostgreSQL text codecs. Binary-format query result sets are listed as future work in the 0.1.10 README ("binary query result sets ... [are] future work").

## Current behaviour

- Result values are decoded through text-format codecs; custom binary parameter encoders exist for binding, but result sets are not delivered in binary format.

## Expected

Queries/prepared statements can request binary-format results and decode values through binary codecs, avoiding text serialization round-trips for supported types.

## Consumer impact

Text round-trips cost CPU and precision-sensitive formatting on hot paths (numeric, timestamps, arrays/composites). Binary results are needed for parity-grade performance of the embedded provider path in Nextorm.

## Related

- #9 (closed) — native parameter binding and prepared execution
- #11 (closed) — PostgreSQL type mapping and codecs

## Preparation record
preparation_ref: .pdca/issue-90/rv1/plan-r1.md@r1 — PLAN #90 r1 verbatim (G-90, трактовка, S_min, R remainder, D-90-1..5, R-90-1, constraints). Probe input: .pdca/issue-90/rv1/probe-report.md verbatim.

## Baseline record
Supplied comparable baseline @8442827 accepted as basis (no change-producing current-state step needed): build exit 0 / 0 warnings / 0 errors; unit full suite exit 0 / 203 passed / 0 failed / 0 skipped. Evidence: probe session logs /tmp/opencode/issue90-probe/baseline-build.log, baseline-test.log; summary in probe-report.md §Q-baseline.

## Checkpoint
Step boundary recorded after CHECK r3 acceptance (planner decision (a), verbatim: `.pdca/issue-90/rv1/boundary-step2.md`).
- accepted basis: product commit `26b9eec04ca1b6f28bbfa1e042600ea23cc50e03` on parent `844282770f4bd479315a07cd1630470020abd467` (20 files; product diff sha256 pre-commit `34f29e6c3cb54bd025b67005df37c231cf0ea6681e7141b58b8debe8fa96fcb6`; tests 259 = 203 baseline + 56 step-1; native diff empty).
- credited: step-1-binary-smin at managed boundary (a) only — D-90-1..5 + R-90-1 met (CHECK r3); whole-goal #90 NOT met.
- counters: N=1, r=1, n=2 (outgoing n=1 attempt recorded in Progress log; defect history empty).
- current step state: step-1 credited finalized — ACT completed with retrospective recorded (step Lessons above; campaign top-level Lessons remains pending, campaign continues).
- next-step seed: step-2 brief per boundary (step-2-binary-r2-scalar: Numeric + Text/Varchar/Char + JSON/JSONB/JsonObject managed binary decode, E-90-1..5; arrays/ranges/multiranges/composites, Enum/Domain, custom encode-only explicitly deferred; native not authorized); step-2 starts only after step-1 credit is finalized (retrospective + ACT closure) and commits land on the committed candidate, per boundary.
- disposition: open
- resume point: fresh executor for step-2 on the committed candidate (product commit above); step-2 starts only on that fresh writer per boundary (step-1 credit+commits поверх закоммиченного кандидата — product commit done here, this status commit carries the closure record).

## Step records
### Step step-1-binary-smin
#### Current state
- task: `issue-90` · form: `incremental` (campaign step) · specialized skill: `pdca-dotnet`
- mode: `driver-dispatched DO (normal-mode approval via driver brief)`
- cycle: `N=1` · revision: `r=1` · attempt: `n=2`
- scope: `managed-boundary (a) acceptance for S_min cohort: request codes, wire acceptance buffered+streaming-core, binary decode S_min, honest R refusal, parity; live (b) remainder` · status path: `.pdca/status/issue-90.md`
- goal: `step-1 criteria D-90-1..5 + R-90-1 in plan-r1` — §PLAN record and §Original task are authoritative
- phase: `ACT` · record: `completed` · outcome: `accepted (step scope)`
- source: `driver continuation brief (DO step-1) + PLAN #90 r1` · context refs: `.pdca/issue-90/rv1/plan-r1.md`, `.pdca/issue-90/rv1/probe-report.md`
- criteria: `D-90-1..5, R-90-1` — exact text in §PLAN record `r1` (source: `.pdca/issue-90/rv1/plan-r1.md`), not retyped here

#### Original task
See campaign §Original task (issue #90 verbatim); criteria verbatim in plan-r1.

#### PLAN record
##### r1
`.pdca/issue-90/rv1/plan-r1.md` — complete original PLAN #90 r1 as supplied by the driver, verbatim. G-90 quoted verbatim inside; S_min/R/D-90-1..5/R-90-1/constraints verbatim there.

#### Approval record
`approved: driver DO dispatch for step-1-binary-smin (PLAN #90 r1) — this DO session brief`.

#### DO result
Candidate ready for CHECK (no verdict from DO). Design one line: opt-in `PgCommandOptions.ResultFormat` (default Text) threads an all-columns binary result code through BindValues; a separate `WireResult.Parse(..., PgFormat)` overload (2-arg Parse keeps the text-only baseline contract) plus `ReadFields(body, allowBinary)`/`ReadRowValues` carry binary payloads into `PgResult.BinaryRows`/`PgRowReader._binaryRow`; `PgResult`/`PgRowReader` typed getters decode via `PgScalarCodec.DecodeBinary<T>` / `PgCodec<T>.ReadBinary` (new optional `decodeBinary` ctor member + public `DecodeBinary(byte[])`); `GetText` refuses binary fields and `Rows` carries null for them (`IsNull`/typed getters authoritative); R types and encode-only custom codecs refuse with `NotSupportedException` at decode, malformed binary payloads with `FormatException`.
Candidate identity: HEAD `844282770f4bd479315a07cd1630470020abd467` + uncommitted diff (19 tracked files, 461 insertions, 60 deletions) + new `tests/PgInline.Tests/Interop/WireBinaryResultTests.cs` (42 tests) + this status file.
Runs (full logs under `.pdca/issue-90/rv1/`):
- `dotnet build PgInline.slnx -c Debug` → exit 0, 0 warnings, 0 errors — `build.log`.
- `dotnet test tests/PgInline.Tests -c Debug` → exit 0, total 245 (203 baseline + 42 new), passed 245, failed 0, skipped 0 — `test-full.log`.
- TRX attempt via `dotnet test ... -- -result-trx` → exit 5 (unknown option under the dotnet-test bridge; preserved) — `test-binary.log`; corrected direct MTP form `dotnet run --project tests/PgInline.Tests -c Debug -- -class PgInline.Tests.WireBinaryResultTests -result-trx .pdca/issue-90/rv1/test-binary.trx` → exit 0, 42/42 — `test-binary2.log` + `test-binary.trx` (per-test names carry D-90-*/R-90-1).
- Coverage gate: not run (step scope does not require it per DO brief; unit baseline comparison unnecessary for managed-boundary acceptance).
Baseline compatibility: no baseline test file changed (`WireProtocolTests.cs` untouched; `Parse_RejectsBinaryFormatField` frame OID Int32/23 still rejected by the 2-arg `Parse`); full suite 245/245 with baseline subset 203 intact.
Known boundary: live delivery remains blocked by the native validator (`native/src/postgres_bridge.c:851` requires result-format count 0) — recorded as deferred live-step remainder, not claimed.
Evidence addendum EV-TRX-90-1 round 1 (evidence-only, candidate unchanged): digest `.pdca/issue-90/rv1/trx-digest.json` parses the existing `test-binary.trx` (sha256 in digest) with no rerun — 42 cases, all outcomes Passed, reconciled with TRX counters; per-criterion D-90-1:2, D-90-2:3, D-90-3:24, D-90-4:7, D-90-5:1, R-90-1:5. D-90-1 path coverage in existing cases: buffered query + prepared execute only; missing cases: prepared streaming, transaction, batch, streaming reader (returned to CHECK, not silently added). D-90-3: all 22 S_min types covered. Deviation record for the D-90-2 streaming equivalent proof: `.pdca/issue-90/rv1/deviation-d90-2.md`.
Corrective addendum (n=2, test additions only; product sources unchanged — `git diff HEAD -- src/ docs/ native/` sha256 `34f29e6c3cb54bd025b67005df37c231cf0ea6681e7141b58b8debe8fa96fcb6` identical before/after): ACT-D90-1-PATHS added `BinaryRequest_PreparedStreamingWire_AllColumnsBinaryCode_D90_1`, `BinaryRequest_TransactionQueryWire_AllColumnsBinaryCode_D90_1`, `BinaryRequest_BatchEncodeWire_AllColumnsBinaryCode_D90_1`, `TextRequest_BatchEncodeWire_ZeroResultCodes_R90_1`, `BinaryRequest_StreamingReaderQueryWire_AllColumnsBinaryCode_D90_1` (text counterparts for query/preparedpacket paths already existed from r1); ACT-D90-4-RGROUPS added `BinaryRefusal_Enum/Domain/Range/Multirange/Varchar/Char/Jsonb/JsonObject_D90_4`; ACT-D90-2-STREAM added `BinaryStreamingReader_DeliversBinaryPayloadToDecoder_D90_2` driving the real `PgRowReader` (internal ctor, Receive seam, synthetic frames, uninitialized owner never dereferenced on the exercised paths). Runs: build slnx exit 0 0/0 (`build-r2.log`, two earlier compile-fix iterations overwritten in same log), class run exit 0 selected 56 (`test-binary-r2.log` + `test-binary-r2.trx`), full unit exit 0 total 259 = 203 baseline + 56 (`test-full-r2.log`). Digest r2: `.pdca/issue-90/rv1/trx-digest-r2.json` — 56 cases reconciled, per-criterion D-90-1:6 D-90-2:4 D-90-3:24 D-90-4:15 D-90-5:1 R-90-1:6, D-90-1 paths covered 6/6 missing none, types missing none.

#### CHECK record
CHECK r1 recorded (substituted judge session ses_d62935bfeffejDk5MdVkyIrf64, per driver brief): **not accepted** — D-90-1..5 unverified at the managed boundary (none unmet, no criteria defect, no →PLAN); R-90-1 met. Verbatim judge report: `.pdca/issue-90/rv1/check-r1.md`. Routing: CHECK → DO evidence-only round **EV-TRX-90-1 round 1** (candidate frozen; attempt n=1 not spent; counters unchanged N=1 r=1 n=1).
Findings as recorded by CHECK: **F-90-EV-1** (medium, blocks acceptance) — evidence gap only (single-line 55 KB TRX truncated by the judge tool; no per-case identity join), explicitly **not a product defect** and not entered in Defect history; **F-90-LIVE-1** — native validator restriction, deferred live-boundary remainder (already in Campaign state Blockers/Deferred; non-blocking for step-1 managed acceptance); **F-90-MISC-1** — coverage gate not run locally, diagnostic only.
EV-TRX-90-1 round-1 machine receipt (existing TRX parsed, no rerun): `.pdca/issue-90/rv1/trx-digest.json` (42 cases grouped by criterion, reconciled with TRX counters 42/42; D-90-1 path mapping and D-90-3 type mapping inside) + deviation record `.pdca/issue-90/rv1/deviation-d90-2.md`. Missing-case list produced by the digest (no tests added in this evidence round; defect-vs-new-attempt decision belongs to CHECK): D-90-1 paths without a criterion-tagged case — prepared streaming, transaction, batch, streaming reader. D-90-3 types: none missing. D-90-5 parity case: present.

CHECK r2 recorded (same substituted judge session, per driver brief verbatim-by-substance): **not accepted** again, on proof completeness/coverage only — D-90-3 met, D-90-5 met, R-90-1 met; D-90-1 unverified (2/6 path receipts), D-90-2 unverified (buffered half met, streaming half core-substitute only), D-90-4 unverified (7 refusal cases received; Enum/Domain, ranges, multiranges receipts missing). Findings: **F-90-EV-1 closed** as confirmed negative (digest complete, no product defect); **F-90-D90-1-PATHS** (ACT-D90-1-PATHS), **F-90-D90-2-STREAM** (ACT-D90-2-STREAM), **F-90-D90-4-RGROUPS** (ACT-D90-4-RGROUPS) — each a confirmed medium coverage/proof shortfall, explicitly none a proven product failure and none entered in Defect history as a product defect; **F-90-LIVE-1** unchanged deferred. Routing: CHECK → DO corrective, **test additions only** (product sources must not change; baseline tests unchanged); attempt advances n=1→2 at corrective start below; r=1, N=1 unchanged; no criteria revision, no expert review. Reusable evidence per CHECK r2: build.log, test-full.log (total invalidated by new tests — full rerun due), test-binary logs/TRX/digest/deviation, packet r2 (`.pdca/issue-90/rv1/check-packet-r2.md`).

CHECK r3 recorded (same substituted judge session, verbatim substance: `.pdca/issue-90/rv1/check-report-r3.md`): **accepted** — all criteria met at managed boundary (a) (D-90-1 6/6 paths, D-90-2 buffered + reader-seam case with recorded deviation limits, D-90-3 24 cases all S_min types, D-90-4 15 refusal cases, D-90-5 parity, R-90-1 full 259). Findings closed: F-90-EV-1, F-90-D90-1-PATHS, F-90-D90-2-STREAM, F-90-D90-4-RGROUPS; F-90-LIVE-1 unchanged deferred (outside step acceptance; judge-unverified, producer-disclosed); new diagnostics F-90-PROC-1 (intermediate compile logs not preserved separately) and F-90-PACK-1 (stale n=1 packet header vs status n=2). No confirmed product defect. Routing: CHECK → ACT (step credit only; whole-goal not met); planner boundary decision (a) brief step-2 recorded in Checkpoint (`.pdca/issue-90/rv1/boundary-step2.md`).

#### ACT record
`completed (step scope)`. Originating outcome (CHECK r3, `.pdca/issue-90/rv1/check-report-r3.md`): accepted at managed boundary (a), all step criteria met, no confirmed product defect. Credited increment: step-1-binary-smin — committed product candidate `26b9eec04ca1b6f28bbfa1e042600ea23cc50e03` (parent 8442827; 20 files: 19 tracked + new WireBinaryResultTests.cs, 1130 insertions, 60 deletions; product-diff sha256 before commit `34f29e6c3cb54bd025b67005df37c231cf0ea6681e7141b58b8debe8fa96fcb6`). Fresh verification before commit: build exit 0 0/0 and full unit exit 0 total 259 executed on this snapshot (`.pdca/issue-90/rv1/verify-r2-build.log`, `.pdca/issue-90/rv1/verify-r2-test.log`), identity unchanged after runs. Retrospective recorded above (same checker session; file `.pdca/issue-90/rv1/retrospective-step1-report.md`). Remaining work (whole-goal remainder, not step-1 credit): step-2 R2 scalar cohort per boundary brief; arrays/ranges/multiranges/composites, Enum/Domain, custom encode-only deferred; live boundary incl. F-90-LIVE-1 native validator change under separate authorization. Handoff: fresh executor for step-2 on the committed candidate (this writer stops here).

#### Lessons learned
Retrospective report (reused checker session ses_d62935bfeffejDk5MdVkyIrf64), verbatim file: `.pdca/issue-90/rv1/retrospective-step1-report.md`. Text as returned:

Scope per-step only; campaign continues step-2, campaign Lessons stays pending; whole-goal #90 not claimed.
Worked: (1) baseline contract preserved without touching baseline tests — 2-arg WireResult.Parse text-only, binary in separate overload; baseline green 203 intact (245→259). (2) Native validator blocker postgres_bridge.c:851 disclosed immediately in status/docs/native-abi.md, kept outside step acceptance. (3) Criterion-tagged receipts + digest made verification mechanical. (4) EV-TRX digest falsified prose coverage (2/6 paths, 2/6 R groups lacking) driving corrective. (5) Product invariance hash auditable corrective test-only. (6) Independence/stable finding keys across rounds.
Did not work: (1) DO prose overstated coverage (paths/R types) vs executed set — corrective n1→2 spent. (2) Single-line 55KB TRX unreadable judge (2000 chars/line) → r1 not accepted evidence gap F-90-EV-1, packaging defect cost cycle+regather. (3) Streaming-core substitute proxy could not exclude reader call-site failure; only Receive-seam reader case excluded. (4) Minor: intermediate compile logs not preserved (F-90-PROC-1); r3 header stale n=1 vs status n=2 (F-90-PACK-1); r2 filename discrepancy.
Differently: emit per-case digest WITH run; build expected-set lists from plan/probe and check executed vs them before submit; multi-path criteria exercise each call site or state why cannot; keep every run log incl intermediate failures; sync packet counters with status.
Lessons (3): 1 evidence packaging/tooling — digest with run, single-line TRX unreadable cost cycle. 2 requirement coverage — enumerated criteria discharged only one executed case per element; check receipt set vs plan enumerations before submit. 3 verification method — equivalent proof must exclude failing case at layer requirement lives; shared helper ≠ consumer excluded; name failing case in deviation.
Limits: reports by reference summarized packet, no new runs/research; native restriction producer-attested outside judge scope; intermediate logs unknown; live acceptance/engine-fed teardown/qualified route unverified step-2 remainder; step1 accepted not reopened.
Completion: persist verbatim in step-1 Lessons learned; campaign Lessons pending until campaign closes.

#### Revision history
`none`.

#### Defect history
`none`.

#### Changed files
Task-owned only (worktree root): `src/PgInline/Execution/PgCommandOptions.cs` (ResultFormat + Validate), `src/PgInline/Interop/WireRequest.cs` (result codes), `src/PgInline/Interop/WireResult.cs` (Parse overload, ReadFields allowBinary, ReadRowValues), `src/PgInline/Execution/PgResult.cs` (BinaryRows, binary getters), `src/PgInline/Execution/PgRowReader.cs` (binary streaming rows/getters), `src/PgInline/Codecs/PgCodec.cs` (decodeBinary member), `src/PgInline/Codecs/PgScalarCodec.cs` (DecodeBinary), `src/PgInline/Codecs/PgCodecs.cs` (Scalar decodeBinary wiring), `src/PgInline/Codecs/PgCodecs.Vector.cs` (vector binary decoders), `src/PgInline/Engine/PgInline.cs` + `PgInline.Batch.cs` + `Execution/PgTransaction.cs` + `Execution/PgPreparedStatement.cs` + `Execution/PgBatch.cs` (option threading), `tests/PgInline.Tests/Interop/WireBinaryResultTests.cs` (new, 42 tests), `README.md`, `docs/parameters-and-results.md`, `docs/native-abi.md`, `docs/copy-and-pgvector.md`, `docs/complex-types-batches.md` (binary-result statements), `.pdca/status/issue-90.md` (this file).

#### Git state
`status path: .pdca/status/issue-90.md — created this cycle · committed separately (see git log)` — worktree /home/alex/sources/pginline-worktrees/work-0.1.12-issue-90-binary-result-sets on branch work/0.1.12-issue-90-binary-result-sets; product commit `26b9eec04ca1b6f28bbfa1e042600ea23cc50e03` (step-1 accepted paths only; native/ and .pdca/ untouched by it); this status file committed separately after it (status-only commit, per boundary commit policy for accepted in-scope work). Push/merge/PR: none (forbidden).

#### Progress log
See campaign `## Progress log` (sole shared log) with cycle/step IDs.

## Campaign outcome
(empty while running)

## Lessons learned
`pending: retrospective not yet conducted`.

## Progress log
2026-12-22T10:57:46Z | DO | r1 | n1 | worktree created work/0.1.12-issue-90-binary-result-sets @8442827; skills pdca/pdca-incremental/pdca-coder/pdca-dotnet loaded by exact ID; act.md/handoff.md/overlay/AGENTS.md read | .pdca/issue-90/rv1/
2026-12-22T10:58:12Z | DO | r1 | n1 | plan ready + DO started (step-1-binary-smin); PLAN r1 and probe report pinned verbatim under evidence_root; native validator restriction recorded as live-step deferred (native/src/postgres_bridge.c:851) | .pdca/issue-90/rv1/plan-r1.md, .pdca/issue-90/rv1/probe-report.md
2026-12-22T11:02:46Z | DO | r1 | n1 | candidate ready: build exit 0 (0 warn/0 err), full unit exit 0 245/245 (203 baseline intact incl. Parse_RejectsBinaryFormatField, +42 new), TRX direct-MTP exit 0 42/42 (first dotnet-test-bridge TRX attempt exit 5 preserved); coverage gate not run (scope) | .pdca/issue-90/rv1/build.log, .pdca/issue-90/rv1/test-full.log, .pdca/issue-90/rv1/test-binary.log, .pdca/issue-90/rv1/test-binary2.log, .pdca/issue-90/rv1/test-binary.trx
2026-12-22T11:04:19Z | DO | r1 | n1 | CHECK packet prepared (mode candidate; full check.md inline + 14 overlay sections once each; DO report pinned verbatim) | .pdca/issue-90/rv1/check-packet.md, .pdca/issue-90/rv1/do-report.md
2026-12-22T11:09:07Z | CHECK | r1 | n1 | CHECK r1 recorded: not accepted (D-90-1..5 unverified, R-90-1 met); F-90-EV-1 evidence gap (not a defect), F-90-LIVE-1 deferred, F-90-MISC-1 diagnostic; routed to DO evidence-only EV-TRX-90-1 round 1, counters unchanged | .pdca/issue-90/rv1/check-r1.md
2026-12-22T11:09:07Z | DO | r1 | n1 | EV-TRX-90-1 round 1 done: existing TRX parsed without rerun, digest reconciled 42/42; missing D-90-1 path cases listed (prepared streaming/transaction/batch/streaming reader), no tests added, candidate identity unchanged | .pdca/issue-90/rv1/trx-digest.json, .pdca/issue-90/rv1/deviation-d90-2.md
2026-12-22T11:09:54Z | DO | r1 | n1 | recheck packet r2 prepared (evidence re-gather; full check.md inline + 14 overlay sections once each; CHECK r1 + digest + deviation refs; candidate unchanged) | .pdca/issue-90/rv1/check-packet-r2.md
2026-12-22T11:13:52Z | CHECK | r1 | n1 | CHECK r2 recorded: not accepted on coverage/proof completeness (D-90-3/D-90-5/R-90-1 met; D-90-1/D-90-2/D-90-4 unverified); F-90-EV-1 closed, F-90-D90-1-PATHS/F-90-D90-2-STREAM/F-90-D90-4-RGROUPS coverage gaps with actions ACT-D90-1-PATHS/ACT-D90-2-STREAM/ACT-D90-4-RGROUPS, F-90-LIVE-1 deferred; routed to corrective DO (tests only) | .pdca/status/issue-90.md CHECK record
2026-12-22T11:13:52Z | DO | r1 | n2 | corrective DO started (attempt advances 1->2; test additions only, product frozen, digest of src/docs/native diff recorded 34f29e6c...) | .pdca/issue-90/rv1/
2026-12-22T11:15:48Z | DO | r1 | n2 | corrective candidate ready: +14 tests (ACT-D90-1-PATHS 5, ACT-D90-4-RGROUPS 8, ACT-D90-2-STREAM 1); build exit 0, class 56/56, full 259/259 (203 baseline intact); product diff hash unchanged 34f29e6c...; digest r2 reconciled, D-90-1 paths 6/6 | .pdca/issue-90/rv1/build-r2.log, .pdca/issue-90/rv1/test-binary-r2.log, .pdca/issue-90/rv1/test-binary-r2.trx, .pdca/issue-90/rv1/test-full-r2.log, .pdca/issue-90/rv1/trx-digest-r2.json
2026-12-22T11:16:28Z | DO | r1 | n2 | recheck packet r3 prepared (corrective evidence; full check.md inline + 14 overlay sections once each; CHECK r1/r2 + digest r2 + deviation refs; product sha unchanged) | .pdca/issue-90/rv1/check-packet-r3.md
2026-12-22T11:20:32Z | CHECK | r1 | n2 | CHECK r3 recorded: accepted at managed boundary (a), all criteria met, findings closed except F-90-LIVE-1 deferred; routed CHECK -> ACT (step credit only, whole-goal not met) | .pdca/issue-90/rv1/check-report-r3.md
2026-12-22T11:20:32Z | ACT | r1 | n2 | step boundary checkpoint recorded (disposition open; next-step seed = step-2 brief, starts only after step-1 credit finalized); retrospective packet prepared for same checker, ACT step open | .pdca/issue-90/rv1/boundary-step2.md, .pdca/issue-90/rv1/retrospective-packet-step1.md
2026-12-22T11:22:43Z | ACT | r1 | n2 | fresh verification on accepted snapshot (build exit 0 0/0, full unit exit 0 total 259, identity unchanged); product commit created locally; retrospective recorded in step Lessons, step-1 ACT completed in this status write | .pdca/issue-90/rv1/verify-r2-build.log, .pdca/issue-90/rv1/verify-r2-test.log, .pdca/issue-90/rv1/retrospective-step1-report.md, commit 26b9eec04ca1b6f28bbfa1e042600ea23cc50e03
