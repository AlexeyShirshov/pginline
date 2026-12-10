---
name: dotnet-pdca-overlay
description: "Generic .NET overlay for the global `pdca-dotnet` cycle: host .NET skill routing by task signal and the design base (public API extend-only, SOLID/DRY, type design) for DO/CHECK. Load together with `pdca-dotnet` before PLAN in any .NET repository using the dotnet templates, then add that project's own overlay."
---

# dotnet: PDCA-оверлей (generic)

Проектные дополнения к глобальному скиллу **`pdca-dotnet`** для любого
.NET-проекта на этом шаблоне. Загружай их **вместе** с ним и **до PLAN**:
сначала `pdca-dotnet` (машина состояний, гейты, делегирование), затем этот
оверлей. Здесь — только generic-часть: роутинг хостовых скиллов и
дизайн-база. Гейты и машину состояний оверлей **не меняет** — уточняет
содержание фаз. Что добавляет конкретный проект — см. «Проектная часть» ниже.

## Хостовые dotnet-скиллы

Канонический источник таблицы — `AGENTS.md` §.NET skills routing; здесь её
копия **не** дублируется (один источник правды — таблица в `AGENTS.md`).
Подключай скилл по сигналу задачи (до PLAN), а не все сразу:

- Сигнал задачи → имена скиллов: таблица в `AGENTS.md` §.NET skills routing.
- Скилл зарегистрирован в профиле → загружай через `skill` tool.
- Скилл не зарегистрирован → читай напрямую из пака:
  `~/.config/opencode/skills-deepseek/<name>/SKILL.md` (хостовый путь —
  поправьте под своё окружение).
- Сигнал неясен → загрузи `dotnet-advisor` (роутер пака) и пусть он
  маршрутизирует.

Критерий завершённости шага: каждый подключённый скилл назван в handoff
следующей фазы; скиллы вне сигнатуры задачи не загружены.

### Дизайн-база (встроено из api-design, dotnet-solid-principles, type-design-performance)

Полные версии остаются в паке (`~/.config/opencode/skills-deepseek/<name>/SKILL.md`); здесь
обязательный минимум для DO и CHECK.

**Публичный API.**
- Extend-only: не удалять и не менять публичные члены; расширять новыми перегрузками, типами,
  опциональными параметрами.
- Три совместимости: source, binary, wire. Ломая любую — фиксируй это в PLAN/ACT и в версии.
- Безопасно в любой релиз: новые перегрузки, опциональные параметры, новые типы/члены. Опасно:
  удаление/переименование, смена типа/порядка параметров или возврата, сужение доступа, новый
  обязательный параметр.
- Сначала `[Obsolete("... Use X instead")]` и новый API; удаление — только в мажоре.
- `CancellationToken` всегда последний; без сокращений в именах; суффикс `Async` — только при
  синхронном близнеце (парное правило: `AGENTS.md` §Conventions); `Try`-паттерн для
  частых отказов; никакого `async void`.
- Возврат: `IReadOnlyList<T>` вместо `IEnumerable<T>`, `IAsyncEnumerable<T>` для стриминга,
  `ValueTask` только при частом синхронном завершении.
- Wire: обратная и прямая совместимость, строковая сериализация enum, явные дискриминаторы вместо
  `$type`.
- Чек-лист PR: нет удалённых членов, нет смены сигнатур, нет новых обязательных параметров,
  API-approval обновлён.

**SOLID/DRY.**
- SRP: класс описывается одним предложением без «and»; >3–4 зависимостей в конструкторе — сигнал
  сплита.
- OCP: switch по типу → стратегия/полиморфизм; новая функциональность не правит существующий код.
- LSP: никаких `NotSupportedException` в переопределениях; ковариантность массивов небезопасна —
  `IReadOnlyList<T>`/`IEnumerable<T>`.
- ISP: узкие ролевые интерфейсы; принимай самый узкий тип, который нужен (`IEnumerable<T>` для
  итерации, `IReadOnlyList<T>` для индексации).
- DIP: абстракции на границах модулей, не `IFoo`/`Foo` для каждого класса; зависимости через
  конструктор.
- DRY: rule of three; не сливать похожий код из разных bounded contexts.

**Дизайн типов.**
- Sealed по умолчанию (кроме extension points и абстрактных баз); `readonly struct` для малых
  иммутабельных значений.
- struct vs class: ≤16 байт идеально, 17–64 допустимо, >64 — класс; крупные `readonly struct`
  передавай `in`.
- Неизменяемые коллекции на границе API; `FrozenDictionary` для статических lookup-таблиц (не для
  мутабельных).
- Откладывай материализацию: один `.ToList()` в конце, а не в середине цепочки.
- `Span<T>` в синхронных путях, `Memory<T>` в async; `ValueTask` только для горячих путей с частым
  синхронным завершением.

## Проектная часть (PgInline)

Этот оверлей сознательно не знает проекта. Проектные дополнения PgInline:

- [x] Карта проекта: `AGENTS.md` §Project specifics (layout `src/PgInline` + `Interop/`,
      `native/` с `upstream.lock`, `scripts/`, `tests/`, `docs/`).
- [x] Регистры/артефакты цикла: локальная рабочая зона `.pdca/` (в `.gitignore`;
      версионируются только статусы в `.pdca/status/`). Внешних регистров проекта нет.
- [x] Предметные агенты проекта: отсутствуют; ограничения цикла встроены в DO/CHECK выше.
- [x] Live-маршрут тестов: `.opencode/skills/running-integration-tests/SKILL.md`
      (smoke-скрипты + parity против stock PostgreSQL 17.5; xUnit-тестов нет).
- [x] Perf-приёмка: не объявлена; perf-доказательства вне цикла не требуются.
- [x] Coverage-гейт: unit-baseline замерен 2026-12-10 на `c81d181`
      (знаменатель — сборка `PgInline`, Debug/net11.0, полный unit-сьют
      `tests/PgInline.Tests`, 194 теста: line 43.76%, branch 43.48%), unit-порог
      43 в `Directory.Build.props`; комбинированный branch-гейт 50% (unit
      Debug + integration Release из CI, union-merge, сейчас 65.75%) —
      `AGENTS.md` §Coverage. Mutation-гейты не объявлены. Релизные ворота —
      per-RID CI (`.github/workflows/native-candidate.yml`, `publish-nuget.yml`)
      и installed-package smoke; managed-only сборка релизным доказательством
      не является.
- [x] Assertion style: xUnit `Assert.*` в unit/integration проектах;
      `Require(...)`-хелперы в smoke (`tests/PgInline.Smoke/Program.cs`).

Критерий завершённости: ни один пункт чек-листа не остался с плейсхолдером
или словом TODO.
