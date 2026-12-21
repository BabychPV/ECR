# Механізм перерахунку на origin/main

**origin/main SHA:** `a062e6ee9e7c9516b5dffc6a07368912aebaa21f` (Merge #1421). Читано лише через `git show origin/main:<path>`, без збірки, тестів і БД.
Номери рядків — у файлах origin/main. «НП» — не перевірено. Шляхи — від `src/`.

Скорочення:
- `RJ` = `Ecr.Infrastructure/Jobs/RecalculationJob.cs`
- `CT` = `Ecr.Application/Calculations/CalculationTrigger.cs`
- `Q` = `Ecr.Infrastructure/Jobs/DbJobQueue.cs`
- `RS` = `Ecr.Application/Recalculation/RecalculationService.cs`
- `RCH` = `Ecr.Application/Calculations/RunCalculationHandler.cs`
- `FRJ` = `Ecr.Infrastructure/Jobs/FormulaRecalculationJob.cs`

---

## 0. Спільний механізм (діє в усіх сценаріях)

### 0.1 Два типи задач і два режими черги

**Задачі.**
- `IFormulaRecalculationJob` (`FRJ`) — лише формули шаблону після правки. Лейн `interactive` (`Jobs/JobLaneMap.cs:58-60`).
- `IRecalculationJob` (`RJ`) — формули, а потім методології. Лейн `recalc` (`JobLaneMap.cs:58-59`). Під час виконання `RJ` розкладає задачу проєкту (`DocumentId<=0`) на документні задачі (`RJ:335-347`).

**Режим черги** задає `Jobs:Queue:Mode`.
- У `appsettings.json` типово стоїть `Quartz` (`Ecr.Api/appsettings.json:83-85`). Значення, яке не вдалося розібрати, теж дає Quartz (`Jobs/DbBackgroundJobScheduler.cs:82-89`).
- Runbook називає `Database` + `Executor=Worker` типовим для Production (`docs/admin/operations-runbook.md:159,3168`).
- ⚠ Який режим діє на live — **НП**.
- Від режиму залежить багато:
  - ланцюжок кроків, продовження на місці, оренда й fencing є лише в Database (`IJobQueue.SupportsContinuation` = false за замовчуванням, `Application/Ports/IJobQueue.cs:157`; `Q:1470` = true);
  - злиття періодів каскаду: `MergesCascadePeriods` (`Ports/IBackgroundJobScheduler.cs`, рем. PERF-06);
  - пакетна постановка: `EnqueuesInBatch`.

**Способи постановки** (`Ports/IBackgroundJobScheduler.cs`):

| Метод | Поведінка |
|---|---|
| `EnqueueAsync` | Проста постановка. |
| `EnqueueExclusiveAsync(target)` | Витісняє незавершену задачу того самого типу й цілі: Running отримує `CancelRequestedAt` (`Q:795-798`, за звітом сабагента). |
| `EnqueueCoalescedAsync(target)` | Злиття з задачею, що чекає. У Database нова задача стає позаду Running. |
| `EnqueueCoalescedDelayedAsync` | Те саме з вікном відкладення (debounce). |
| `EnqueueCoalescedManyAsync` | Пакет за один виклик. |

Постановка в Database-черзі входить у транзакцію викликача (`EnlistsInCallerTransaction`). У Quartz задача ставиться після коміту (`PatchCellsHandler.cs:4270-4280`).

**Цілі черги** (ключі злиття):

| Ціль | Хто ставить |
|---|---|
| `doc{id}-p{period}` | Кнопка, `RecalculateDocumentHandler.TargetOf`. |
| `…-y{year}` | Кнопка документа річної розкладки (`RecalculateDocumentHandler.cs:378-380`). |
| `…-auto` | Системний або автоперерахунок, `CT:608-611`. |
| `…-auto-s{sheet}` | Те саме для одного аркуша, `CT` 272. |
| `…-dependents` | Залежні, `CT:596-599`. |
| `…-dependents-approved` | Залежні разом із затвердженими, `CT:581-590`. |
| `doc{id}-y{year}-dependents` | Каскад, `CT:560-563`. |
| `doc{id}-y{year}-nightly` | Нічний розклад, `Jobs/RecalculationJob.Nightly.cs:102-103`. |
| `project{id}-migrate-recalc` | Перенесення версії, `Documents/VersionMigration/MigrationRecalculation.cs:41-70`. |

### 0.2 Черга в БД: claim, оренда, межі, справедливість

- **Claim Queued.** Один `UPDATE … TOP(1)` з `READPAST, UPDLOCK` (`Q:125-149`).
  - Задача не береться, поки на ту саму `TargetKey` є Running (`Q:133-135`).
  - Порядок — FIFO за `AvailableAt, EnqueueSeq, JobId` (`Q:136`).
- **Виключення документа.** Задачу документа, який уже рахує Running у лейнах `recalc` або `interactive`, claim не бере (`DocumentExclusion`, `Q:197-202`).
- **Пріоритет правки.** Лейн `recalc` поступається документу, на який чекає задача формул (`EditFirstExclusion`, `Q:209-214`).
- **Спершу ручні.** Перший прохід бере ручні задачі (`ManualFilter`, `Q:163-167`). Окремо бере автоперерахунок після правки (`AfterEditFilter`, `Q:173-177`, лише з `InteractiveReserved`).
- **Черга людей.** Ранг за кількістю активних задач тієї самої людини (`FairRankSql`/`FairPickSql`, `Q:275-314`; `FairPerUser=5`, `FairCandidates=5`).
- **Межі.**
  - Діти нічного розкладу — `FanOutMaxConcurrency`.
  - Системні `-dependents` під цією самою межею, поки діє розклад.
  - Глобальна стеля важких задач `Jobs:Recalculation:MaxConcurrent` (типово 5, `QuartzJobTypeLimiter.cs:78-81`): останнє місце лишається людині.
  - Усе це рахується під applock `ecr:jobqueue:recalc-fanout-cap` (`Q:230-271`).
- **Оренда.**
  - `DefaultLease` = 2 хв, `MaxReclaims` = 3 (`Ports/IJobQueue.cs:378-381`).
  - Протерміновану Running забирає `ReclaimSqlFor` з `ReclaimCount+1` (`Q:89-115`).
  - Воркер подовжує оренду; запит скасування приходить через `RenewAsync` (`JobWorker.cs:993-1008`).
- **Місця воркера.**
  - `Jobs:Api:MaxConcurrency` = 4.
  - Окремий резерв для `interactive` — `Jobs:Interactive:ReservedConcurrency` = 1.
  - Excel має власний цикл (`Infrastructure/DependencyInjection.cs:556-579`; `JobWorker.cs:29-77,222-228`).
- **Результат задачі** (`JobWorker.cs:779-900`):

  | Виняток / стан | Що робить воркер |
  |---|---|
  | `JobContinuedException` | Продовження (`ContinueAsync`). |
  | `JobDeferredException` | Повертає в чергу без спроби. Стеля `MaxDeferral` (`Jobs:Recalculation:MaxDeferralMinutes`=30), після неї `Failed`. |
  | Скасування | `AcknowledgeCancelAsync`; зупинка хоста — `ReleaseAsync`. |
  | Втрачена оренда | Нічого не фіксує. |

### 0.3 Прогін `RecalculationJob` (одна задача або один крок ланцюжка)

1. **Видалений документ** — завершення без прогону (`RJ:310-314`).
2. **`SkipIfFresh`.** Автоперерахунок нічого не робить, якщо актуальний прогін новіший за останню зміну входів (`RJ:319-324`).
3. **Лок документа** (`RecalculationDocumentLock`, сесійний applock): `RJ:383-385`. Потім задача:
   - скасовує покриті «залежні» (`CancelCoveredDependentsAsync`, `RJ:398`);
   - паркує задачі, що чекають і чию роботу виконає цей прогін (`ParkCoveredAsync`, `RJ:403-406`, PSS-06);
   - чекає записувачів довідників (`AwaitRegistryWritersAsync`, `RJ:431`).
4. **Межа входів.** До першого читання записуються `InputsCellChangeWatermark` і `SourceStateJson` (`RJ:561-565`).
5. **Гейт стану періоду на шляху запису** — `RefusedPeriodsAsync` (`RJ:610`; визначення `RJ:3979`).
   - Відмовляє архіву (`EnsureNotArchivedAsync`, `RJ:3894`).
   - Відмовляє закритому періоду поза вікном проєкту.
   - Не відкритий місяць не дає прогону методологій (`RJ:612-627`).
6. **Скоуп періодів.**
   - `ScopePeriodsAsync`, береться з екземплярів таблиць (`RJ:663`, `RJ:2963`).
   - У ланцюжку план дає `PlanChainAsync`: лише змінені місяці + місяць на екрані, або всі при `ForceFull` (`RJ:668-673`).
   - Крок рахує лише перший період плану (`RJ:684-707`).
7. **Затверджені аркуші пропускаються** (`ApprovedSheetsAsync`, `RJ:717-719`). Виняток — `IncludeApproved`. Подані аркуші рахуються (B79, `RJ:714`).
8. **Порядок усередині документа.**
   - Прив'язки методологій і граф будуються до формул (`BindingsAsync`, `RJ:737`).
   - Цикл між методологіями відмовляє до будь-якого запису (`EnsureSchedulableAsync`, `RJ:749-755`; коментар `RJ:732-736`).
   - **Крок 1 — формули** (`FormulasAsync`, `RJ:758-760`).
   - **Крок 2 — методології** (`orchestrator.RunAsync` для кожного періоду, `RJ:861-953`), один `CalculationRun` на період (`RJ:512-536`).
9. **Запис.**
   - **Формули пишуться НА МІСЦІ** у `doc.CellValue`. Транзакція `uow.ExecuteInTransactionAsync` одна на документо-період: значення + аудит `aud.CellChange` + стан помилок (`RS:1265`, `RS:1395-1410`). Затверджені й (без прапора) подані аркуші відсіює `EnterSheetsAsync` (`RS:1753-1800`).
   - **Методології пишуться в НОВИЙ прогін** (`calc.CalculationResult` під новим `RunId`). Видимими стають лише при перемиканні: `RunCalculationHandler.CompleteAsync`, одна транзакція (`RCH:289-330`). У ній:
     - `beforeSwitch` — повторна перевірка стану аркушів і періоду, `GuardCompletionAsync` `RJ:3491`;
     - перенесення результатів непорахованих аркушів (`CarryOverResultsAsync`);
     - `SwitchCurrentRunAsync`;
     - заміна проблем (`issues.ReplaceAsync`) і статусів рядків (`RCH:392-470`).
   - У Database перемикання йде в одній транзакції з `queue.FenceAsync`; втрачена оренда відкочує все (`RCH:316-327`).
   - Старі прогони прибираються після лока документа (`purgeAfterLock`, `RJ:374-385`), решту доїдає `SupersededResultsSweepJob`.
10. **Що бачить читач посеред прогону.**
    - Нові формульні комірки — одразу після коміту транзакції документо-періоду.
    - Результати методологій — старі, до перемикання.
    - У ланцюжку місяці стають актуальними по одному (`RJ:365-369`).
11. **Після перемикання.**
    - `CellChangeWatermark` (`RJ:1086-1096`).
    - Закриття запаркованих (`RJ:1101-1104`).
    - Розширення плану пізнішими читачами, лише якщо числа змінились (S1, `RJ:1106-1113`).
    - Проходи читачів інших періодів (`RJ:1123-1148`).
    - Журнал аркушів і позначка «перераховано після подання» (`RJ:1153`).
    - Хук завершення для документів-споживачів (`completionHook.OnSucceededAsync`, `RJ:1389-1410`).
    - Тиха повторна перевірка (`revalidation`, `RJ:1414-1417`).
12. **PR5 (#1366): продовження на місці.**
    - Лише Database + `StepBudgetMs>0` (`RJ:242-276`).
    - Наступний крок виконується в тому самому процесі й з тим самим claim, поки не мине `StepBudgetMs` (30000, `appsettings.json:96-107`) і поки `TryContinueInPlaceAsync` дозволяє.
    - Цикл перериває (`Q:1556-1630`):
      - запит скасування;
      - нова задача на ту саму ціль;
      - правка комірки документа, що чекає;
      - запаркована задача на зроблений період;
      - **справедливість**: інша задача лейна чекає ≥ `YieldToQueuedAfterMs` (=1 мс). Тоді ланцюжок віддає своє місце у FIFO (`AvailableAt=now`).
    - Інакше `JobContinuedException` → `ContinueAsync`: рядок знову Queued, слот і лок вільні (`RJ:1419-1449`; `JobWorker.cs:797-850`).
    - У Quartz увесь рік — одна задача без кроків (`RJ:365-372`).
13. **Скасування.**
    - Визначається за станом токена (`RJ:1222-1235`).
    - Незавершені прогони стають `Failed` з ключем `jobs.calculationRunCancelled` (`CloseCancelledRunsAsync`, `RJ:128-175`).
    - Уже перемкнуті періоди лишаються актуальними.
    - **Записані формули НЕ відкочуються** (вони закомічені на кроці 9).
    - Позначки поданих скидаються (`FlushSubmittedMarksAsync`).
14. **Збій** (`RJ:1236-1371`).
    - Незавершені прогони стають `Failed` з безпечним текстом.
    - Подія «аркуш подається» або lock-timeout 1222 → `JobDeferredException`.
    - SQL-таймаут (-2) або дедлок (1205) → відкладення (`SqlStallClassifier`).
    - Провал кроку каскаду ставить решту плану новою задачею (`JobFailureFollowUp`).
    - Решта → `JobRetryPolicy` (НП: точні спроби, за коментарем 30/60/120 с).

---

## 1. Правка комірки (PATCH) і вставка

- **Тригер.** `PatchCellsHandler` (PATCH комірок; через нього йдуть також Excel-імпорт, інтеграційний патчер, розбиття пермітів). Вставка — той самий PATCH пакетом.
  - HSE401: синхронний попередній перегляд рядково-локальних формул, ≤ 20 рядків (`Recalculation/RowLocalPreview.cs:18-26`, `PatchCellsHandler.cs:59,868`).
- **Задача 1 — формули.** `IFormulaRecalculationJob`, `EnqueueCoalescedAsync`. Ціль `FormulaRecalculationTarget.Of(doc, period, editor)` (`PatchCellsHandler.cs:4311-4336`).
  - Пакет вставки ставиться одним `EnqueueCoalescedManyAsync`, якщо автор один (`:426-454`).
  - Масив комірок дописується в задачу, що чекає (O1). `jobId` віддається клієнтові (`PatchCellsResponse.RecalculationJobId`).
- **Скоуп формул.**
  - Насіння = змінені комірки (dirty-set), лише залежні формули (`RS:264-303`).
  - Міжперіодні читачі (`[Period:-k]`) дописуються в той самий прохід (`FRJ:324-348`, `CrossPeriodFanOut`, `MaxHops=24`).
  - Лок документа: `RecalculationDocumentLock.AcquireAsync` (`FRJ:154-155`). Зайнятий → відкладення.
- **Задача 2 — методології після правки.** `EditAutoRecalculation.OnEditedAsync` (`FRJ:437-458`).
  - Викликає `CT.RequestAfterEditAsync`: ціль `-auto`, `EnqueueCoalescedDelayedAsync` з `EditDebounce`=1,5 с, `SkipIfFresh=true`, `RecalculateSubmitted=true` (`CT:277-324`).
  - Лише документ з активною прив'язкою методології (`Jobs/EditAutoRecalculation.cs:~100-140`).
  - Правка не-місячної колонки якоря річної розкладки будить місяці-читачі (`WithReaderMonthsAsync`).
  - Аварійний вимикач — `Calculations:AutoRecalcAfterEdit:Enabled`.
- **Документ-джерело (B179).** `completionHook.OnCellsEditedAsync` (`FRJ:414-430`) спершу ставить власний `-auto` джерела. Споживачі ставляться вже після його успіху (`Jobs/SourceDocumentChangeHook.cs:189-196`).
- **Пропуски.**
  - `WritableAsync` (`CT:301-350`) не ставить задачу в таких випадках:
    - період невідомий або `Scheduled`;
    - закритий поза вікном проєкту;
    - проєкт в архіві;
    - затверджено кожен аркуш і кожну копію.
  - У задачі затверджені аркуші не пишуться.
  - Закритий місяць, у який людина записала, — лише аркуші правки (`RequestAfterEditInPeriodAsync`, `EditAutoRecalculation.cs:372-378`).
- **Збій формул.** Ранні періоди вже закомічені. Читачі, яких ще не опрацьовано, ставляться окремою постановкою, далі виняток (`FRJ:352-384`).
- **Користувач бачить** чип «у черзі / рахується / актуально». Опитування раз на 1 с, поки є задача (`Ecr.Web/src/features/documents/calcStatus/useDocumentCalcStatus.ts:7-78`).

## 2. Додавання й видалення рядка

- **Тригер:** `CreateRowHandler.cs:52-226` і `DeleteRowHandler.cs:155-190`. Обидва повертають `RecalculationJobId` (`CreateRowHandler.cs:684`, `DeleteRowHandler.cs:17`).
- **Задача:** `IFormulaRecalculationJob`, `EnqueueCoalescedAsync`, та сама ціль, що в PATCH (`SheetNameRecalculation.cs:68-87`; `DeleteRowHandler.cs:613-626`). У Database ставиться в транзакції рядка останнім оператором (`CreateRowHandler.cs:200-216`, `DeleteRowHandler.cs:176-189`).
- **Скоуп.**
  - Створення: насіння — колонки з SHEETNAME або з типовим значенням. Без них задачі немає, `jobId` = null (`CreateRowHandler.cs:160-173,202,210`).
  - Видалення: усі колонки видаленого рядка + дзеркальні рядки Q-17. Насіння проходить через `ClosedPeriodEditSeeds.Cells` (`DeleteRowHandler.cs:509-559,622`).
  - Методології далі запускаються ланцюжком сценарію 1 (`EditAutoRecalculation`, бо прохід має насіння).
- **Пропуски.**
  - Видалення заборонене для Approved-документа (`DeleteRowHandler.cs:322`).
  - Дзеркальні місяці Submitted/Approved/Closed → 409 `ECR-ROW-0409` (`:369-403`).
  - Внутрішні правила `createDecision` при створенні — **НП**.
- **Збій постановки.** У Database відкочує рядок. У Quartz рядок лишається без задачі (висновок з коду, **НП** тестом).

## 3. Ручне «Перерахувати» (документ і один період)

- **Тригер:** `RecalculateDocumentHandler.RequestAsync` (маршрут контролера документів; **НП** точний рядок). Перевірки:
  - права документа;
  - архів → 4221 (`RecalculateDocumentHandler.cs:219-225`);
  - стан періоду й вікно проєкту → 4221 поза вікном (`:229-319`);
  - «затверджено все» → відповідь без задачі, з переліком пропущених аркушів (`:226-336`).
  - Квота: `DocumentRecalculateQuota` — 6 на хвилину на документ, 30 на хвилину на користувача (`appsettings.json:56-57`; **НП** точна семантика).
- **Payload.**
  - Звичайний документ: `{DocumentId, PeriodKey}`, ціль `doc{id}-p{p}` або `…-s{sheet}` (`:378-389`).
  - Річна розкладка: `{Year, PeriodKey=null, SkipUnchanged=!full, ForceFull=full, ScreenPeriods=[p]}`, ціль `…-y{year}` (`:366-381`).
- **Витіснення.**
  - Лише з правом `Calculation.Recalculate` (`PreemptPermission`) → `EnqueueExclusiveAsync`. Інакше `EnqueueCoalescedAsync` (`:382-423`).
  - Рік річного документа витісняє лише «Повний перерахунок». Звичайне натискання зливається з ланцюжком, і той перевіряє зроблені місяці (PERF-02, `:409-411`).
  - Після постановки знімається `-auto`, що ще чекає, для покритих місяців (`:425-440`).
- **Один аркуш** (`SheetDefId`): відхиляється, лише якщо затверджено сам аркуш. Результати інших аркушів переносяться (`CarryOver`, `RJ:855-859,900-920`).
- **Проєкт або рік із вкладки Periods:** `RunCalculationHandler.RequestAsync` (`RCH:88-140+`).
  - Права в проєкті, архів, вікно.
  - Payload з `DocumentId=0`, задача розходиться по документах (`RJ:336-347`, `FanOutAsync`).
- **Скоуп, запис, пропуски, скасування** — §0.3.
- **Користувач бачить:** 202 + `jobId`; чип «Recalculating · {month} ({done} of {total})» (`ChainProgress`, `RJ:487-492`); підсумок «пропущено незмінні» (`RJ:1203-1216`); журнал аркушів (`RJ:1191-1220`).

## 4. Збір PI / джерел і синхронізація

- **Збір.**
  - Ручний: `IntegrationHandlers.cs:91`. За розкладом: `CollectionScheduleApplier.cs:40`.
  - `CollectionJob` після читання ставить `IMaterializeCollectedDataJob` на кожну трійку (документ, екземпляр, період). Постановка — `EnqueueAsync` без злиття, ≤ 200 цілей (`CollectionJob.cs:254,558-616`; `MaterializationTargets.cs:643-669`).
- **Матеріалізація.**
  - Пише через `IntegrationCellPatcher` → той самий `PatchCellsHandler` (`IntegrationCellPatcher.cs:28,59,113`). Звідти задачі формул; точний рядок постановки — **НП**.
  - Пропускає:
    - `Scheduled` період (`MaterializeCollectedDataJob.cs:285-291`);
    - закритий або архівний період (`:153-190,312-321`);
    - ручну правку людини (`ConflictKeptManual`);
    - поданий або затверджений аркуш (`:584-585`).
  - Після запису, якщо `written.Applied > 0`: `recalculation.RequestAsync(doc, period)` → `CT.RequestAsync`, ціль `-auto`, coalesced (`:460`; `CT:65-73`). Пакетно: `RequestManyAsync` (`MaterializeCollectedDataJob.CellBindings.cs:775`).
- **Події PI.** `SourceEventSyncJob` викликає `RequestAsync` для кожного зачепленого періоду в `finally`, тобто й після часткового збою (`SourceEventSyncJob.cs:1070-1086,1875-1890`). Видалення подій — у транзакції видалення (`:1417-1424`).
- **Часовий пояс (#1406).** `Time Zone=UTC` у рядку з'єднання PiSql (`PiSqlClientClock.cs:20-21,50-53`). Поведінка CollectionRunner PiAf — **НП**.
- **Calc-subjects (окремий домен, не формули документа).**
  - `POST api/v1/calc-subjects/{id}/periods/{periodKey}/run` (`CalcSubjectsController.cs:158-166`) → `CalcSubjectService.StartRunAsync`:
    - Approved-період → 409;
    - перевіряються проєкт і вікно власника;
    - `EnqueueCoalescedAsync` з ціллю `TargetKey(subject, period)`;
    - потокова задача йде в лейн `recalc`; лейн простої задачі — **НП**.
  - Прогін замінює весь період одним результатом (`RunCalcSubjectHandler.cs:93-190`).
  - `POST {id}/sync` → `ICalcSubjectSyncJob`. Повертає активну задачу або ставить coalesced (`CalcSubjectStreamService.cs:150-167`). Брудні періоди ставляться прогонами (`CalcSubjectSyncHandler.cs:1255-1295`).
  - `CalcSubjectCompositionJob` раз на 10 хв (`RecurringScheduleService.cs:420`) перезапускає лише відкриті, уже раніше пораховані періоди зі зміненим штампом входів. Пропускає Approved, закрите вікно й неприраховане (`CalcSubjectCompositionSweep.cs:19-31,196-210`).
  - Тригера формул документа з calc-subjects немає (grep без збігів).

## 5. Публікація методології / нова версія

- **Тригер.** `POST api/v1/methodologies/{id}/versions/{vid}/publish` (`MethodologiesController.cs:574-583`, право `Calculation.Publish`) → `PublishMethodologyHandler`. Після коміту: `QueueRangeRecalculationAsync` (`PublishMethodologyHandler.cs:123-126,228,1938-1941`) → `MethodologyPublishRecalculation.EnqueueAsync`.
- **Скоуп.**
  - Діапазон дії версії: від `EffectiveFrom` до наступної опублікованої (`MethodologyPublishRecalculation.cs:45-62`).
  - Пари (документ, період) прив'язаних таблиць, де `VersionOn(PeriodEnd)==version` (`:77,107`).
- **#1420 (є в main).** Лише періоди, де в документа або в усього проєкту вже є прогін — **будь-якого статусу** (`Persistence/CalculationBindingStore.cs:545-548`).
- **#1367.** Не `RequestManyAsync`. Групування (документ, рік) за зростанням Id → одна `CT.RequestSourceCascadeAsync(doc, year, periods, SourceHop=1)` на групу (`MethodologyPublishRecalculation.cs:108-122`).
  - Ціль `doc{id}-y{year}-dependents`, `EnqueueCoalescedDelayedAsync`, `CascadeDebounce`=10 с (`CT:474-550,575`).
  - Злиття з каскадами джерел і довідників.
  - Черга без об'єднання періодів (Quartz) → поперіодно `-dependents` (`CT:476-494`).
- **Пропуски:** `WritableAsync` (див. сценарій 1). Періоди, що вже чекають у `-dependents-approved`, ідуть як `CascadeSeeds`.
- **Збій:** постановка не кидає виняток. Збій одного документа лише логується (`MethodologyPublishRecalculation.cs:115-150`).
- **Користувач бачить:** лише diff публікації. Кількість поставлених задач відкидається (`PublishMethodologyHandler.cs:126,228`).

## 6. Зміна шаблону

- **Публікація версії шаблону** не ставить перерахунку документів. Лише `IReportViewsJob` (`PublishTemplateVersionHandler.cs:113-130`).
- `FormulaDefHandlers`, `RowDefHandlers`, `TableRelationHandlers` перерахунку не ставлять (grep). Дотримання `OnSourceChange` (Recalc/Warn/Block, `TableRelationHandlers.cs:384`) — **НП**.
- **Перенесення документів на нову версію** (`MigrateDocumentVersionHandler`, `IMigrateDocumentVersionJob`, лейн `default`).
  - Після коміту ставить `MigrationRecalculation.EnqueueAsync`: `EnqueueCoalescedAsync<IRecalculationJob>`, ціль `project{id}-migrate-recalc`, payload на проєкт (`MigrationRecalculation.cs:41-80`; `MigrateDocumentVersionHandler.cs:1296-1303`).
  - Умова: є зміни формул, або перехід року, або звільнені перекриття (`:1166-1181`).
  - Не витісняє. Збій лише логується.
  - Закриті й подані періоди фільтрує задача; їхні нові колонки лишаються порожні (коментар `MigrationRecalculation.cs:14-17`).

## 7. Зміна довідника / залежні документи

- **Вручну.** `POST registries/{code}/recalculate-impacted` (`RegistryImpactController.cs:43`) → `RecalculateImpactedHandler` (право `Calculation.Recalculate` у проєкті).
  - Одна coalesced-задача `IRegistryImpactRecalculationJob` (`RecalculateImpactedHandler.cs:97-161`).
- **Автоматичної постановки на звичайну правку рядка довідника не знайдено.** Постановники `IRegistryImpactRecalculationJob`:
  - `GasCompositionService.cs:1059` — склад газу, по роках, лише роки з відкритими залежними;
  - `DocumentSourceHandlers.cs:97,253`;
  - `SourceDocumentChangeHook.cs:259`;
  - `SourceApprovalChangeTrigger.cs:236`.
- **Задача** (`Jobs/RegistryImpactRecalculationJob.cs`).
  - Споживачі з графа залежностей: ребро Month / Year / All (`:70-73,200-257`).
  - Каскад: `RequestSourceCascadeAsync` на (документ, рік), hop+1 (`:115-137`).
  - Решта: `RequestDependentsAsync` поперіодно. З `IncludeApproved` додається `ApprovedRecalculationOverride` (`:140-169`).
  - Частковий збій: прогрес «поставлено / пропущено / збій», потім throw (`:171-197`).
- **Межі.**
  - `MaxHops=8` (`Ports/IRegistryImpactRecalculationJob.cs:76`; `RegistryImpactRecalculationJob.cs:218`; `SourceDocumentChangeHook.cs:165`).
  - Споживач у тій самій компоненті циклу, що й джерело, пропускається.
- **Знімок довідників.** `CalculationRun.RegistryAsOfUtc` (`Domain/Entities/Calculations/CalculationRun.cs:52,122`). Оркестратор відмовляє знімку іншого моменту (`Ecr.Calculations/CalculationOrchestrator.cs:120-124`).
- **Хук джерела** після успішного прогону документа-джерела: по одній coalesced-задачі на зв'язок × рік × місяць × проєкт. При `ApprovedOnly` — нічого (`SourceDocumentChangeHook.cs:79-93,259-274`).
- **Затвердження джерела.** `SourceApprovalChangeTrigger` (Approve, Reopen із затвердженого, видалення) ставить залежних лише для зв'язків `ApprovedOnly` з `RecalculateDependents` (`:44-95,187-205`).
- **Запасні шляхи.**
  - `ApprovedDependentsFallback`: якщо `-dependents-approved` провалилась чи скасована → повертає звичайну `-dependents` (`:13-39`).
  - `RecalculateApprovedDependentsHandler` — право `Calculation.RecalculateApprovedDependents` (`:65-97`).
- **Land читає HSE400 лише затвердженим** — це **дані, а не жорстке правило**. `Hse400DocumentReader.cs:59-67` читає `approvedOnly:true` лише за `cfg.Template.SourceState=ApprovedOnly`. Ремарка `:23-24`: рішення 16.11 вимкнуло ApprovedOnly, тобто читається поточний документ. `SourceDocumentLookups.cs` і `SourceDocumentForms.cs` фільтра затвердження не мають. Live-значення — **НП**.

## 8. Нічні задачі

- **Нічний перерахунок.**
  - Cron `0 30 0 * * ?` на кожен Active-проєкт (`Ecr.Api/Startup/NightlyRecalculationScheduling.cs:65,100-171`). Ключі `Jobs:NightlyRecalculation:Enabled`/`SkipUnchanged` (типово true).
  - Наздоганяння пропущених: `RecurringScheduleService.cs:572`.
  - `NightlyFanOutAsync` (`RecalculationJob.Nightly.cs:199-340`):
    - роки — `NightlyYears`, поточний і попередній у пільговому строку (`:126-142`);
    - дитина — документ × рік, `IncludeApproved=false`, ціль `doc{id}-y{year}-nightly`, coalesced (`:256-301`);
    - запис `MaintenanceRun("nightly-recalculation")`.
  - Рішення по документу (`:359-478`):

    | Умова | Рішення |
    |---|---|
    | Архів | Пропустити. |
    | Немає відкритих періодів | Пропустити. |
    | Немає базового прогону | Рахувати. |
    | Базовий прогін старший за 7 днів | Рахувати. |
    | Понад 64 версії шаблону | Рахувати. |
    | Джерела змінились або їх понад 500 | Рахувати. |
    | `NightlyInputChangeQuery` бачить зміну | Рахувати. |
    | Інакше | Unchanged. |
    | Помилка рішення | Рахувати. |

  - Межа дітей і порядок — §0.2. Між документами порядок за Id, без графа (**НП** далі).
- **Перевірка цілісності** (`ConsistencyCheckJob`, #1417/#1418).
  - Щодня, `Jobs:Schedules:ConsistencyCheck`, типово 02:15 (`Health/JobWindows/JobWindow.cs:189,201`).
  - Правила: ORPHANED_CELL, BROKEN_FK, ARCHIVE_CHECKSUM, UNBOUND_CALCULATED_COLUMN, UNSOURCED_FORMULA_COLUMN, NON_CURRENT_RUN_ROWS, STALE_APPROVED_DEPENDENT, R1–R5, R7, R8 (`ConsistencyCheckJob.cs:45-66,239-283`).
  - Шість інваріантів (`DataIntegrityInvariantChecks.cs:32-50`, пільга 30 хв):
    - CALC_DUPLICATE_CURRENT_RESULT
    - CALC_CURRENT_RUN_NOT_SUCCEEDED
    - CALC_UNMARKED_INPUT_CHANGE
    - CALC_PERIOD_MIXED_RUNS
    - CALC_ORPHAN_CURRENT_RESULT
    - CALC_DUPLICATE_SOURCE_ROW
  - **Лише звітує.** SQL тільки SELECT (`Persistence/Sql/integrity/data-integrity-invariants.sql:4-16`). Єдина «правка» — перескан `IsOrphaned` (`:302-308`).
  - Знахідки → `aud.ConsistencyIssue` (`:309-348`). UI: `api/v1/consistency/*` (`ConsistencyController.cs:23-107`).
  - #1414 — це фікс G2 (замок документа при видаленні та в `CalculationResultStore`), а не перевірка.
- **Прибирання й наздоганяння.**
  - `SupersededResultsSweepJob` — вікно 02:15–05:00 (`JobWindow.cs:200`).
  - `DocumentRecalcMarkSweeper` — щохвилини. Позначка старша за 2 хв із вільним локом → `RequestAfterEditAsync` (`DocumentRecalcMarkSweeper.cs:32-38,93`).
  - `AbandonedWorkSweeper` — щохвилини: зависла JobProgress понад 5 хв, CalculationRun (`RecurringScheduleService.cs:118-121,225-260`).
  - `PeriodStateJob` і `CalcSubjectCompositionJob` — кожні 10 хв (`:414-420`).

## 9. Робочий процес і блокування під час перерахунку

- **Подання** (`Workflow/SubmitSheetHandler.cs`, усе в транзакції `:242`):
  1. `SourceCascadePendingCheck` (`:333`) → `ECR-SUB-4221`:
     - `sourceCascadePending` — живий каскад джерела;
     - `ownRecalculationPending` — власна Queued/Running задача перерахунку чи формул, що тримає рік (`SourceCascadePendingCheck.cs:18-26,50-75`; `Jobs/SourceCascadePendingGate.cs:86-97,203-250`).
  2. `staleMethodologyResults` (`SubmitBlockChecks.cs:25,102-149`).
  3. **Синхронний** перерахунок формул аркуша під винятковим локом аркуша (`RecalculateSheetForSubmitAsync`, `:449`). Помилки формул → `validationBlocked`/`formulaErrors`.
  - Код помилки: `ErrorCodes.cs:610-627`.
- **Застарілість** рахується порівнянням, а не таблицею позначок. `MAX(aud.CellChange.ChangedAt)` після `StartedAt` актуального прогону, без Origin `Recalculation/CalcError*`, плюс зміни довідників для всього документа (`Persistence/MethodologyStore.cs:1315-1402`; `IMethodologyStore.cs:687`).
  - Вердикт Stale/NoRun/Fresh і причина блокування (архів / не відкрито / закрито / затверджено) — `Documents/Issues/SheetMonthState.cs:64-117`, `DocumentStaleMonths.cs:64-82`.
- **Затвердження** (`ApproveSheetHandler.cs`).
  - Перевірки: місяць джерела затверджено (`:393`), шлюз каскаду (`:399`).
  - Якщо хеш змінився — оновлення знімка, тобто синхронний перерахунок формул аркуша (`ApprovalSnapshotRefresh.cs:189-210`).
  - Помилки формул → `formulaErrorsApprove` (`:435-441`).
  - Власного перерахунку не ставить. Після коміту — `SourceApprovalChangeTrigger` (`:266-273`).
- **Повернення в роботу** (`ReopenDocumentHandler.cs`): власного перерахунку немає. Матеріалізація (`:287-296`) і тригер джерела, якщо аркуш був затверджений (`:301-308`).
- **Подання посеред прогону.**
  - Формули вже записані. Подані аркуші перераховуються з позначкою «після подання».
  - Перемикання прогону бере шлюз аркушів у `GuardCompletionAsync` (`RJ:3491-3586`).
  - «Аркуш подається» (`ECR-DOC-4091`) → до 6 повторів по 5 с (`RJ:1023-1080,190-196`), далі відкладення (`RJ:1315-1318`).
  - Аркуш, що став Approved, або закритий період посеред прогону → `ECR-CALC-0409 recalcStateChanged`. Прогін `Failed`, попередній лишається актуальним (`RJ:3549,3580-3582,3873`).

## 10. Перехід року

- **Rollover існує**: `ProjectRolloverController.cs:20,34` (GET/POST `/{id}/rollover`).
  - Створює проєкт наступного року як ЧЕРНЕТКУ (`ProjectSuccessorFactory.cs:64-66`). Перерахунку не викликає (grep). Що копіюється — **НП**.
- **Активація чернетки** (`ActivateProjectHandler`, `ProjectQueryHandlers.cs:914+`). Без перерахунку відкритих періодів (D-575). Що робить:
  - стани періодів;
  - матеріалізацію;
  - реєстрацію нічного перерахунку (`:926-928`);
  - синхронізацію потоків.
- **Відкриття періоду.** `PeriodStateJob` (10 хв) при переході Scheduled → Open/Grace після коміту викликає `OpenedPeriodRecalculation.RequestAsync` (`PeriodStateJob.cs:476-479,607-610`).
  - Це `CT.RequestManyAsync` на всі документи з екземплярами в періоді, ціль `-auto` (`Jobs/OpenedPeriodRecalculation.cs:28-67`). Збій лише логується.
  - Той самий порт: зміна вікна проєкту (`ProjectWindowHandlers.cs:312,364,379-382`) і політики періодів (`ProjectQueryHandlers.cs:310,443-489`).
- Перехід року в перенесенні версії (`planned.YearTransition`) — завжди перерахунок (сценарій 6).

## 11. Інше

| Тригер | Що відбувається |
|---|---|
| Excel-імпорт | Великий імпорт → `EnqueueAsync<IExcelImportJob>`, інакше одразу. Обидва шляхи йдуть через `PatchCellsHandler` → сценарій 1 (`ExcelExchangeHandlers.cs:335-358`; `ExcelImportJob.cs:55-96`). |
| Шапка документа | `PatchDocumentHeaderHandler`: повний `IRecalculationJob` на кожен період проєкту. Exclusive за правом, інакше coalesced. Пропускає Scheduled і заборонені політикою (`DocumentHeaderHandlers.cs:362,821-855`). |
| Копії аркушів | Додавання, перейменування, видалення копії → `SheetNameRecalculation.EnqueueAsync` (`IRecalculationJob`, ціль `TargetOf`, з `SheetDefId`) на періоди з екземплярами (`DocumentSheetCopyHandler.cs:272-367`). |
| Нові екземпляри таблиць | Те саме при відкритті з SHEETNAME (`GetDocumentTablesHandler.cs:103-116`). |
| Прив'язка пермітів | `IFormulaRecalculationJob` на змінені комірки (`RefreshPermitBindingHandler.cs:178-185,316-330`). Розбиття — через PATCH (`SaveCellSplitsHandler.cs:135-143`). |
| Склад газу | `IRegistryImpactRecalculationJob` по роках + sweep calc-subjects (`GasCompositionService.cs:988-1075`). |
| Відновлення / розархівування, purge проєкту | Постановок перерахунку не знайдено (grep; файли повністю не читалися — **НП**). |
| Позначки без прогону | `DocumentRecalcMark` (`DocumentRecalcMarks.cs`): ставить прогін під локом і прибирає за ревізією. Підбирає sweeper (сценарій 8). Це відновлення після втрати процесу, а не джерело застарілості. |

---

## Гарантії цілісності, що реально діють у коді

1. **Атомарне перемикання прогону.**
   - Перенесення результатів, `SwitchCurrentRunAsync`, проблеми й статуси рядків — одна транзакція (`RCH:289-330,392-470`).
   - Повторна перевірка стану аркушів і періоду — першою в ній (`RJ:1035-1066`).
   - У Database — fencing оренди (`RCH:316-327`).
2. **Формули + аудит одним комітом** на документо-період (`RS:1250-1265`).
3. **Два прогони одного документа не йдуть паралельно.**
   - Лок документа в обох задачах (`RJ:383`, `FRJ:154`).
   - У Database також виключення на claim (`Q:197-214`) і одна Running на ціль (`Q:133-135`).
4. **Затверджене не переписується.** Без явного `IncludeApproved` — ні формули (`RS:1785-1789`), ні методології (`RJ:717-719`, перенесення).
5. **Гейт стану на шляху запису** для всіх маршрутів: архів, закритий поза вікном, не відкритий (`RJ:590-610,3894,3979`).
6. **Порядок формули → методології** всередині документо-періоду (`RJ:737-953`). Цикл методологій відмовляє до запису (`RJ:749-755`).
7. **Скасований чи провалений прогін не стає актуальним** (`RJ:1222-1300`).
8. **Подання й затвердження** блокуються застарілими результатами або живою задачею (`SubmitBlockChecks.cs:25`, `SourceCascadePendingCheck.cs:18-26`).
9. **Нічні інваріанти** — лише виявлення (`DataIntegrityInvariantChecks.cs:32-50`).

## Прогалини (gaps)

1. **Посеред прогону видно змішаний стан.**
   - Формули пишуться на місці з комітом на документо-період (`RS:1265`), методології — лише при перемиканні (`RCH:289`). Читач бачить нові формули зі старими методологіями.
   - Скасування чи збій **не відкочує** записаних формул (`RJ:1222-1235`, `RJ:1236-1300`): лишаються нові формули + старі методології, доки не пройде наступний прогін.
   - У ланцюжку року місяці перемикаються по одному (`RJ:365-369`).
2. **Ланцюжок, PR5-продовження, злиття періодів каскаду й межі стелі працюють лише в режимі Database** (`RJ:245,370-372`; `IJobQueue.cs:157`). У `appsettings.json` типово `Quartz` (`:83-85`), а недійсне значення мовчки дає Quartz (`DbBackgroundJobScheduler.cs:86-88`). Тоді: річний перерахунок — одна задача без кроків, каскад — поперіодно (`CT:476-494`), `SkipUnchanged` не діє (`RJ:4967-4971`). Live-режим — **НП**.
3. **Публікація методології.**
   - Фільтр #1420 рахує прогін **будь-якого статусу**: період лише з `Failed` вважається «порахованим» (`CalculationBindingStore.cs:547-548`).
   - Результат постановки відкидається: людина не бачить ні кількості задач, ні збою (`PublishMethodologyHandler.cs:126,228`; `MethodologyPublishRecalculation.cs:127-150`).
   - Коментар `PublishMethodologyHandler.cs:227` досі згадує `RequestManyAsync`.
4. **Нічний `SkipUnchanged` має глобальні умови.**
   - Будь-яка зміна `cfg.RegistryDef.DataChangedAt` або публікація робить «зміненими» ВСІ документи (`NightlyInputChangeQuery.cs:174-177`). Фільтра за документом немає, тож пропуск у такі ночі не працює.
   - Порядок дітей — за Id документа, а не за графом джерел (`RecalculationJob.Nightly.cs:256-301`; **НП** далі).
5. **Шлюз подання має вікно гонки.** `SourceCascadePendingGate.cs:63-64` визнає мілісекунди між комітом затвердження джерела і постановкою його задачі впливу. Перевірка `:333` — знімок до синхронного перерахунку `:449` (`SubmitSheetHandler.cs`).
6. **Скасування не видно на чипі.** `CloseCancelledRunsAsync` пише прогону `Failed` (`RJ:158-165`), але чип читає `JobProgress.State='Failed'` (`DocumentCalcStatusStore.cs:103`), а скасована задача має `Cancelled`. Повідомлення «зупинено» на чипі немає (**НП** в UI).
7. **Публікація шаблону не перераховує документи** (`PublishTemplateVersionHandler.cs:113-130`). Документи отримують нові формули лише через перенесення версії. Перенесення без змін формул і без переходу року перерахунку не ставить (`MigrateDocumentVersionHandler.cs:1166-1181,1296`). Закриті й подані періоди лишаються з порожніми новими колонками (`MigrationRecalculation.cs:14-17`).
8. **Інваріанти лише звітують.** CALC_UNMARKED_INPUT_CHANGE, CALC_PERIOD_MIXED_RUNS та інші лише пишуться в `aud.ConsistencyIssue`. Автоматичного перерахунку чи виправлення немає (`data-integrity-invariants.sql:4-16`, `ConsistencyCheckJob.cs:302-348`).
9. **Постановки «після коміту» в Quartz можуть загубитись.** Рядок, правка чи період уже закомічені, а збій постановки лише логується:
   - `MigrationRecalculation.cs:73-80`;
   - `OpenedPeriodRecalculation.cs:62-65`;
   - `SourceDocumentChangeHook.cs:272-274`.
   Підбирають лише чип «застаріло» і нічний розклад. Позначки `DocumentRecalcMark` покривають лише прогін, що мав лок (`DocumentRecalcMarks.cs`).
10. **Звіт задачі впливу довідника непослідовний.** `RegistryImpactRecalculationJob` рахує «поставлено» у періодах на шляху каскаду (`:125`) і в задачах на іншому шляху (`:159`); затравки показує як «пропущено» (`:179`).
11. **Правило «Land читає лише затверджений HSE400»** тримається на конфігурації `cfg.Template.SourceState=ApprovedOnly` (`Hse400DocumentReader.cs:59-67`). Ремарка `:23-24` каже, що його вимкнено (рішення 16.11), тож у коді гарантії немає.

## Не на main (для звірки)

#1412 (template-batch recalc) і PR5 частина 2 (owner prefetch) у `git log origin/main` не знайдено (останні коміти — до #1421). Ключ `OwnerPrefetchMaxCells` уже є в `appsettings.json:103`; чи він використовується — **НП**.
