# DESIGN — integ-recalc-self-heal (E1)

База: origin/main `1b6a4a22f`. Читано лише `git show` / `git grep`. Скорочення як у `RECALC-MECHANISM-main.md`.

## 1. Вибір: transactional outbox намірів `ops.RecalcOutbox` + диспетчер; нічний ремонт через той самий outbox

**Постановка (квіз 21.12: «у ТІЙ САМІЙ транзакції»).** Будь-яка постановка перерахунку, що зараз іде після коміту, стає вставкою рядка-наміру в `ops.RecalcOutbox` **всередині транзакції зміни**. Диспетчер після коміту розгортає намір у звичайні виклики `ICalculationTrigger` / `IBackgroundJobScheduler` — coalesced, як і зараз.

Рядок є двох видів:
- **`Job`** — готові ціль і payload. Використовується там, де їх уже пораховано в транзакції: PATCH, рядок, шапка.
- **Намір** — `OpenedPeriod(projectId, periods)`, `MigrationRecalc(projectId)`, `MethodologyPublished(versionId)`, `SourceApproval(doc, sheet, period, change)`, `SourceChanged(doc, periods, months)`, `Materialized(doc, period)`, `IntegrityRepair(rule, doc, period)`. Використовується там, де пошук цілей дорогий. Розгортання — поза транзакцією: транзакція зміни не довшає на читання.

**Database-режим.** PATCH / CreateRow / DeleteRow і подібні вже ставлять задачу в транзакції (`EnlistsInCallerTransaction`, `DbBackgroundJobScheduler.cs:68`). Їх не чіпаємо: рядок `itg.JobProgress` уже є outbox. Outbox потрібен лише точкам групи A нижче.

**Quartz-режим.** Декоратор `OutboxingScheduler`: якщо `EnlistsInCallerTransaction=false` і є ambient-транзакція, він пише рядок `Job` замість виклику Quartz. Так група B стає атомарною без правки кожної точки.

## 2. Точки постановки після коміту (origin/main)

**A — після коміту в ОБОХ режимах; збій лише логується → намір в outbox (у транзакції зміни):**

| # | Де стається зміна → постановка | Збій зараз |
|---|---|---|
| A1 | `MigrateDocumentVersionHandler.cs:1294` → `MigrationRecalculation.cs:51` | log `:73-80` |
| A2 | `PeriodStateJob.cs:609`, `ProjectWindowHandlers.cs:381`, `ProjectQueryHandlers.cs:488` → `OpenedPeriodRecalculation.cs:55` | log `:62-65` |
| A3 | `PublishMethodologyHandler.cs:123,228` → `MethodologyPublishRecalculation.cs:119` | log `:115-150` |
| A4 | `ApproveSheetHandler.cs:269-271`, `Workflow/ReopenDocumentHandler.cs:304-306` → `SourceApprovalChangeTrigger.cs:236` | без повтору |
| A5 | `FormulaRecalculationJob.cs:427-428`, `RecalculationJob.cs:1409` → `SourceDocumentChangeHook.cs:210-211,259` | log `:272-274` |
| A6 | `FormulaRecalculationJob.cs:441` → `EditAutoRecalculation.cs:373-378` (після коміту формул FRJ) | повтор FRJ не відновлює `-auto` |
| A7 | `MaterializeCollectedDataJob.cs:460`, `.CellBindings.cs:775,781`; `RowWindowFetchJob.cs:174`; `SourceEventSyncJob.cs:1886` (finally) | повтор задачі дає `Applied=0` → без постановки |
| A8 | `PermitMaterializationRecalculation.cs:44`; `GasCompositionService.cs:1059`; `DocumentSourceHandlers.cs:97` (НП: чи в транзакції) | log |

**B — у транзакції в Database, після коміту в Quartz → `OutboxingScheduler`:**
- `PatchCellsHandler.cs:334,442,4319` (enlist `:322`)
- `CreateRowHandler.cs:205,214` (`:181`)
- `DeleteRowHandler.cs:615` (`:159`)
- `DocumentHeaderHandlers.cs:846-847` (`:370`)
- `DocumentSheetCopyHandler.cs:275` → `SheetNameRecalculation.cs:76,103`
- `GetDocumentTablesHandler.cs:109`
- `RefreshPermitBindingHandler.cs:318` (`:165`)
- `ExcelImporter.cs:593,609` (`:573`)
- `DocumentSourceHandlers.cs:253` (`:194`)
- `SourceEventSyncJob.cs:1423`

**C — носій сама задача; збій кидає → повтор або `JobFailureFollowUp`; outbox не потрібен:**
- `RecalculationJob.cs:1707,2489`
- `RecalculationJob.Nightly.cs:301`
- `CrossPeriodFanOut.cs:98,134`
- `RegistryImpactRecalculationJob.cs:123,151-156`
- `ApprovedDependentsFallback.cs:112`
- `DocumentRecalcMarkSweeper.cs:93`

**D — синхронний запит людини; збій = помилка HTTP, нічого не закомічено:**
- `RecalculateDocumentHandler.cs:419,422`
- `RunCalculationHandler.cs:176`
- `RecalculateImpactedHandler.cs:156`

Сторож Architecture: виклик постановки перерахунку поза переліком C/D і поза транзакцією → червоне. Новий тригер не забудеться.

## 3. Таблиця й диспетчер

**Таблиця** `ops.RecalcOutbox`:

| Колонка | Тип |
|---|---|
| `Id` | bigint identity PK |
| `Kind` | varchar(40) |
| `DedupKey` | nvarchar(200) |
| `PayloadJson` | nvarchar(max) |
| `CreatedAt` | datetime2 |
| `AvailableAt` | datetime2 |
| `Attempts` | int |
| `LastError` | nvarchar(400) |
| `DispatchedAt` | datetime2 NULL |

Індекси:
- `IX_RecalcOutbox_Pending (AvailableAt, Id) WHERE DispatchedAt IS NULL`;
- унікальний `UX_RecalcOutbox_Dedup (Kind, DedupKey) WHERE DispatchedAt IS NULL` — злиття. Вставка йде `WHERE NOT EXISTS`, а 2601 гаситься: такий самий намір уже чекає.

**Диспетчер** `RecalcOutboxDispatcher`:
- **Зчитування.** `UPDATE TOP(50) … WITH (READPAST, UPDLOCK, ROWLOCK)` → обробник за `Kind`.
- **Database-режим.** Позначка `DispatchedAt` і постановка задач лежать в одній транзакції, тож маємо рівно один раз.
- **Quartz-режим.** Спершу постановка, потім позначка. Якщо процес упаде між ними, намір повториться. Це нешкідливо: усі постановки coalesced, а автоперерахунки мають `SkipIfFresh` (RJ:319-324).
- **Збій.** Backoff 5 с / 30 с / 2 хв / 10 хв. Після 10 спроб — запис у звіт адміну (§5). Рядок лишається видимим.
- **Межа.** Звичайний шлях займає ≤ 10 с: цикл раз на 5 с плюс пробудження в процесі після коміту. З повторами — ≤ 15 хв. AC-1 перевіряє межу 2 хв для одного збою.
- **Прибирання.** Рядки з `DispatchedAt` старші за 7 днів, пачками по 4000.

**Незалежність від режиму черги.** Outbox і диспетчер лежать у SQL, а не в Quartz RAM-store. Диспетчер — `IRecurringJob` у процесі, що виконує задачі: Executor=Api або Worker. Він виконується в обох режимах (`RecurringScheduleService`) і кличе лише `IBackgroundJobScheduler` поточного режиму.

## 4. Ремонт цілісності (квіз 21.12)

Кожна знахідка обробляється за одним правилом. Значення напряму не правляться.

1. **Позначка «застаріло».** Новий `calc.StaleMark(DocumentId, PeriodKey, Rule, CreatedAt)`. Предикат застарілості (`MethodologyStore.cs:1315-1402`, `StaleResultsByIdsQuery`) вважає період застарілим, якщо позначка новіша за `StartedAt` актуального прогону. Новий успішний прогін знімає її без DELETE: `StartedAt` прогону більший.
2. **Штатний перерахунок.** Намір `IntegrityRepair` в outbox → `CT.RequestAsync`. Ціль `doc{id}-p{p}-repair`, coalesced, `SkipIfFresh=false`, **ніколи `IncludeApproved`**. `WritableAsync` діє, як для всіх.
3. **Повторна перевірка** через 60 хв правилом з `@ProjectId` → `Fixed` або `NotFixed`.
4. **Звіт адміну «знайдено / виправлено / не виправлено»:**
   - колонки `RepairStatus`, `RepairJobId`, `RepairedAt` у `aud.ConsistencyIssue`;
   - екран `api/v1/consistency/*`;
   - подія в черзі сповіщень (`INotificationSender`; без транспорту лишається в черзі, як зараз).

**Запобіжники:**
- ≤ 200 ремонтів на проєкт за ніч;
- та сама пара (правило, документ, період) `NotFixed` дві ночі поспіль → лише звіт («повторюється»), без циклу ремонтів;
- архів, закритий поза вікном, затверджений → лише звіт.

| Інваріант | Дія | Чому |
|---|---|---|
| CALC_DUPLICATE_CURRENT_RESULT (документ) | позначка + перерахунок | Новий прогін пише рядки один раз, перемикання знімає старий. Якщо дубль сидить у перенесених затверджених результатах (`CarryOverResultsAsync`) → `NotFixed` → звіт: потрібен `IncludeApproved` — рішення людини. |
| …(calc-subject) | перерахунок суб'єкта (`CalcSubjectService.StartRunAsync`) | Прогін замінює весь період (`RunCalcSubjectHandler.cs:93-190`). Approved → 409 → лише звіт. |
| CALC_CURRENT_RUN_NOT_SUCCEEDED | позначка + перерахунок | Успішний прогін стає актуальним. Статус старого вручну не міняємо: це була б правка даних. |
| CALC_UNMARKED_INPUT_CHANGE | позначка + перерахунок | Саме позначка робить зміну видимою на чипі. Причина: предикат не бачить `aud.RowChange`. Окремий крок PR 6. |
| CALC_PERIOD_MIXED_RUNS | позначка + перерахунок | Новий прогін — один `RunId` на документо-період; перенесення копіює в нього ж. |
| CALC_ORPHAN_CURRENT_RESULT, причина `instance`/`row` | позначка + перерахунок | Новий прогін не має сиріт. |
| CALC_ORPHAN_CURRENT_RESULT, причина `document` | **лише звіт** | Документа немає: перерахувати нічого, а видалити рядки означало б правити дані. |
| CALC_DUPLICATE_SOURCE_ROW | **лише звіт** | Це ВХІД суб'єкта (рядки подій PI), не обчислене. Перерахунок дублів не прибирає, а видалення — правка даних. Причина в синхронізації подій, лагодиться кодом. |

## 5. Ціна (1000 користувачів)

- **Database-режим:** гарячий шлях PATCH без змін (outbox не задіяний).
- **Група A.** +1 INSERT (~0,3 КБ) у транзакції зміни, +1 UPDATE під час диспетчеризації. Події рідкісні: публікація, відкриття періоду, затвердження, матеріалізація.
- **Quartz:** +1 INSERT на кожен PATCH. Відповідь PATCH у Quartz віддає `RecalculationJobId=null`, бо id ще немає. Чип бере стан із `calc-status`.
- **Цикл диспетчера** у спокої — один індексований `TOP(50) READPAST` раз на 5 с. Він сталий щодо кількості документів (AC-P).
- **Розмір:** ≤ кількість подій за 7 днів × 0,3 КБ — одиниці–десятки МБ.
- **Ремонт** — звичайні задачі в лейні `recalc` під наявною стелею (`FanOutMaxConcurrency`, `MaxConcurrent`) у нічному вікні. Інтерактивне місце людини лишається вільним.

## 6. Тести

| AC | Тест | Червоне до фіксу |
|---|---|---|
| AC-1 | Фейковий планувальник кидає один раз після коміту (A1, A2, A7) → задача з'являється ≤ 2 хв (диспетчер на фейковому годиннику). Збій вставки outbox відкочує зміну (атомарність). | Так: зараз лише log. |
| AC-2 | Для кожного з 6 правил — порушення засіяне в SQL-фікстурі → прогін перевірки → `StaleMark` + задача `-repair` → після задачі рядок перевірки = 0, `RepairStatus=Fixed`. Для двох «лише звіт» — задачі немає, статус `ReportOnly`. Затверджений період → `ReportOnly`. | Так: зараз лише запис. |
| AC-U | Інший тригер (відкриття періоду, перенесення версії, PI-матеріалізація) і інший шаблон, створений у тесті. Обидва режими черги. | Так. |
| AC-P | Кількість запитів диспетчера за цикл при 10 і при 1000 документах — однакова. Копія: тривалість транзакцій A-тригерів до/після. | Замір. |
| AC-D | Після ремонту результати = повний перерахунок (контрольні суми 93/96/98), без дублів, 6 інваріантів = 0. | Замір. |

Також:
- сторож Architecture з §2;
- тест злиття (два однакові наміри → одна задача);
- тест «рівно один раз» у Database (убивство між позначкою і постановкою);
- таймінг-тести — 20/20.

## 7. Кроки PR (≤ 400 рядків, foundation першим; міграції послідовно, за токеном)

1. **Foundation.** EF-міграція `ops.RecalcOutbox` + `IRecalcOutbox.AddAsync` (вимагає ambient-транзакцію) + диспетчер (claim, backoff, прибирання, реєстрація в обох режимах) + тести. ~400.
2. **Група A1–A4.** Наміри `MigrationRecalc`, `OpenedPeriod`, `MethodologyPublished`, `SourceApproval`, перенесені в транзакції. AC-1. ~350.
3. **Група A5–A8.** Наміри в задачах після запису: `SourceChanged`, `EditAuto`, `Materialized`. Плюс сторож Architecture. AC-U. ~350.
4. **Група B.** `OutboxingScheduler` для Quartz + тест обох режимів. ~250.
5. **Ремонт.** EF-міграція №2: `calc.StaleMark`, колонки `aud.ConsistencyIssue`. Предикат застарілості читає позначки. `IntegrityRepairPlanner` + повторна перевірка + звіт адміну. AC-2. ~400.
6. **Причина `CALC_UNMARKED_INPUT_CHANGE`.** Предикат застарілості враховує `aud.RowChange`; індекс `(DocumentId, PeriodKey, ChangedAt)` — у міграції PR 5. ~150.
7. **Докази без PR:** AC-P, AC-D на копії.

**Головний ризик.** Предикат застарілості — гарячий запит чипа й шлюзу подання. Додаткові `EXISTS` по `calc.StaleMark` і `aud.RowChange` мусять лишитися на індексах. До/після міряти на копії 96 (Land, ~200 документів) у PR 5/6.
