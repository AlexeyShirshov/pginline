# Cycle status: issue-84 / cycle 1

## Current state

- task: `issue-84` · form: `cycle` · specialized skill: `pdca-dotnet`
- mode: `autonomous`
- cycle: `N=1` · revision: `r=1` · attempt: `n=1/3`
- scope: `PgInline int[] binding/reading (issue #84) — extend-only managed API` · status path: `.pdca/status/issue-84.md`
- goal: `CLR int[] binds as PostgreSQL int4[] and int4[] results materialize as CLR int[] through a supported typed accessor, without caller conversion to PgArray<int>` — the §PLAN record and §Original task are authoritative
- phase: `DO` · record: `open` · outcome: `pending`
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

`not run: DO phase (CHECK follows DO)`

## ACT record

`pending`

## Lessons learned

`pending: retrospective not yet conducted`

## Revision history

`none`

## Defect history

`none`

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

## Git state

`status path: .pdca/status/issue-84.md — created this cycle · tracked precedent: .pdca/status/issue-80.md is git-tracked on release/0.1.10 (git ls-files in release-0.1.10-final worktree listed it; git ls-tree f96b7e1 lists .pdca/status/issue-80.md; .gitignore keeps /.pdca/* local except /.pdca/status/**/*.md) — JOB: follow precedent, include this status file in the issue-84 commit, leave evidence_root local/untracked (ignored)`
Baseline: `release/0.1.11 @ f96b7e1270be9805067fda534badca475d301ed9 (fetched from origin without advancing local main; verified rev-parse)`; work branch `work/0.1.11-issue-84-int-array @ f96b7e1270be9805067fda534badca475d301ed9` in persistent worktree `/home/alex/sources/pginline-worktrees/work-0.1.11-issue-84-int-array`. Local `main` untouched (stale untracked `.pdca/` in main checkout not touched). No push/merge.
Commits (DO auto-commit grant, work branch only): `product commit e877704144150244384b6465e57db36b12d37b2a "issue-84: bind and read CLR int[] as PostgreSQL int4[]" (7 files); this status file follows in a separate issue-84: commit (issue-80 precedent 0ae3490) — its hash is reported to the driver in the DO report; evidence_root .pdca/issue-84/rv1/ stays local/ignored, not committed. No push/merge; release/0.1.11 and main untouched.`

## Progress log

append-only, one row per event, never edited retroactively:

2026-12-20T09:50:33Z | DO | r1 | n=1/3 | plan ready (PLAN r1 pinned at .pdca/issue-84/rv1/plan.md) | .pdca/issue-84/rv1/plan.md
2026-12-20T09:51:23Z | DO | r1 | n=1/3 | DO started (setup verified: release/0.1.11 @ f96b7e1270be9805067fda534badca475d301ed9, worktree/branch created) | .pdca/status/issue-84.md
2026-12-20T09:55:21Z | DO | r1 | n=1/3 | verification runs recorded (build exit 0 after run-01 CS8604 fix; focused 9/9; full 203/203) | .pdca/issue-84/rv1/02-build.log, 03-test-focused.log, 04-test-full.log
2026-12-20T09:55:49Z | DO | r1 | n=1/3 | product commit e877704144150244384b6465e57db36b12d37b2a on work/0.1.11-issue-84-int-array; status commit follows | git log -1
