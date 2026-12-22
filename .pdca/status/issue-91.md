# Cycle status: issue-91 / cycle 1

## Current state

- task: `issue-91` · form: `incremental` · specialized skill: `pdca-dotnet` (overlay user-named)
- mode: `autonomous`
- cycle: `N=1` · revision: `r=3` · attempt: `n=1`
- scope: `issue #91 — G0 remainder (consumer extension live) не закрыт; increment r2 слои (2)-(4)+docs C1-C6, слой (5) native исключён; step A (r3): Linux native acceptance A1-A5, macOS/Windows будущие boundary` · status path: `.pdca/status/issue-91.md`
- goal: `consumer-supplied extension (library + control/SQL) загружается в embedded engine с тем же детерминированным lifecycle, что bundled` — the §PLAN record and §Original task are authoritative; G0 remainder unmet/unverified
- phase: `ACT` · record: `completed` · outcome: `step A credited local (CHECK r2 accepted; retrospective persisted); campaign running, checkpoint seed = step B macOS; whole-goal G0 NOT met` (r2 outcome STOP blocked/increment credited и r1 terminal outcome сохранены в истории ниже)
- source: `GitHub issue #91 (OPEN) + terminal PLAN planner ses_d624bef8fffelYgFbn1QxYWlf0` · context refs: `.pdca/issue-91/rv1/terminal-plan.md`, `.pdca/issue-91/rv1/issue91.json`, `.pdca/issue-91/rv1/probe-report.md`
- criteria: `r1 terminal measurability (история) + r2 increment C1-C6 (Expected неизменен) + step A r3 A1-A5 Linux native acceptance` — exact text in §PLAN record `r2` (source: `.pdca/issue-91/rv2/plan-r2.md`) and step A demoted record below (source: `.pdca/issue-91/rv3/stepA-plan.md`), not retyped here

## Original task

GitHub issue #91, тело дословно (полный JSON оригинала: `.pdca/issue-91/rv1/issue91.json`):

```
## Summary

Only PL/pgSQL and pgvector are reviewed bundled extensions. Loading arbitrary user extensions is listed as future work in the 0.1.10 README ("arbitrary extensions are future work").

## Current behaviour

- The engine ships the reviewed bundled extensions only.
- A consumer cannot load an arbitrary extension shared library / extension set into the embedded engine.

## Expected

A documented, supported way to load a consumer-supplied extension (library + control/SQL) into the embedded engine, with the same deterministic lifecycle as the bundled ones.

## Consumer impact

Consumers whose data model depends on a non-bundled extension cannot use the embedded engine at all; Nextorm's PgInline provider needs this for feature parity with an external PostgreSQL server for those workloads.

## Related

- #16 (closed) — build and validate PostgreSQL extensions including pgvector
- #33 (closed) — build and load pgvector in the Linux x64 native engine
```

## PLAN record

### r1

`.pdca/issue-91/rv1/terminal-plan.md` — terminal PLAN substance дословно по существу (planner ses_d624bef8fffelYgFbn1QxYWlf0, передан драйвером): исход `goal cannot be measured under the available means`, прямо в ACT; managed-понижение не выполнялось; whole-goal #91 NOT met, remainder live-ядро + native scope.

### r2

`.pdca/issue-91/rv2/plan-r2.md` — FROZEN RESUME PLAN дословно (planner ses_d624bef8fffelYgFbn1QxYWlf0): form incremental, N=1 сохранён, r=2, n=1 на старте DO, defect env-wsl-vsock-accept4-110 открыт для live-remainder, evidence root `.pdca/issue-91/rv2/`, increment C1-C6, слой (5) native исключён, Expected неизменен.

## Approval record

`not applicable: autonomous mode`

## DO result

Candidate r2 (booking 2026-12-22T12:47:34Z; HEAD базы 036bfd18, коммитов в DO нет): unit r2-do-1 — слои (2) целостность, (3) размещение/идемпотентность, (4) managed config, C1-C6 + unit-тесты + docs supersession; слой (5) native исключён (native identical по integrity receipt).
API одной строкой: новый overload `Open(dataDirectory, runtimeDirectory, PgConsumerExtensionSet)` + типы `PgConsumerExtensionSet`/`PgConsumerExtensionFile`/`PgConsumerExtensionFileKind`; существующие сигнатуры Open байт-в-байт сохранены (делегат в OpenCore).
Runs (логи в `.pdca/issue-91/rv2/logs/`): 01-build exit 0 warnings/errors 0/0; 04-class-tests exit 0 total 19/19 + TRX `class-results.trx` + digest `04-class-digest.txt` (Passed=19); 05-full-unit exit 0 total 222 succeeded 222 failed 0 skipped 0 (baseline 203 + 19 новых); 06-integrity-receipt vs 036bfd18 (product 4, tests 1 новый файл, docs 6, native identical, tracked baseline tests unchanged). Предварительные до-CRLF-нормализации прогоны сохранены рядом (`*-pre-normalize*`, `01-build-failed.log`, `02-build-tests-failed.log`) и финальным candidate не являются.
Config-read обоснование: `.pdca/issue-91/rv2/config-evidence.md`.
Unverified/live remainder: end-to-end загрузка consumer extension движком (слой 5, native acceptance per RID) в r2 не выполнялась и не утверждается; whole-goal G0 остаётся unmet/unverified.

## CHECK record

`not run: PLAN → ACT terminal (goal cannot be measured under the available means); CHECK не запускался, независимый verdict отсутствует` (r1, история сохранена)

### r2 (CHECK r2, accepted increment)

Source: `.pdca/issue-91/rv2/check-report-r2.md` (substance дословно) + packet `.pdca/issue-91/rv2/check-packet-r2.md`. Independence: producer opencode-go/muse-ember-1.1, effort unknown; judge substituted by driver — reused checker ses_d622eb75bffeINLvsol55QKYZK (minimax), effort not stated in brief.

Verdict substance: Accepted increment C1-C6 met (C1 explicit set/no scan-network source-observed+tests, rejection before Resolve/native, sole config tracking; C2 hash pre/post+traversal/missing/mismatch fail-closed previous intact shipped manifest untouched; C3 every Open incl existing cluster staging source-observed destinations runtime anchor idempotent stale-by-tracking bundled-rejected unwritable fail; C4 one managed directive deterministic others preserved native identical; C6 legacy reflection 222/222 baseline none modified RuntimePackage/Bootstrap unchanged build0/0). Whole G0 not met. No product defect.

Evidence-only actions, round 1 completed:
- ACT-DOCS-C5-01 completed — scout observation `.pdca/issue-91/rv2/scout-evidence-observations.md` (docs i–v, superseded места переписаны, live не заявлен).
- ACT-OPENPATH-C1C3-01 completed — та же scout observation (OpenCore/staging path, destinations, no scan/network).
- ACT-TESTBODY-C1C6-01 completed — та же scout observation (16 Fact + Theory 3 = 17 методов/19 кейсов, asserted facts по кейсам).
- ACT-COVGATE-01 completed — coverage diagnostic: argv `dotnet test tests/PgInline.Tests -c Debug -p:CoverageGate=true`, **exit code 0** (записано здесь как receipt-факт прогона; сам лог `.pdca/issue-91/rv2/logs/08-coverage-gate.log` содержит вывод тестов без echo exit — exit зафиксирован executor receipt'ом прогона), total 222 succeeded 222, line 49.10% (1639/3338), branch 48.17% (951/1974), Debug/net11.0 full без filter; XML `.pdca/issue-91/rv2/logs/08-coverage.cobertura.xml`, parse `.pdca/issue-91/rv2/logs/08-coverage-parse.txt`. Delta к baseline не интерпретируется (разные denominators/selection).

Findings F1-F9 (статусы): F1 closed; F2 closed; F3 closed; F4 closed (F1-F4 — EV actions выше, round 1); F5 closed (coverage diagnostic, candidate basis, без delta-интерпретации); F6 refuted (final build clean 0/0); F7 open (layer5/G0 residual unverified — не дефект продукта increment'а, defect key живого remainder); F8 **closed этой записью ACT** (CHECK record r2 отсутствовал в статусе — теперь записан выше, owner executor ACT); F9 **closed этой записью** (coverage exit code 0 записан выше с argv и log ref; ранее exit был только в receipt-прогоне, не в packet-логе).

Boundary: `.pdca/issue-91/rv2/boundary-stop-blocked.md` — STOP blocked (не limited/done/stopped), increment credited только N=1 r=2 n=1.

## ACT record

Resolution (только то, что определил завершивший этап PLAN; нового verdict нет): `goal cannot be measured under the available means`.

- Missing metric/instrument/basis: измеримость требуемого события «consumer-supplied extension загружается в embedded engine с тем же lifecycle, что bundled» не установлена — живого маршрута измерения нет. P2 показывает отсутствие пути загрузки (manifest schema1 без extension-секции и захардкоженный reviewed-набор, Open без extension-параметра, bootstrap только template seed, native argv без dynamic_library_path/preload, mac/win loader reject вне reviewed registry, Linux контракт вне unreviewed + DT_NEEDED libpginline; детали file:line — `.pdca/issue-91/rv1/probe-report.md`). P3-R: один успешный вход Ubuntu-24.04 (glibc 2.39, payload sha совпал, lock diff пуст, ldd без missing GLIBC), но smoke 0 запусков — dotnet отсутствовал в PATH pgbuild, не-PATH места не проверялись. P3-R2: вход из Stopped упал на vsock accept4 110 до кода дистро. P3-R3: три listing все vsock 110, Running не показан, вход не выполнялся, runtime-корни не проверены, отсутствие dotnet не доказано. Driver иной qualified runner не называет (host glibc 2.35, docker/podman нет, CI без push недоступен). Evidence: `.pdca/issue-91/rv1/p3r-receipt.md`, `.pdca/issue-91/rv1/p3r2-receipt.md`, `.pdca/issue-91/rv1/p3r3-receipt.md`, `.pdca/issue-91/rv1/logs/`.
- Не acceptance-cannot-determine, не infeasible, не already-established, не authorization conflict первично (основания — в terminal-plan.md).
- Completed: probe P1/P2/baseline и P3-R/R2/R3 receipts закреплены под evidence_root; продукт не изменялся.
- Remaining (residual): whole-goal #91 unmet/unverified — live-ядро (загрузка consumer extension в engine) и native scope до reopening не выполнены и не проверены.
- Baseline (не live proof): `dotnet build PgInline.slnx -c Debug` exit 0, 0 warnings/0 errors; `dotnet test tests/PgInline.Tests -c Debug` exit 0, total 203, succeeded 203, failed 0, skipped 0; @8442827, Debug. Лог: `/tmp/opencode/issue91-probe/baseline-build.log`, `/tmp/opencode/issue91-probe/baseline-test.log` (scratch пробы; сводка в probe-report.md).
- Handoff/closure: retrospective report от `pdca-check` (ses_d62422dbeffePB6Lfh24harsCz) получен и сохранён дословно в `.pdca/issue-91/rv1/retrospective-report.md`; outcome сохранён без нового verdict, record завершён этим же обновлением статуса вместе с §Lessons learned и closure-событием в Progress log. Продуктовый результат #91 не заявляется: whole-goal остаётся unmet/unverified до reopening по входам выше.

Reopening inputs (все обязательны; полный текст — `.pdca/issue-91/rv1/terminal-plan.md`):

| # | Вход | Критерий приёмки входа |
|---|---|---|
| 1 | Рабочий live-маршрут | Ubuntu-24.04 Running + вход без vsock, или иной разрешённый glibc≥2.39 runner; disposable smoke staging; запуск до lifetime; логи во время прогона; CI только фактически разрешён без запрещённого push, stage по commit/lock |
| 2 | Предустановленный dotnet host | Доступен запускающему пользователю штатно (PATH/DOTNET_ROOT/стандартное место); версии host и Microsoft.NETCore.App в receipt; установка в пробе установкой не считается |
| 3 | Payload + smoke-вход изнутри | Идентифицированы без изменения репозитория |
| 4 | Native scope / RID / trust / staging-контракт | Отдельное решение: происхождение .so, пути/идентичность, символы/зависимости, отказ; не выводится из автокоммита |
| 5 | ABI при native-изменениях | probe + docs/native-abi + abi-probe + payload вместе; без смены схемы основание фиксирует reopened PLAN; packaging только staged 5 RID |
| 6 | Live-доказательство | Consumer test extension через будущий путь vs bundled lifecycle, clean disposal/restart, негативные случаи reopened PLAN, логи во время прогона |

### r2 increment credited + boundary (ACT closed)

- Increment credited: `N=1 r=2 n=1` — только derived increment C1-C6 (managed слои 2-4). Whole-goal G0 not met; ни одна часть supplied Expected (загрузка в engine) increment'ом не закрыта.
- Campaign outcome (finalized в ACT после retrospective): **blocked** — STOP blocked, не limited, не done, не stopped. Источник: `.pdca/issue-91/rv2/boundary-stop-blocked.md` + CHECK r2 `.pdca/issue-91/rv2/check-report-r2.md`. Retrospective reused checker (ses_d622eb75bffeINLvsol55QKYZK) сохранён дословно в `.pdca/issue-91/rv2/retrospective-final-report.md`; record завершён этим же обновлением статуса вместе с §Lessons learned (Scope A/B) и closure-событием Progress log. Whole-goal G0 NOT met.
- Native identical к базе 036bfd18 (integrity receipt), ABI не менялся.

Residual / reopening (boundary STOP blocked):

| # | Residual | Что требуется для reopening |
|---|---|---|
| 1 | Native decision/authorization | Отдельное решение: поддерживаемые RID + trust policy для staged libs; направление autocommit/packaging само по себе не авторизует |
| 2 | Native acceptance per RID | Linux host_isolation/dlopen (DT_NEEDED libpginline), macOS darwin registry, Windows win registry + привязка acceptance к managed staging по path/hash/identity |
| 3 | ABI/payload determination | При смене ABI: abi-probe + docs/native-abi + payload вместе, rebuild/restage, manifest identity, 5-RID invariant |
| 4 | Qualified live route | glibc≥2.39 runner + предустановленный dotnet для smoke-пользователя + рабочий transport/логи (host 2.35; WSL vsock defect `env-wsl-vsock-accept4-110` открыт) |
| 5 | Live fixture | Consumer extension на PG17.5/ABI конкретного RID: load/use, disposal/restart, bundled parity, критерии — в reopened PLAN |

## Lessons learned

Retrospective report сохранён дословно: `.pdca/issue-91/rv1/retrospective-report.md` (pdca-check, сессия ses_d62422dbeffePB6Lfh24harsCz; packet: `.pdca/issue-91/rv1/retrospective-packet.md`). Completion signal из отчёта: `Completion ready persist verbatim/exact ref Lessons; outcome preserved no verdict.`

- Worked: PLAN завершился узким terminal outcome без переписывания критериев/managed-понижения/продуктовой работы; P2 картировал отсутствующие слои file:line; baseline 203 build0/0 сохранён как probe, не live; единственный успешный вход P3-R (glibc2.39, payload sha/lock/ldd факты); неуспешные попытки — с дословными ошибками/exit, P3-R3 precondition not met без входа и без заявлений о runtime-корнях.
- Did not: qualified live route не установлен (P3-R2 единственный вход + все три listing P3-R3 UtilAcceptVsock accept4 110; guest script не стартовал в P3-R2, входа не было в P3-R3); dotnet отсутствовал в PATH pgbuild в P3-R, не-PATH не проверялись; smoke 0 запусков, RuntimePackage/lifetime/bundled не достигались; live-ядро и native scope не исполнены/не проверены, whole-goal unmet; альтернативного runner нет.
- Uncertain: root cause vsock не установлен (провалы доказывают только transport rejection попыток).
- Differently: preflight маршрута измерения до live-критериев (runner Running, transport entry, версии, dotnet запускающего пользователя в стандартном месте, payload доступен, smoke entry стартует внутри; точный слой отказа); ограниченные повторы транспорта, затем явное решение о runner; precondition not established — никогда не выдавать за guest-утверждения или infeasibility; reopening только по записанным входам.
- Lessons: 1) live-route readiness — предусловие измерения, не деталь реализации. 2) Разделять transport/entry/guest-script/in-guest отказы дословно. 3) Сохранять whole goal и называть reopening inputs вместо сужения критериев.
- Transferable: датированный preflight receipt (runner/entry/версии/tool/payload/smoke reachability) до live; раздельные слои probe/baseline/transport/live с точными счётчиками; точный terminal outcome при отказе маршрута без managed-понижения.
- Limits: только packet, новой верификации нет; DO/CHECK absent помечены; runtime-корни за пределами PATH не проверены из-за упавших попыток; причина/remedy vsock не проверены, только вхождения.

### r2 step/cycle retrospective (Scope A)

Retrospective report сохранён дословно: `.pdca/issue-91/rv2/retrospective-final-report.md` (reused checker ses_d622eb75bffeINLvsol55QKYZK; packet: `.pdca/issue-91/rv2/retrospective-packet-final.md`). Completion: отчёт получен, outcome increment credited / campaign blocked сохранён без нового verdict retrospective'а.

- Worked: managed/native separation физична (4 src + 1 test + 6 docs, native identical YES); evidence привязано воспроизводимо (argv/exit/counts, failed build сохранён рядом с финальным чистым); EV-round — дешёвый верный инструмент (scout дал docs + Open path + test bodies, кандидат заморожен без траты attempt); substitute method легитимен и ограничен (прямой Open недоступен glibc2.35/WSL vsock, отклонение зафиксировано source observation + тестами); coverage diagnostic без заявления delta (denominators различаются); supersession discipline — переписано только противоречащее, native-abi/port-ноты не тронуты, baseline tests unchanged additive.
- Did not: evidence pack неполон на delivery (цена раунда: docs/Open ordering не был упакован, материал существовал в checkout, но в delivery шли только run receipts; root cause — inference); bookkeeping отставал (статус CHECK r1 text/нет progress recheck, gate exit в packet, не в log — найдено CHECK, закрыто ACT); tension инструкции packet'а (.pdca-only read scope против judge-from-diff → требуемые чтения denied, понадобилась отдельная observation).
- Differently (A): паковать observation вместе с кандидатом (line quotes по каждой клаузе); называть substitute method в DO report; писать статус/exit во время прогона; снять tension — дать worktree read или убрать judge-from-diff.
- Lessons A: L1 behavior-at-boundary и path-reaches-boundary — два разных утверждения; второе требует source-observed последовательности в доставленном evidence. L2 EV-round дешёв и неразрушителен и верен для observability gaps только когда observations в том же evidence root привязаны к замороженному кандидату. L3 bookkeeping drift — recording defect: producer закрывает запись во время прогона.

### Campaign (top-level) retrospective (Scope B, parent-only)

Отчёт тот же файл `.pdca/issue-91/rv2/retrospective-final-report.md`, секция Scope B пишется только из parent-only анализа; уроки Scope A сюда не агрегируются, результаты шага не пере judged'ятся.

- Worked (campaign process): boundary briefs закреплены diffable (process), handovers верифицированы, independence записана/substituted reused, recovery stop-without-diff направлен в planner revision, closure reopening inputs по remainder, evidence закреплено по шагам.
- Defects B: B1 status form/container mismatch (r1 terminal + r2 resume в одном flat файле, form unfrozen→incremental без реструктуризации скелета; impact — recovery readability; предложено per-revision секции с сохранением r1 verbatim; uncertainty medium, intent не записан). B2 single-writer lag (CHECK record/exit отсутствовали на момент checks, написаны ACT; предложено писать в тот же момент шага; uncertainty low). B3 independence metadata не всплывала на dispatch (efforts unknown с обеих сторон, одних разных моделей достаточно хрупко; предложено dispatch несёт model+effort host metadata, DO захватывает producer effort; uncertainty medium). B4 live transport defect съел повторные попытки (vsock, qualified route никогда; precondition gates по попыткам спроектированы, но раунды r1 закрылись measurability, owner resume сменил контракт, defect открыт 0 fixes на layer5; предложено после первого transport rejection при неизменной precondition — plan-level альтернатива runner/defer boundary вместо повторных listings; uncertainty medium, cause не установлен, routing не fault).
- Lessons B: L1 resume — реструктурировать per-revision секции, r1 verbatim сохранять. L2 single-writer пишет в момент события. L3 dispatch несёт model+effort metadata: independence — не одна конечность.
- Limits (общие для A+B из отчёта): только packet, два названных артефакта не читались напрямую (substance packet-reported); новой верификации нет; транскрипты не реконструированы (why — inferred); live layer5 не выполнялся, defect открыт, G0 unmet не перерешается; counters/defect unchanged; observed vs inferred помечены (A root causes — inferred, B drafting — inferred).

## Revision history

2026-12-22T12:47:34Z | r1 → r2 | resume по новому решению владельца: stage contract меняется (increment слои 2-4), supplied Expected неизменен, терминальный коммит 036bfd18 сохранён в истории; outgoing r1/n0 — ACT closed stop (goal cannot be measured)
2026-12-22T15:49:12Z | r2 → r3 | step A Linux native acceptance по booking planner; outgoing r2/n1 — ACT closed STOP blocked (increment credited C1-C6, G0 unmet)

## Defect history

`env-wsl-vsock-accept4-110 | probe P3-R (listing1 fail→listing2 success, entry success), P3-R2 (entry fail), P3-R3 (listings 1–3 fail) | fixes applied: 0 | .pdca/issue-91/rv1/logs/p3r.log; .pdca/issue-91/rv1/logs/p3r2.log; .pdca/issue-91/rv1/logs/p3r3-list-1.log; .pdca/issue-91/rv1/logs/p3r3-list-2.log; .pdca/issue-91/rv1/logs/p3r3-list-3.log | last recurrence/escalation: P3-R3 precondition not met, вход не выполнялся`

## Changed files

- `.pdca/status/issue-91.md` → создан этот cycle-статус (packet-стадия ACT, продукт не тронут)
- `.pdca/issue-91/rv1/terminal-plan.md` → terminal PLAN substance дословно
- `.pdca/issue-91/rv1/probe-report.md` → probe-отчёт P1/P2/baseline/P3 дословно
- `.pdca/issue-91/rv1/p3r-receipt.md`, `.pdca/issue-91/rv1/p3r2-receipt.md`, `.pdca/issue-91/rv1/p3r3-receipt.md` → receipts квалификационных проб дословно
- `.pdca/issue-91/rv1/issue91.json`, `.pdca/issue-91/rv1/logs/p3r.log`, `.pdca/issue-91/rv1/logs/p3r2.log`, `.pdca/issue-91/rv1/logs/p3r3-list-1.log`, `.pdca/issue-91/rv1/logs/p3r3-list-2.log`, `.pdca/issue-91/rv1/logs/p3r3-list-3.log` → копии scratch-оригиналов проб
- `.pdca/issue-91/rv1/retrospective-packet.md` → retrospective handoff для pdca-check
- `.pdca/issue-91/rv1/retrospective-report.md` → retrospective report от pdca-check дословно (closure ACT)
- `src/PgInline/Engine/PgConsumerExtensions.cs` → публичные типы consumer-набора + валидация (r2)
- `src/PgInline/Bootstrap/ConsumerExtensionStaging.cs` → internal staging/tracking/managed config (r2)
- `src/PgInline/Engine/PgInline.cs` → новый Open overload + OpenCore, staging после bootstrap до native Open (r2)
- `src/PgInline/Engine/PgInline.Extensions.cs` → комментарий Reviewed (consumer-staged не Reviewed) (r2)
- `tests/PgInline.Tests/Bootstrap/ConsumerExtensionStagingTests.cs` → новые unit-тесты C1-C4/C6 (r2, аддитивно)
- `README.md`, `docs/bootstrap-lifecycle.md`, `docs/copy-and-pgvector.md`, `docs/parameters-and-results.md`, `docs/provider-contract.md`, `docs/runtime-validation.md` → docs supersession только в части C1-C5 (r2)
- `native/src/host_isolation.c` → Linux staged-only dlopen acceptance + roots setter/clear (r3 step A)
- `native/src/host_isolation.h` → декларация `pginline_set_staged_extension_roots` (r3)
- `native/src/postgres_bridge.c` → guarded `#ifdef __linux__` вызов записи корней в `open_engine` (r3)
- `src/PgInline/Bootstrap/ConsumerExtensionStaging.cs` → комментарий перекрёстной ссылки на tracking-имя (r3, без логики)
- `src/PgInline/Engine/PgInline.cs` → XML-doc remarks: Linux staged acceptance/link, mac/win registry (r3)
- `tests/native/consumer_fixture/**` → authored C fixture + control/SQL + README сборки CI (r3, не shipped payload)
- `tests/PgInline.IntegrationTests/ConsumerExtensionLiveTests.cs` → authored live-тесты step A, compile-only (r3)
- `README.md`, `docs/bootstrap-lifecycle.md`, `docs/copy-and-pgvector.md`, `docs/parameters-and-results.md`, `docs/provider-contract.md`, `docs/runtime-validation.md` → Linux-формулировки A5 (r3)
- `.pdca/issue-91/rv3/**` → evidence step A (plan, symbol audit, скрипты прогонов/integrity, логи)
- `.pdca/issue-91/rv2/**` → evidence r2 (plan, config-evidence, digest/integrity скрипты, логи прогонов)
- `.pdca/issue-91/rv2/check-report-r2.md`, `.pdca/issue-91/rv2/boundary-stop-blocked.md`, `.pdca/issue-91/rv2/retrospective-packet-final.md`, `.pdca/issue-91/rv2/retrospective-final-report.md` → CHECK r2 / boundary / retrospective packet+report (ACT closure)

## Git state

`status path: .pdca/status/issue-91.md — created this cycle · untracked (durable on disk, not committed)` · worktree: `/home/alex/sources/pginline-worktrees/work-0.1.12-issue-91-arbitrary-extensions` · branch: `work/0.1.12-issue-91-arbitrary-extensions` · tip: `844282770f4bd479315a07cd1630470020abd467` · коммитов на packet-стадии нет, stage не выполнялся; task-owned изменения выше pending commit, как indexed не заявляются.
Notice: planner payload5003 назвал ветку без issue-91 сегмента — использован кампанийный паттерн caller'а `work/0.1.12-issue-91-arbitrary-extensions`; критерии это не меняет.
r2 ledger: product commit `700079e2a5a000e30b11a8bfc1b07b0c2a6c6f9c` (`issue-91: consumer extension staging (resume r2)`, 11 файлов product/tests/docs); этот статус коммитится отдельным следующим коммитом `issue-91: ACT closed — campaign blocked (status)`; push/merge не выполнялись.
r3 step A ledger: credit `N=1 r=3 step-A n=1` зафиксирован product-коммитом `e8ba0ac6b1fe23cf46701415ad0ab2098a331c1c` (`issue-91: Linux staged extension acceptance (step A)`, 16 файлов: host_isolation.c/.h, postgres_bridge.c, ConsumerExtensionStaging.cs/PgInline.cs, fixture 4 файла, ConsumerExtensionLiveTests.cs, README + 5 docs) поверх базы `6ad25f4`; этот статус коммитится отдельным следующим коммитом `issue-91: ACT step A closed — checkpoint step B (status)`; push/merge не выполнялись.

## Step records

### Step step-A-linux-acceptance

#### Current state

- step: `step-A-linux-acceptance` · cycle: `N=1` · revision: `r=3` · attempt: `n=1` · phase: `ACT` · record: `completed`
- basis: HEAD `6ad25f423d40115cc4a7322daa6b7e460524ed14` (product r2 `700079e2a5a000e30b11a8bfc1b07b0c2a6c6f9c`); ABI в ветке 8; baseline unit 222
- evidence root: `.pdca/issue-91/rv3/`
- defect `env-wsl-vsock-accept4-110` сохраняется открытым для live remainder (см. §Defect history выше; fixes applied: 0)
- outcome: `credited local scope (ACT closed; checkpoint seed step B; whole-goal G0 NOT met)`

#### PLAN record

`.pdca/issue-91/rv3/stepA-plan.md` — planner brief шага A дословно по существу: A1 staged-only native acceptance Linux, A2 symbol/link audit, A3 ABI gate, A4 authored fixture CI-pending, A5 docs; scope только Linux (macOS шаг B, Windows шаг C будущие boundary).

#### DO result

Candidate step A готов для CHECK (DO report: `.pdca/issue-91/rv3/stepA-do-report.md`): A2 аудит (`stepA-symbol-audit.md`) — ABI8 сохраняется, consumer линкуется DT_NEEDED `libpginline.so`; A1 Linux `__wrap_dlopen` staged-identity (canonical pkglib + tracking record, bundled прежний путь, unstaged reject EPERM до загрузки); A4 fixture `tests/native/consumer_fixture/` authored, compile локально CI-pending (нет сгенерированных PG заголовков); authored integration тесты `ConsumerExtensionLiveTests` compile-only. Runs: syntax host_isolation/bridge-gnu rc=0, build slnx rc=0 0/0, full unit 222/222 rc=0, integrity vs `6ad25f4` (mac/win diff пуст, ABI пины diff пуст, baseline tests unchanged) — логи `.pdca/issue-91/rv3/logs/`. Live загрузка не выполнялась (CI remainder); CHECK не запускался, verdict нет.

#### CHECK record

CHECK r1: A1–A4 met local; A5 unverified (findings F-A5-01, F-SCOPE-02, F-EV-03, F-A4-CIWIRE-04, F-A1-HASH-05, F-A2-STAGE-06) — substance в `.pdca/issue-91/rv3/stepA-check-packet-r2.md` brief.
EV actions round 1 completed (evidence-only, candidate frozen):
- ACT-A5-DOCS completed (A5, F-A5-01) — scout docs observation в `.pdca/issue-91/rv3/scout-observations-stepA.md` (per-file quotes; superseded rewritten; no live claim).
- ACT-SCOPE-HOSTISOLATION completed (A1 scope, F-SCOPE-02) — та же observation (CMakeLists Linux-only block target_sources:28, bridge `#ifdef __linux__` guard, darwin/win loaders unchanged diff empty).
- ACT-FIXTURE-TESTBODIES completed (A4, F-A4-CIWIRE-04 context) — та же observation (fixture bodies authored not copy; tests staging/OpenStaged/negatives/guards; CI wiring grep absent → remainder stands).
ACT-EV03-RECEIPT completed ранее (F-EV-03): 02c actual compile exit 0 empty stdout/stderr, old 02b preserved.
CHECK r2 accepted: A1–A5 met local scope (`stepA-check-report-r2.md`); F-A5-01/F-SCOPE-02/F-EV-03 closed; F-A4-CIWIRE-04, F-A1-HASH-05, F-A2-STAGE-06 open remainders; F-EV-07 (low) repaired этой записью ACT (scout artefact + эти строки). Independence: reused checker ses_d618966f8ffel0NDRKXvpf4vOq (minimax) / producer muse-ember effort unknown. No product defect.

#### ACT record

Step A credited (local scope, CHECK r2 accepted; whole-goal G0 NOT met): basis HEAD `6ad25f4` + diff по integrity receipt; credited = Linux staged-only acceptance (A1) + symbol/link audit ABI8 preserved (A2/A3) + authored fixture/tests compile-evidence (A4) + Linux docs (A5). Retrospective reused checker получен и сохранён (`.pdca/issue-91/rv3/stepA-retrospective-report.md`); record завершён этим же обновлением статуса вместе с demoted Lessons learned и closure-событием Progress log.
Checkpoint: campaign `running`; disposition `open`; credited increment `N=1 r=3 step-A n=1` (booking на входе ACT — counters без изменений в этой записи; credit фиксируется product-коммитом кандидата A поверх `6ad25f4`, sha — в Git state ниже); next-step seed = step B macOS (boundary `.pdca/issue-91/rv3/stepA-boundary-B.md`); resume point: booking шага B после credit-коммитов (B станет n=2 только после своего accepted CHECK по planner booking). Remainders без молчаливого закрытия: F-A4-CIWIRE-04, F-A1-HASH-05, F-A2-STAGE-06, defect env-wsl-vsock-accept4-110, live/CI proof. Top-level Lessons learned кампании: pending (финальная кампания не закрыта; per-step Scope A записан в demoted record шага).

#### Lessons learned

Retrospective report сохранён дословно: `.pdca/issue-91/rv3/stepA-retrospective-report.md` (reused checker ses_d618966f8ffel0NDRKXvpf4vOq, minimax; packet `.pdca/issue-91/rv3/stepA-retrospective-packet.md`). Completion: отчёт получен, outcome шага A (credited local) сохранён без нового verdict retrospective'а; record завершён этим же обновлением статуса.

- Worked: local-credit framing judgeable без qualified live (authored+compile+tests, loading CI remainder; build 0/0, unit 222, syntax 0, fixture rc1 honest); managed/native separation (comments/XML only, baseline 222 preserved); A2 reproducible nm/readelf script carried ABI8 no-change; EV-round evidence-only closed r1 gaps без траты attempt на замороженном кандидате; supersession только противоречащих Linux формулировок, native-abi/pins untouched, fixture not shipped.
- Did not: scout artefact не был persisted в evidence root (пережил только в packet) + статус без Progress rows EV actions (single-writer lag recurrence); DO цитировал пустой 02b log как rc0 (F-EV-03 repair); mac/win untouched методом оказался path-scoped diff — non-probative для shared host_isolation (settled build topology); fixture без CI wiring (F-A4-CIWIRE open).
- Uncertain: pinned observation faithful без durable cross-check на тот момент; candidate-rebuild equivalence = inference по неизменным inputs/pins (F-A2-STAGE-06); staged security posture documented, never runtime exercised; live dlopen designed only.
- Differently: observation artefact в evidence root в момент-produced + status Progress same step; platform scope по build topology, не path diff; compile receipts из owning script с argv/exit, superseded logs untouched; deferred-to-CI = именованный CI deliverable с owner/step или unreachable.
- Lessons: 1) evidence packaging — deliverable; observation только в packet не durable, статус-строки обязательны. 2) cross-platform scope доказывается build topology. 3) deferred CI без owner/step — aspirational.
- Limits: packet-only, новой верификации нет, продукт не тронут retrospective'ом; whole-goal unmet, live remainders открыты (fixture compile/wiring/live load/DT_NEEDED/restaging + B/C).

#### Revision history

2026-12-22T15:49:12Z | r2 → r3 | step A Linux native acceptance (planner booking); outgoing r2/n1 — ACT closed STOP blocked, increment r2 credited

## Progress log

2026-12-22T12:31:52Z | PLAN | r1 | n=0 | plan ready (terminal): goal cannot be measured under the available means | .pdca/issue-91/rv1/terminal-plan.md
2026-12-22T12:32:25Z | ACT | r1 | n=0 | ACT opened (PLAN → ACT terminal); retrospective packet prepared, record remains open pending retrospective report | .pdca/issue-91/rv1/retrospective-packet.md
2026-12-22T12:33:50Z | ACT | r1 | n=0 | ACT closed: retrospective persisted, outcome preserved goal cannot be measured under the available means, residual whole-goal unmet/unverified | .pdca/issue-91/rv1/retrospective-report.md
2026-12-22T12:47:34Z | PLAN | r2 | n=1 | plan ready (resume): N=1 preserved, r1→r2, increment C1-C6, layer (5) excluded, G0 whole-goal remainder unmet/unverified | .pdca/issue-91/rv2/plan-r2.md
2026-12-22T12:47:34Z | DO | r2 | n=1 | DO started (resume increment: acceptance/integrity/staging/managed config/docs/tests) | .pdca/issue-91/rv2/plan-r2.md
2026-12-22T12:53:00Z | DO | r2 | n=1 | candidate ready for CHECK: build exit0 0/0, class 19/19 TRX, full unit 222/222, integrity vs 036bfd18 native identical/базовые тесты целы; layer5 live unverified | .pdca/issue-91/rv2/logs/06-integrity-receipt.txt
2026-12-22T13:03:58Z | CHECK | r2 | n=1 | CHECK r2 accepted increment C1-C6 (F1-F4 closed via EV round1, F5 closed diagnostic, F6 refuted, F7 residual open, F8/F9 closed by ACT bookkeeping entry); boundary STOP blocked | .pdca/issue-91/rv2/check-report-r2.md
2026-12-22T13:03:58Z | ACT | r2 | n=1 | ACT packet prepared: increment credited N=1 r=2 n=1, campaign outcome draft STOP blocked pending retrospective, record open | .pdca/issue-91/rv2/retrospective-packet-final.md
2026-12-22T13:06:28Z | ACT | r2 | n=1 | ACT closed: retrospective-final persisted (Scope A cycle / Scope B campaign lessons separately), campaign outcome blocked finalized, increment r2 credited C1-C6, whole-goal G0 NOT met, residual layer5/live open | .pdca/issue-91/rv2/retrospective-final-report.md
2026-12-22T12:54:11Z | DO | r2 | n=1 | CHECK packet packed (candidate mode, check.md verbatim + 14 overlay sections, end marker verified); candidate frozen, no reruns, no commits | .pdca/issue-91/rv2/check-packet.md
2026-12-22T15:49:12Z | PLAN | r3 | n=1 | plan ready (step A): booking step-A-linux-acceptance, N=1 preserved, r2→r3, attempt n=1 до acceptance, Linux A1-A5, defect env-wsl открыт | .pdca/issue-91/rv3/stepA-plan.md
2026-12-22T15:49:12Z | DO | r3 | n=1 | DO started (step A: A2 symbol audit → A1 Linux staged acceptance native → A4 fixture/tests → A5 docs) | .pdca/issue-91/rv3/stepA-plan.md
2026-12-22T15:53:40Z | DO | r3 | n=1 | candidate ready for CHECK: A2 audit ABI8 preserved; syntax rc0 (fixture CI-pending no headers); build slnx exit0 0/0; full unit 222/222; integrity vs 6ad25f4 mac/win+ABI diffs empty | .pdca/issue-91/rv3/stepA-do-report.md
2026-12-22T15:54:46Z | DO | r3 | n=1 | CHECK packet packed (candidate mode, check.md verbatim + 14 overlay sections, end marker verified); candidate frozen, no reruns, no commits | .pdca/issue-91/rv3/stepA-check-packet.md
2026-12-22T15:59:37Z | DO | r3 | n=1 | EV receipt repair (F-EV-03, evidence only, counters unchanged): actual postgres_bridge.c -D_GNU_SOURCE compile exit 0, 0 warnings; old empty 02b preserved | .pdca/issue-91/rv3/logs/stepA-02c-syntax-postgres-bridge-gnu.log
2026-12-22T16:01:05Z | DO | r3 | n=1 | CHECK recheck packet r2 packed (candidate mode, check.md verbatim + 14 overlay sections, end marker verified; EV-round evidence embedded); candidate frozen, no reruns, no commits | .pdca/issue-91/rv3/stepA-check-packet-r2.md
2026-12-22T16:04:03Z | CHECK | r3 | n=1 | ACT-A5-DOCS completed round1 (A5/F-A5-01 closed): docs per-file observation pinned | .pdca/issue-91/rv3/scout-observations-stepA.md
2026-12-22T16:04:03Z | CHECK | r3 | n=1 | ACT-SCOPE-HOSTISOLATION completed round1 (F-SCOPE-02 closed): CMake Linux-only block + bridge __linux__ guard + darwin/win diff empty observed | .pdca/issue-91/rv3/scout-observations-stepA.md
2026-12-22T16:04:03Z | CHECK | r3 | n=1 | ACT-FIXTURE-TESTBODIES completed round1 (A4 context): fixture/test bodies observed; CI wiring grep absent (F-A4-CIWIRE-04 remains) | .pdca/issue-91/rv3/scout-observations-stepA.md
2026-12-22T16:04:03Z | CHECK | r3 | n=1 | CHECK r2 accepted step A local scope (A1-A5 met local; F-A5-01/F-SCOPE-02/F-EV-03 closed; F-A4-CIWIRE-04/F-A1-HASH-05/F-A2-STAGE-06 open remainders; no product defect) | .pdca/issue-91/rv3/stepA-check-report-r2.md
2026-12-22T16:04:03Z | ACT | r3 | n=1 | ACT packet prepared: step A credited local, checkpoint seed step B macOS, campaign running, record open pending retrospective (F-EV-07 repaired) | .pdca/issue-91/rv3/stepA-retrospective-packet.md
2026-12-22T16:07:02Z | ACT | r3 | n=1 | ACT closed: retrospective persisted, step A credited local scope N=1 r=3 step-A n=1, checkpoint seed step B, campaign running, whole-goal G0 NOT met | .pdca/issue-91/rv3/stepA-retrospective-report.md
