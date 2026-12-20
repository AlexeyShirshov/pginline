# Cycle status: issue-84 / cycle 1

## Current state

- task: `issue-84` · form: `cycle` · specialized skill: `pdca-dotnet`
- mode: `autonomous`
- cycle: `N=1` · revision: `r=1` · attempt: `n=1/3`
- scope: `PgInline int[] binding/reading (issue #84) — extend-only managed API` · status path: `.pdca/status/issue-84.md`
- goal: `CLR int[] binds as PostgreSQL int4[] and int4[] results materialize as CLR int[] through a supported typed accessor, without caller conversion to PgArray<int>` — the §PLAN record and §Original task are authoritative
- phase: `ACT` · record: `completed` · outcome: `accepted — EXIT (done for cycle scope)`
- source: `driver DO brief for autonomous PDCA cycle issue #84 (PLAN verbatim therein)` · context refs: `.pdca/issue-84/rv1/plan.md`
- criteria: `U1-U10, A0-A5 in PLAN r1` — exact text in §PLAN record `r1` (source: `.pdca/issue-84/rv1/plan.md`), not retyped here
- baseline: `release/0.1.11 @ f96b7e1270be9805067fda534badca475d301ed9 (task-start test baseline; backward-compatible existing-test mode — baseline tests at that SHA preserved unchanged, additions only)`
- destinations: `release/0.1.11 @ f96b7e1270be9805067fda534badca475d301ed9 (local, created this cycle); work branch work/0.1.11-issue-84-int-array; worktree /home/alex/sources/pginline-worktrees/work-0.1.11-issue-84-int-array; evidence_root .pdca/issue-84/rv1/`
- commit policy: `auto-commit granted 2026-12-20 for this work branch only (subject prefix issue-84:); never main/release ref, no push, no merge, no GitHub comment/publication`
- format note: `section order/counter notation/defect-history format mirrored from .pdca/status/issue-80.md (release/0.1.10-final) adapted to the act.md cycle skeleton; no campaign steps invented`

## Original task

Source: driver DO brief verbatim U1-U10 and issue statement below. GitHub issue #84 fetched verbatim (`gh issue view 84 --json title,body,url`, exit 0, 2026-12-20) — pinned here; the first-dispatch user instruction text beyond U1-U10/issue statement was not separately supplied to DO as a standalone artefact, so nothing beyond the supplied verbatim blocks is reconstructed.

User criteria U1-U10 (verbatim, as in PLAN r1):

- Support PostgreSQL int[] array binding and reading. Binding CLR int[] as int4[] param + read int4[] as int[], or document intended supported API if different.
- Minimum scope: int[] binding + int4[]→int[] reading; generalise only if natural/small/well-tested, record decision.
- Decide+test: empty array, null array, NULL elements, multi-dim (likely out — record).
- Extend-only public API.
- Auto-commit in own worktree/branch only; never main, no push, no merge, no GitHub comment.
- New persistent worktree under ../pginline-worktrees/, never /tmp.
- PLAN decides+records base branch/milestone (verify tips/remotes; 0.1.10 near-final caveat).
- Mirror .pdca/status/issue-80.md format for issue-84 status file.
- Docs update for changed public API in same change.
- Verification: build + unit tests; integration/smoke only with staged payload per running-integration-tests skill, glibc≥2.39 caveat, honest labelling.

GitHub issue #84 (verbatim title/body; fetched 2026-12-20):

````text
Support PostgreSQL int[] array binding and reading
https://github.com/AlexeyShirshov/pginline/issues/84

## Summary

With PgInline 0.1.10, binding a CLR `int[]` value as a PostgreSQL
array parameter is not supported: the binding dispatch falls through
to `NotSupportedException`. Reading/materialising an `int[]` column
is likewise not available through a typed array accessor.

Scalar types and pgvector types (`vector`/`halfvec`/`sparsevec`/`bit`)
work in the consumer probe; PostgreSQL arrays (at least `int4[]`) do not.

## Consumer evidence (Nextorm)

- Package version: `PgInline 0.1.10` (`Directory.Packages.props:38`)
- Supported binding cases and the `NotSupportedException` fallback:
  `src/nextorm.pginline/PgInline/PgInlineSqlTranslator.cs:145-154`
- Native parameter conversion delegates non-special cases to that
  translator: `PgInlinePostgresExecutor.Native.cs:405-423`
- The inspected reader exposes a `byte[]` accessor but no typed
  `int[]` accessor: `PgInlinePostgresReader.cs:57`

## Expected

Bind `int[]` as a PostgreSQL `int4[]` parameter and read/materialise
`int4[]` columns as `int[]`, or document the intended supported
array API if it differs.

## Related

Adjacent issues checked: #9 (parameter binding), #28 (typed results),
#29 (scalar codecs), #76 (broad consumer verification).
No array-specific issue was found.
````

## PLAN record

### r1

Exact reference (complete original preserved unchanged, never rewritten): `.pdca/issue-84/rv1/plan.md` — PLAN ready returned verbatim in the driver DO brief (`pdca-planner`, frozen plan for issue #84).

## Approval record

`not applicable: autonomous mode`

## DO result

Candidate complete, awaiting CHECK (not a verdict, not `done`).

API decisions (extend-only, no generalisation to other element types):
- `PgType.Int32Array = 1007` added (new enum member only; existing values unchanged).
- `PgCodecs.Int32Array` = `PgCodec<int[]>` for PostgreSQL int4[] OID 1007, delegating encode/decode to the existing `PgArray<int>` text path (`EncodeArray`/`DecodeArray` with the Int32 element format) so the PostgreSQL-facing type/format/element data match the rich path by construction. Element codec created in a factory method to avoid static-init order between partial-class files (build run 01 failed CS8604 on the direct reference; run 02 passes).
- `PgParameter.Int32Array(int[]?)`: null array → typed SQL NULL (OID 1007 retained); empty array → non-NULL `{}`; nonempty → `PgCodecs.Int32Array.Bind(value)` (text format).
- Reading uses the existing supported typed accessors with the new codec: `PgResult.Get<int[]>(row, ordinal, PgCodecs.Int32Array)`, `GetValue<int[]>` (same codec path is used by `PgRowReader.Get/GetValue(ordinal, codec)`), `PgComposite.Get` likewise. No new result-surface methods invented.
- SQL NULL result: existing `PgValue<int[]>` contract — `GetValue` HasValue=false, `Get`/`.Value` throw `InvalidOperationException`; never an empty array (A3).
- NULL element in a result: `InvalidOperationException` with PgArray<int> guidance; no drop/substitution (A4).
- Multidimensional result: `InvalidOperationException`; no flattening; multidimensional CLR binding out of scope (A5).
- One-dimensional non-1 lower bound: values returned in order, bounds not retained (documented; use PgArray<int> when bounds matter).
- No SQL generation, native ABI or provider/protocol change; no scalar/vector/PgArray<T> behavior change.

Runs (each recorded separately; full logs under evidence_root `.pdca/issue-84/rv1/`):
- run 01 FAILED build: `dotnet build PgInline.slnx -c Debug` exit 1 (4x CS8604 static-init order) — `.pdca/issue-84/rv1/01-build.log`
- run 02 build: `dotnet build PgInline.slnx -c Debug` exit 0, 0 warnings, 0 errors (net10.0+net11.0 product, tests, smoke projects) — `.pdca/issue-84/rv1/02-build.log`
- run 03 focused tests: `dotnet test tests/PgInline.Tests -c Debug --filter "FullyQualifiedName~Int32Array"` exit 0, total 9, passed 9, failed 0, skipped 0 — `.pdca/issue-84/rv1/03-test-focused.log`
- run 04 full unit suite: `dotnet test tests/PgInline.Tests -c Debug` exit 0, total 203, passed 203, failed 0, skipped 0 (194 baseline + 9 new) — `.pdca/issue-84/rv1/04-test-full.log`
- No coverage gate declared/run. No integration/smoke/parity run: host glibc 2.35 < 2.39 staged-runtime minimum (PLAN live-evidence decision; unit-only evidence honestly labelled, NOT a live PostgreSQL run of the new API).
- Regression-without-fix note: no separate without-fix run executed; the new tests reference the new API members, so without the implementation they cannot compile (compile-time absence, per DO brief allowance) — stated as reasoning, not as a run receipt.
- Baseline compatibility: baseline tests at `f96b7e1` preserved unchanged (additions only: tests diff 0 deletions in both touched test files); `git diff --numstat -- tests/` = 77/0 and 63/0 at verification time.

Notice (cosmetic drift, no semantic impact): base `AGENTS.md` §Branch workflow still says "currently release/0.1.10" at f96b7e1 — left untouched (outside this cycle's footprint; PLAN records 0.1.11 as the new milestone).

## CHECK record

Round 1: Not accepted — CHECK → DO evidence only (no product defect confirmed; candidate frozen, counters unchanged). Complete original pinned verbatim at `.pdca/issue-84/rv1/check-round1-report.md`.

Round 2 (accepted): **Accepted — CHECK → ACT.** All 16 criteria met (U1-U10, A0-A5) for frozen HEAD `63e66e8271d177825bcc5acab79fbf8c441f8519` on `work/0.1.11-issue-84-int-array` (product commit `e877704144150244384b6465e57db36b12d37b2a`); candidate untouched by the evidence round (only status progress rows uncommitted); counters `N=1/r=1/n=1/3` unchanged. Independence: judge OpenAI / `gpt-6.2-sol` vs producer opencode-go / Muse Ember 1.1 — different models; effective reasoning effort unavailable for both and not needed. Complete original pinned verbatim at `.pdca/issue-84/rv1/check-round2-report.md` (read back before this write).

## ACT record

Outcome: **accepted — EXIT (done for cycle scope)**. CHECK round 2 accepted all U1-U10/A0-A5 met for frozen candidate HEAD `63e66e8271d177825bcc5acab79fbf8c441f8519` (product `e877704144150244384b6465e57db36b12d37b2a` + status `63e66e8271d177825bcc5acab79fbf8c441f8519`); ACT made no product/test/docs edits and issued no new verdict. Counters final: `N=1/r=1/n=1/3` unchanged (evidence round spent no attempt). Verification summary retained: build exit 0 (0 warnings), full unit 203/203, focused/recheck 9/9 named cases, regression pair baseline exit 1 / candidate exit 0, public API delta +3/-0. Limits: live PostgreSQL/smoke/parity/coverage NOT run (host glibc 2.35 < 2.39; managed-boundary-preserving scope) — unit evidence is honestly labelled and is not live PostgreSQL proof; no live run was required for this candidate per CHECK round 2. Remaining risks/follow-ups: none product (per retrospective); owner PR target `release/0.1.11` when ready. This ACT record is published `completed` in the same status write as the Lessons learned retrospective reference below; the closure commit hash is reported to the driver (a commit cannot contain its own hash).

## Lessons learned

Complete original pinned verbatim at `.pdca/issue-84/rv1/act-retrospective-report.md` (2374 bytes CRLF-normalized, sha256 `f8082c85cd490fe683898b75a75281807fb46da4e5710b54a9b6ba6bb62f51a2`, read back) and recorded here by exact reference:

````text
## ACT retrospective — issue #84

1. **Design and scope — Prove equivalence where the new API meets the existing system.** Reusing the rich-array path kept the CLR `int[]` shortcut additive. Comparing OID, format, NULL state, and payload at the managed handoff showed that nonempty, empty, and typed-NULL inputs reached the same boundary as the existing path. For future managed adapters, identify that boundary in PLAN and include the comparison in the initial evidence package. This supports the managed scope; it does not establish live PostgreSQL behavior. (`plan.md`; `05-check-evidence/probe-candidate/run-candidate.log`; `04-compat-boundary.log` in the same evidence directory.)

2. **Verification — Capture named cases and the baseline failure before the first CHECK.** The initial green totals did not show which edge cases ran, and a predicted compile failure was not a regression receipt. The recheck identified all nine cases and used the same executable probe against both builds: baseline exit 1 for the missing capability, candidate exit 0 after binding and reading. Next time, record case names, asserted behavior, and both regression receipts with the first handoff. The extra evidence round did not require a product change or consume an attempt. (`check-round1-report.md`; `check-round2-report.md`; `05-check-evidence/probe-regression/`.)

3. **Evidence ownership — Assign comparisons to a role that can perform them.** The scout established the documentation and status-format findings but could not complete the revision comparison after its calls were denied. The executor’s in-place baseline comparison and compiled API delta supplied that evidence. Next time, assign repository-wide compatibility checks to the executor up front and use the scout for targeted observations. A denied operation is not evidence of either compatibility or a defect. (`05-check-evidence/scout-evidence-report.md`; `04-compat-boundary.log` and `public-api-dump/public-api-delta.txt` in the same directory.)

**Limits:** This retrospective used only existing records. No live PostgreSQL, smoke, parity, or coverage result was established. No product defect was recorded, and counters remain `N=1/r=1/n=1/3`.

**Completion signal:** Retrospective complete. Ready for `pdca-executor` to persist verbatim or by exact reference under `## Lessons learned`.
````

## Revision history

`none`

## Defect history

`none — CHECK round 1 was an unverified-evidence gap (evidence-only route), no confirmed product defect, no attempt spent; counters final N=1/r=1/n=1/3`

## Changed files

- `src/PgInline/Types/PgType.cs → added PgType.Int32Array = 1007`
- `src/PgInline/Codecs/PgCodecs.Complex.cs → added PgCodecs.Int32Array (PgCodec<int[]>) + DecodeInt32Array conversion with documented InvalidOperationException failures`
- `src/PgInline/Execution/PgParameter.cs → added PgParameter.Int32Array(int[]?) factory`
- `tests/PgInline.Tests/PgParameterTests.cs → added 3 binding tests (additions only)`
- `tests/PgInline.Tests/ComplexCodecTests.cs → added 6 typed-result/codec tests (additions only)`
- `docs/parameters-and-results.md → int4[] row + Int32Array paragraph`
- `docs/complex-types-batches.md → codec table row + int[] shortcut section with limits`
- `.pdca/status/issue-84.md → created this cycle (this file)`
- `.pdca/issue-84/rv1/plan.md → PLAN r1 pinned verbatim (evidence_root, git-ignored; not committed)`
- `.pdca/issue-84/rv1/check-round1-report.md, check-round2-report.md, act-retrospective-report.md, 05-check-evidence/* → CHECK/scout/evidence/retrospective pins (evidence_root, git-ignored; not committed) — final ledger, no product files beyond those above`

## Git state

`status path: .pdca/status/issue-84.md — created this cycle · tracked precedent: .pdca/status/issue-80.md is git-tracked on release/0.1.10 (git ls-files in release-0.1.10-final worktree listed it; git ls-tree f96b7e1 lists .pdca/status/issue-80.md; .gitignore keeps /.pdca/* local except /.pdca/status/**/*.md) — JOB: follow precedent, include this status file in the issue-84 commit, leave evidence_root local/untracked (ignored)`
Baseline: `release/0.1.11 @ f96b7e1270be9805067fda534badca475d301ed9 (fetched from origin without advancing local main; verified rev-parse)`; work branch `work/0.1.11-issue-84-int-array @ f96b7e1270be9805067fda534badca475d301ed9` in persistent worktree `/home/alex/sources/pginline-worktrees/work-0.1.11-issue-84-int-array`. Local `main` untouched (stale untracked `.pdca/` in main checkout not touched). No push/merge.
Commits (DO auto-commit grant 2026-12-20, work branch only): `e877704144150244384b6465e57db36b12d37b2a "issue-84: bind and read CLR int[] as PostgreSQL int4[]" (product, 7 files) + 63e66e8271d177825bcc5acab79fbf8c441f8519 "issue-84: record PDCA status for int[] array support" (status) + this closure commit "issue-84: close PDCA cycle for int[] array support" (status only; its hash is the final HEAD reported to the driver). Evidence_root .pdca/issue-84/rv1/ stays local/ignored, not committed. Actions taken this cycle: local release/0.1.11 created at f96b7e1, worktree/branch created, 3 local commits on work branch only. No push, no merge, no GitHub publication; release/0.1.11 and main untouched by candidate commits.`

## Progress log

append-only, one row per event, never edited retroactively:

2026-12-20T09:50:33Z | DO | r1 | n=1/3 | plan ready (PLAN r1 pinned at .pdca/issue-84/rv1/plan.md) | .pdca/issue-84/rv1/plan.md
2026-12-20T09:51:23Z | DO | r1 | n=1/3 | DO started (setup verified: release/0.1.11 @ f96b7e1270be9805067fda534badca475d301ed9, worktree/branch created) | .pdca/status/issue-84.md
2026-12-20T09:55:21Z | DO | r1 | n=1/3 | verification runs recorded (build exit 0 after run-01 CS8604 fix; focused 9/9; full 203/203) | .pdca/issue-84/rv1/02-build.log, 03-test-focused.log, 04-test-full.log
2026-12-20T09:55:49Z | DO | r1 | n=1/3 | product commit e877704144150244384b6465e57db36b12d37b2a on work/0.1.11-issue-84-int-array; status commit follows | git log -1
2026-12-20T09:57:27Z | DO | r1 | n=1/3 | CHECK handoff packaged at .pdca/issue-84/rv1/check-handoff.md (41770 bytes, read back, end marker present); candidate HEAD 63e66e8271d177825bcc5acab79fbf8c441f8519 unchanged — this packaging row is recorded in the status file WITHOUT a new commit per handoff producer-boundary rule, so the tracked status file is dirty vs HEAD by this row only (product/test/docs candidate unchanged) | .pdca/issue-84/rv1/check-handoff.md
2026-12-20T10:06:55Z | DO | r1 | n=1/3 | CHECK->DO EVIDENCE ONLY round 1 (candidate frozen at HEAD 63e66e8271d177825bcc5acab79fbf8c441f8519 / product e8777041; no product/test/docs edits, no attempt increment, no verdict by DO): action 84-managed-bind round 1 outcome=evidence produced (combined verbose+TRX 9 cases exit 0; per-case bind 3/3 exit 0; candidate probe typed-NULL vs rich BindNull/FromValue equal) | .pdca/issue-84/rv1/05-check-evidence/01-managed-bind-read-focused.log, 01-managed-bind-read-focused.trx, 02-managed-bind-percase.log, probe-candidate/run-candidate.log, evidence-report.md
2026-12-20T10:06:55Z | DO | r1 | n=1/3 | action 84-managed-read round 1 outcome=evidence produced (per-case read 6/6 exit 0; probe exception messages recorded; retained tests already cover A1-A5 variants) | .pdca/issue-84/rv1/05-check-evidence/03-managed-read-percase.log, probe-candidate/run-candidate.log, evidence-report.md
2026-12-20T10:06:55Z | DO | r1 | n=1/3 | action 84-regression-pair round 1 outcome=evidence produced (reflection probe WITH-FIX candidate exit 0 all PASS; WITHOUT-FIX baseline f96b7e1 build exit 0 run exit 1 FAIL missing-capability for PgType.Int32Array/PgParameter.Int32Array/PgCodecs.Int32Array; baseline scratch worktree removed after runs) | .pdca/issue-84/rv1/05-check-evidence/probe-regression/run-candidate.log, run-baseline.log, build-candidate.log, build-baseline.log, 07-baseline-worktree.log, 09-baseline-worktree-remove.log
2026-12-20T10:06:55Z | DO | r1 | n=1/3 | action 84-compat-boundary round 1 (executor part) outcome=evidence produced (public API reflection dump baseline 476 -> candidate 479 lines, added=3 removed=0; tests additions-only 63/0 and 77/0 baseline methods subset; changed files base..HEAD contain no native/, Interop/, Engine/ entries; dump-tool attempt 1 CS1061 preserved, attempt 2 exit 0) | .pdca/issue-84/rv1/05-check-evidence/public-api-dump/public-api-delta.txt, 04-compat-boundary.log, 00-candidate-identity.log, evidence-report.md
2026-12-20T10:07:57Z | DO | r1 | n=1/3 | CHECK recheck handoff packaged at .pdca/issue-84/rv1/check-recheck-handoff.md (56179 bytes CRLF-normalized, sha256 e020165163d6c449d0530ec973c0483f529ccf849a3c335e982387f4471f551b, read back, end marker present); round-1 verdict pinned at .pdca/issue-84/rv1/check-round1-report.md and scout report at .pdca/issue-84/rv1/05-check-evidence/scout-evidence-report.md; candidate HEAD 63e66e8271d177825bcc5acab79fbf8c441f8519 unchanged, no product edits/reruns/commits this turn — this row recorded WITHOUT a new commit (status dirty vs HEAD by progress rows only) | .pdca/issue-84/rv1/check-recheck-handoff.md
2026-12-20T10:09:55Z | ACT | r1 | n=1/3 | CHECK round 2 ACCEPTED recorded (all U1-U10/A0-A5 met, HEAD 63e66e8271d177825bcc5acab79fbf8c441f8519 untouched, counters unchanged, judge gpt-6.2-sol vs producer Muse Ember 1.1 distinct models effort unavailable/not needed); ACT OPEN pending retrospective handoff prepared | .pdca/issue-84/rv1/check-round2-report.md, .pdca/issue-84/rv1/act-retrospective-handoff.md
2026-12-20T10:11:25Z | ACT | r1 | n=1/3 | ACT closed EXIT accepted/done for cycle scope (retrospective pinned, record completed in same write; counters final N=1/r=1/n=1/3; defect history none) | .pdca/issue-84/rv1/act-retrospective-report.md
