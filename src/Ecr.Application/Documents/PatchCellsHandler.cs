using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Documents.RequiredInputs;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// Пакетна зміна комірок. Бюджет — **p95 300 мс на 100 комірок**
/// (tz/08 §8.2), тому кожна зайва дія тут коштує дорого.
/// </summary>
/// <remarks>
/// Часткове застосування заборонене: конфлікт у будь-якому рядку відхиляє
/// весь батч. «Перезаписати мовчки» не є опцією — користувач має побачити
/// розбіжність (B04 §2.3).
/// </remarks>
public sealed partial class PatchCellsHandler(
    ICellStore cellStore,
    IRowStore rowStore,
    IDocumentStore documents,
    IPeriodStore periods,
    IMetadataCache metadata,
    IAccessDecisionService access,
    Validation.ValidationEngine validation,
    IMethodologyStore methodologies,
    IRegistryStore registries,
    IDocumentHeaderStore headers,
    IAuditWriter audit,
    IAuditReader auditReader,
    IBackgroundJobScheduler jobs,
    IUnitOfWork uow,
    ICurrentUser currentUser,
    IClock clock,

    // ⛔ Спільне блокування аркуша × періоду ВСЕРЕДИНІ транзакції запису і
    // повторна перевірка стану під ним (`SubmitEditRaceTests`). Перевірка прав
    // нижче (`EnsureAccessAsync`) іде ПОЗА транзакцією, і сама по собі вона не
    // бачить подання, яке ще не зафіксоване.
    ISheetEditGate sheetGate,

    // ⛔ B-02: довідник одиниць — щоб неіснуюча одиниця в комірці `Unit`
    // відхилялася ДО запису, а не сирим `FK_CellValue_Unit` (`500`).
    IUnitCatalog units,

    // ⛔ HSE301 A1: хук підтягування вікон рядків з PI — ОДНА точка виклику нижче, після запису.
    // Необов'язковий лише для прямого конструювання в тестах запису; контейнер його завжди передає.
    IRowWindowTrigger? rowWindows = null,

    // HSE401: синхронний перегляд рядково-локальних формул у відповіді; необов'язковий (тести, що будують обробник руками).
    Recalculation.IRowLocalPreview? preview = null,

    // ⛔ C1: правила й вимоги методології ключуються Id колонок тієї версії шаблону, у якій їх писали; документ на
    // клон-версії має інші Id тих самих колонок. Контейнер передає завжди; `null` (прямий конструктор у тестах) —
    // Id вважаються локальними.
    IColumnPathMapper? columnMapper = null,

    // ⛔ EA-B: повторна перевірка передачі зрізу під блокуванням аркуша
    // (відкликання / «Заповнено» / «Валідовано» між рішенням і комітом).
    // Необов'язковий лише для прямого конструювання в тестах; контейнер передає завжди.
    IEditAssignmentStore? assignments = null,

    // ⛔ D-425: фільтр активності рядків методології («лише Running» для Land). Gate обов'язкових входів не
    // вимагає входів від рядків, яких прогін не рахує. `null` — фільтра немає (прямий конструктор у тестах).
    IRowExclusion? rowExclusion = null,

    // ⛔ PA2-S-02: ключ рядка дозволу (роль RowKey) людина не править; `null` (прямий конструктор у тестах) - без цієї перевірки.
    IPermitBindingStore? permitBindings = null,

    // ⛔ PRMG: ціль Lookup може бути ГРУПОЮ типів дозволів (прихований `PRMG_*`): запис належить цілі за членством,
    // а не за збігом реєстру. Порівняння - лише через `LookupTargetMatcher`; збіг реєстру (Land) резолвера не кличе.
    // `null` (прямий конструктор у тестах) - груп немає.
    Permits.Groups.ILookupTargetResolver? groups = null,

    // ✎ Q-17: запис у стовпці з іншим власником (`Collection:MonthColumnRouting`). `null` або вимкнений прапор —
    // поведінка до Q-17 (усе пишеться в екземпляр запиту).
    IMonthColumnRouter? monthRouter = null,

    // ✎ D-461: позначки «ручне значення замість формули». `null` (прямий конструктор у тестах) — ручних значень немає:
    // запис у комірку формули без позначки не обробляється (доступ однаково відмовляє без права).
    IFormulaOverrideStore? formulaOverrides = null,

    // ✎ Журнал рядків (`aud.RowChange`): нові рядки батчу (сітка, імпорт, книга) — «додано рядок» у журналі аркуша,
    // тією самою транзакцією. `null` — лише прямі конструктори тестів.
    IRowChangeAudit? rowAudit = null,

    // ✎ Rule (h), human 08.11: permit validity vs months with data. Tells which Lookup columns are permit-type
    // (target = published permit type header or permit group), from memory. `null` (direct constructor in tests) — off.
    IPermitRegistryIndex? permitTargets = null,

    // ✎ Feature (j) P2: permit history of rows (a permit changed mid-month) — the validity rule checks each month against
    // the permits in force in it, and a single value into a month shared by two permits is refused (ECR-CELL-4225).
    // `null` (direct constructor in tests) — no history.
    IPermitHistoryStore? permitHistory = null,

    // ✎ B75: блокування рядків — повторно під замком аркуша (`RowLocks.RowLockRecheck`). `null` (прямий конструктор у
    // тестах) — перевірки під замком немає; у проді вприснуте завжди.
    IRowLockStore? rowLocks = null,

    // ✎ D-603 (крок 5): прив'язки комірок до PI і значення PI — ручне значення замість PI й повернення до PI. `null`
    // (прямий конструктор у тестах) — прив'язок немає, поведінка до D-603.
    ICellSourceCatalog? cellSources = null,

    // fx-submitted-sheet-source-data: a submitted sheet that receives values of a source gets a row in its history, in the
    // transaction of the values. `null` (direct constructor in tests) — no row.
    IWorkflowStore? workflow = null,

    // fx-memory-queue-pending: with the queue in memory the change stores what it makes old (`ChangeRecalculation`). `null` - only
    // handlers built by hand in tests.
    IRecalcOutbox? outbox = null)
{
    /// <summary>Застосовує зміни.</summary>
    /// <exception cref="ConcurrencyConflictException">
    /// Розбіжність <c>baseVersion</c> — <c>ECR-CELL-0409</c>.
    /// </exception>
    /// <exception cref="AccessDeniedException">
    /// Хоч одна комірка недоступна — <c>ECR-ACCS-0403</c> із причиною.
    /// </exception>
    /// <exception cref="BusinessRuleException">
    /// Комірковий <c>Error</c> валідації — <c>ECR-CELL-0422</c>; посилання
    /// <c>Lookup</c>-комірки на неіснуючий запис довідника або <c>Unit</c>-комірки
    /// на неіснуючу одиницю — <c>ECR-CELL-4223</c>.
    /// </exception>
    /// <param name="request">Батч.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="resolvedInstance">
    /// Екземпляр таблиці, уже розв'язаний викликачем (`WR-04` п. 2 —
    /// <c>CellsController</c>); <c>null</c> — розв'язати тут.
    /// </param>
    /// <remarks>
    /// Орієнтир — тільки послідовність кроків: увесь контекст рішень,
    /// порядок і межі транзакції описані в коментарях відповідних
    /// приватних методів нижче, а не тут.
    /// <para>
    /// ✎ D-118 / D-603 (рішення власника 18.12, «один шлях запису, пакетний»): поштучний запис — це
    /// <see cref="HandleItemsAsync"/> з ОДНИМ екземпляром. З одним екземпляром кожен крок кличе рівно ті самі
    /// поштучні методи портів, що й доти (кількість звернень не змінилася), а відмова, як і доти, — виняток.
    /// </para>
    /// </remarks>
    public async Task<PatchCellsResponse> HandleAsync(
        PatchCellsRequest request,
        CancellationToken ct,
        TableInstanceRef? resolvedInstance = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var item = new PatchItem(request, resolvedInstance);
        await HandleItemsAsync([item], isolate: false, ct).ConfigureAwait(false);
        return item.Response!;
    }

    /// <summary>
    /// ✎ D-118 / D-603 (рішення власника 18.12): пакетний режим ЄДИНОГО шляху запису — зміни багатьох екземплярів
    /// таблиць (різних документів і періодів) одним викликом. Кожен екземпляр проходить рівно ті самі правила й дає ті
    /// самі наслідки, що й поштучний <see cref="HandleAsync"/>; відрізняється лише те, ЯК дістаються дані (пакетом на
    /// виклик, а не запитом на екземпляр) і що транзакція запису одна на пакет.
    /// </summary>
    /// <param name="requests">Батчі; екземпляри не повторюються. Автор — поточний користувач, один на пакет.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Наслідок кожного батча — у порядку <paramref name="requests"/>.</returns>
    /// <remarks>
    /// <para>
    /// ⛔ Відмова одного екземпляра — його наслідок (<see cref="PatchCellsOutcome.Refusal"/>, той самий виняток, що кинув
    /// би поштучний виклик), а не відмова пакета: решта пишеться. Відмова під блокуванням (стан аркуша, блокування
    /// рядків, передача зрізу) знімає екземпляр із запису в ТІЙ САМІЙ транзакції; відмова самого запису (застаріла
    /// версія рядка, рядок, створений між читанням і вставкою) відкочує транзакцію, і вона повторюється без винного.
    /// Збій, який не належить жодному екземпляру (з'єднання, скасування), — виняток усього пакета, як і доти.
    /// </para>
    /// <para>
    /// ⚠ Блокування аркушів пакета — у порядку документа (далі період, екземпляр): той самий порядок усередині
    /// документа, що й поштучний (структура → аркуші за зростанням періоду), тож циклу з поштучними записами немає.
    /// Перерахунок ставиться на КОЖЕН записаний екземпляр, як і поштучно; хук вікон рядків — після коміту.
    /// Відповіді (версії рядків, перегляд формул) пакет не будує — його викликачеві (запис інтеграції) вони не потрібні.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<PatchCellsOutcome>> HandleManyAsync(
        IReadOnlyList<PatchCellsRequest> requests, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requests);

        if (requests.Select(r => r.TableInstanceId).Distinct().Count() != requests.Count)
        {
            throw new ArgumentException("Пакет: екземпляри таблиць мусять бути різними.", nameof(requests));
        }

        var items = requests.Select(r => new PatchItem(r, resolved: null)).ToList();
        if (items.Count > 0)
        {
            await HandleItemsAsync(items, isolate: true, ct).ConfigureAwait(false);
        }

        return [.. items.Select(i => new PatchCellsOutcome(
            i.Request.TableInstanceId, i.Failure is null ? i.AppliedCells : 0, i.Failure))];
    }

    /// <summary>
    /// Кроки запису над переліком екземплярів — однаково для одного (<see cref="HandleAsync"/>) і для пакета
    /// (<see cref="HandleManyAsync"/>).
    /// </summary>
    /// <param name="items">Екземпляри.</param>
    /// <param name="isolate">
    /// <c>false</c> — відмова кидається (поштучний виклик, рівно один екземпляр); <c>true</c> — відмова екземпляра
    /// стає його наслідком, решта йде далі.
    /// </param>
    /// <param name="ct">Скасування.</param>
    private async Task HandleItemsAsync(List<PatchItem> items, bool isolate, CancellationToken ct)
    {
        foreach (var item in items)
        {
            await StepAsync(item, isolate, () => EnsureRequestShapeAsync(item, ct)).ConfigureAwait(false);
        }

        await LoadContextsAsync(items, isolate, ct).ConfigureAwait(false);

        // ⛔ Порожній пакет — no-op (V-02, третій раунд UX-проходу). До цього
        // `PATCH` з `rows: []` не мав жодної адреси для перевірки прав, тож
        // `EnsureAccessAsync` не питав нічого, а запис однаково «торкався»
        // документа (`ModifiedAt/By`) і віддавав версії ВСІХ рядків таблиці.
        // Видимість документа вже перевірена в `LoadContextAsync`; писати тут
        // нема чого — тож і відповідати нема чим, крім нуля.
        foreach (var item in Active(items))
        {
            if (item.Context.Creations.Count == 0 && item.Context.Updates.Count == 0)
            {
                item.Done = true;
                item.Response = new PatchCellsResponse(
                    AppliedCells: 0,
                    RowVersions: new Dictionary<string, string>(StringComparer.Ordinal),
                    Validation: [],
                    RecalculationJobId: null);
            }
        }

        foreach (var item in Active(items))
        {
            await StepAsync(item, isolate, async () =>
            {
                EnforceRowCreationRules(item.Context);
                await EnsureNoVersionConflictsAsync(item.Context, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        await EnsureAccessOfItemsAsync(items, isolate, ct).ConfigureAwait(false);

        var numberCulture = Localization.NumberCulture.ForLanguage(currentUser.Language);
        var memo = new BatchMemo();
        if (Active(items).Skip(1).Any())
        {
            await memo.PrefetchHeadersAsync(
                    headers, [.. Active(items).Select(i => i.Context.Instance.DocumentId).Distinct()], ct)
                .ConfigureAwait(false);
        }

        foreach (var item in Active(items))
        {
            await StepAsync(item, isolate, async () =>
            {
                await EnsurePermitRowKeysUntouchedAsync(item.Context, ct).ConfigureAwait(false);

                // ⛔ `DAT-04` п. 1: нові рядки тут ЩЕ НЕ створюються — їхні комірки
                // адресуються тимчасовими від'ємними ідентифікаторами
                // (<see cref="PlaceholderRowId"/>), і вся валідація нижче йде по них.
                // Справжні `TableRow.Id` з'являються лише всередині транзакції запису
                // (<see cref="MaterializeNewRowsAsync"/>).
                var changes = BuildCellChanges(item.Context, numberCulture);

                // ✎ D-461: комірки формул — «ручне значення» (з причиною) чи «повернути формулу».
                item.Changes = await PlanFormulaOverridesAsync(item.Request, item.Context, changes, ct).ConfigureAwait(false);
                item.Context.ClearedOnly = ClearedOnlyRows(item.Request, item.Context, item.Changes);
                EnforceRowLimit(item.Context);
                item.RequiredInputMessages = await EnforceRequiredInputsAsync(
                        item.Context, item.Changes, item.Request.Origin, ct, memo)
                    .ConfigureAwait(false);

                // ⛔ Шапка документа читається РЕАЛЬНО (раніше HDR.X у правилах
                // валідації завжди давав Null, той самий дефект, що й у
                // ValidateDocumentHandler — і саме тому «Перевірити» й запис комірок
                // мали дати ОДНАКОВИЙ результат, TableValidation.cs, R-B3).
                // ✎ D-603 (пакет): шапка — раз на документ пакета.
                var headerValues = await memo.HeaderValuesAsync(headers, item.Context.Instance.DocumentId, ct)
                    .ConfigureAwait(false);

                // ⛔ D16-04: знімок полів довідника для `REGFIELD` у правилах — той
                // самий код, що на «Перевірити» й поданні (`TableValidation`). Без
                // нього правило давало `#REF`, деградувало у Warning `ECR-VAL-RULE`, і
                // коміркове `Error`-правило не блокувало збереження. Шаблон без
                // `REGFIELD` у правилах — нуль звернень до довідника.
                var registryFields = await Validation.TableValidation
                    .LoadRegistryFieldsAsync(validation, registries, item.Context.Snapshot, item.Context.Table, item.Changes.Upserts, ct)
                    .ConfigureAwait(false);
                item.Messages = await EnsureValidationPassesAsync(
                        item.Context, item.Request, item.Changes, item.RequiredInputMessages, headerValues, registryFields, ct)
                    .ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        // ⚠ `C7`: старі значення читаються ДО перевірки посилань, а не після:
        // «те саме значення, що вже стоїть» пропускається без відмови, і
        // питати про це сховище вдруге, по комірці, немає потреби.
        // ✎ D-603 (пакет): одним читанням на весь пакет.
        var previous = Active(items).Any()
            ? await ReadPreviousValuesAsync([.. Active(items).Select(i => (i.Context, i.Changes))], ct).ConfigureAwait(false)
            : new Dictionary<CellAddress, CellValueData>();

        foreach (var item in Active(items))
        {
            await StepAsync(item, isolate, async () =>
            {
                await EnsureRequiredValuesKeptAsync(item.Context, item.Request, item.Changes, previous, ct).ConfigureAwait(false);
                await EnsureManualTextMatchesFormulaAsync(item.Context, item.Changes, previous, ct).ConfigureAwait(false);
                await EnsureRegistryReferencesExistAsync(item.Context, item.Changes, previous, ct).ConfigureAwait(false);
                await EnsurePermitValidityCoversDataAsync(item.Context, item.Changes, previous, ct).ConfigureAwait(false);
                await EnsureSharedMonthsAreSplitAsync(item.Context, item.Changes, previous, item.Request.Origin, ct)
                    .ConfigureAwait(false);
                await EnsureUnitReferencesExistAsync(item.Context, item.Changes, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        var now = clock.UtcNow;
        await DetermineLateEditOfItemsAsync(items, isolate, ct).ConfigureAwait(false);

        // ⛔ MI-02 (в): черга в базі — постановка ВСЕРЕДИНІ транзакції запису,
        // останнім оператором (відкат запису відкочує й задачу, воркер бачить
        // її лише з комітом); Quartz у пам'яті — ПІСЛЯ коміту, як і досі.
        var recalculation = new ChangeRecalculation(jobs, outbox);
        await PersistItemsAsync([.. Active(items)], now, previous, recalculation, isolate, ct).ConfigureAwait(false);

        // Після коміту: відкат не ставить ні перерахунку, ні підтягування. ⚠ Пакет: збій постановки одного екземпляра
        // не лишає решту записаних без перерахунку — постановка йде для всіх, перший збій кидається наприкінці.
        List<Exception>? afterCommit = null;
        try
        {
            await recalculation.AfterCommitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (isolate && ex is not OperationCanceledException)
        {
            (afterCommit ??= []).Add(ex);
        }

        foreach (var item in Active(items))
        {
            try
            {
                // ⛔ HSE301 A1 (єдина точка): змінені колонки — порту; він сам відсіює все, що не Початок/Кінець/селектор
                // вікна рядка, без звернень до бази. Після запису: відкат не ставить підтягування.
                if (rowWindows is not null)
                {
                    await rowWindows.RowsChangedAsync(ChangedColumns(item.Context.Instance, item.Changes), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (isolate && ex is not OperationCanceledException)
            {
                (afterCommit ??= []).Add(ex);
            }

            item.AppliedCells = item.Changes.Upserts.Count + item.Changes.Deletes.Count;

            if (!isolate)
            {
                var response = await BuildResponseAsync(
                        item.Request, item.Context, item.Changes, item.Messages, item.RecalculationJobId, ct)
                    .ConfigureAwait(false);

                var computed = await PreviewComputedAsync(item.Context, item.Changes, ct).ConfigureAwait(false);
                item.Response = computed is null ? response : response with { ComputedCells = computed };
            }
        }

        if (afterCommit is { Count: > 0 })
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(afterCommit[0]);
        }
    }

    /// <summary>Стеля батчу й дублі — до будь-якого читання бази.</summary>
    private async Task EnsureRequestShapeAsync(PatchItem item, CancellationToken ct)
    {
        // ⛔ `WR-11`: стеля батчу — ПЕРШОЮ, до будь-якого читання бази.
        // Контролер перевіряє те саме ще раніше; тут — для викликачів поза HTTP.
        item.Request.EnsureWithinCellLimit();

        // ⛔ L6-10: дубль RowKey чи колонки в рядку — 422 тут, а не 500 у
        // ToDictionary/MERGE/первинному ключі нижче.
        try
        {
            item.Request.EnsureNoDuplicates();
        }
        catch (BusinessRuleException refusal)
        {
            // ✎ integ-row-label-messages: рядок названо номером і підписом, не службовим ключем.
            var named = await NameRowsOfRequestRefusalAsync(refusal, item.Request, item.Resolved, ct).ConfigureAwait(false);
            if (ReferenceEquals(named, refusal))
            {
                throw;
            }

            throw named;
        }
    }

    /// <summary>
    /// Постановка перерахунку екземпляра (насіння, правила Q-17 / AN-142 / п.10а).
    /// </summary>
    /// <remarks>
    /// ⚠ Насіння — лише зі `changes` зі СПРАВЖНІМИ ідентифікаторами нових
    /// рядків: тимчасові від'ємні адреси вказували б у нікуди.
    /// ✎ D-442: правка погоджувача (позначка виставлена під блокуванням аркуша, тут уже відома) несе аркуш
    /// у насінні — інакше каскад пропустив би поданий аркуш, і формули оновилися б лише на затвердженні.
    /// </remarks>
    private async Task EnqueueAsync(
        PatchItem item,
        CellChangeLists applied,
        IReadOnlyDictionary<CellAddress, CellValueData> previous,
        CancellationToken ct)
    {
        foreach (var planned in RecalculationsOf(item, applied, previous))
        {
            AssignRecalculationJob(item, planned, await EnqueueRecalculationAsync(
                    item.Request, item.Context.Instance.DocumentId, planned.Seeds, item.Context.UserId, ct,
                    planned.TableInstanceId, planned.PeriodKey)
                .ConfigureAwait(false));
        }
    }

    /// <summary>
    /// ✎ integ-calc-trigger-batch: постановки перерахунку всіх екземплярів пакета — ОДНИМ зверненням до черги в базі
    /// (<see cref="Ports.IBackgroundJobScheduler.EnqueuesInBatch"/>): ті самі цілі, payload, автор і порядок, що поштучно
    /// (<see cref="EnqueueAsync"/>); Quartz і фейки — поштучно, як доти.
    /// </summary>
    private async Task EnqueueManyAsync(
        List<PatchItem> writers, IReadOnlyDictionary<CellAddress, CellValueData> previous, CancellationToken ct)
    {
        if (!jobs.EnqueuesInBatch || writers.Select(i => i.Context.UserId).Distinct().Count() > 1)
        {
            // In memory every job is on its own: one that is not queued does not keep the others from it, and the first failure is thrown
            // at the end. In the transaction the first failure undoes everything.
            Exception? failure = null;
            foreach (var item in writers)
            {
                try
                {
                    await EnqueueAsync(item, item.Applied!, previous, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!jobs.EnlistsInCallerTransaction && ex is not OperationCanceledException)
                {
                    failure ??= ex;
                }
            }

            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            }

            return;
        }

        var planned = writers.SelectMany(item => RecalculationsOf(item, item.Applied!, previous).Select(p => (Item: item, Plan: p))).ToList();
        if (planned.Count == 0)
        {
            return;
        }

        var jobIds = await jobs.EnqueueCoalescedManyAsync<Ports.IFormulaRecalculationJob>(
                [.. planned.Select(x => RecalculationJobOf(
                    x.Item.Request, x.Item.Context.Instance.DocumentId, x.Plan.Seeds, x.Item.Context.UserId,
                    x.Plan.TableInstanceId, x.Plan.PeriodKey))],
                ct,
                createdByUserId: writers[0].Context.UserId)
            .ConfigureAwait(false);
        for (var i = 0; i < planned.Count; i++)
        {
            AssignRecalculationJob(planned[i].Item, planned[i].Plan, jobIds[i]);
        }
    }

    /// <summary>Одна постановка перерахунку екземпляра: насіння й фізичний екземпляр/період (Q-17; <c>null</c> — запиту).</summary>
    private sealed record PlannedRecalculation(
        IReadOnlyList<RecalculationSeed> Seeds, long? TableInstanceId, int? PeriodKey, bool Routed);

    /// <summary>Які постановки дає запис екземпляра (насіння, правила Q-17 / AN-142 / п.10а) — без постановки.</summary>
    private List<PlannedRecalculation> RecalculationsOf(
        PatchItem item, CellChangeLists applied, IReadOnlyDictionary<CellAddress, CellValueData> previous)
    {
        var request = item.Request;
        var context = item.Context;
        var planned = new List<PlannedRecalculation>();

        // ✎ Q-17: запис у стовпці з іншим власником — насіння ГРУПУЄТЬСЯ за фізичним періодом (екземпляром):
        // адреса (рядок власника, колонка) осмислена лише разом з екземпляром власника.
        // Without groups nothing has changed in any month: the way below would calculate the opened month for a cell it does not keep.
        if (applied.Routed is { } groups)
        {
            foreach (var group in groups)
            {
                // AN-142: правка лише тексту якоря перерахунку не ставить.
                var groupSeeds = WithoutAnnualText(context, group.Seeds);
                if (groupSeeds.Count > 0)
                {
                    planned.Add(new PlannedRecalculation(groupSeeds, group.TableInstanceId, group.PeriodKey, Routed: true));
                }
            }

            return planned;
        }

        // PM-PASS-A-P3 п.10а: комірки з тим самим значенням, що вже стояло, насіння не дають - PATCH без змін не
        // ставить зайвого перерахунку. Ручні значення формул (D-461) відсіву не мають: їхня позначка міняється й
        // без зміни числа.
        var seeds = WithoutAnnualText(
            context,
            BuildRecalculationSeeds(
                SeedSource(request, applied, previous), Recalculation.ColumnDefaultValues.SeedColumns(context.Table)));
        if (seeds.Count > 0) // AN-142: лише текст якоря - задачі немає, recalculationJobId лишається null
        {
            planned.Add(new PlannedRecalculation(seeds, null, null, Routed: false));
        }

        return planned;
    }

    /// <summary>Ідентифікатор для клієнта: Q-17 — задача періоду екземпляра запиту (інакше перша); без маршруту — єдина.</summary>
    private static void AssignRecalculationJob(PatchItem item, PlannedRecalculation planned, string jobId)
    {
        if (!planned.Routed || planned.TableInstanceId == item.Request.TableInstanceId || item.RecalculationJobId is null)
        {
            item.RecalculationJobId = jobId;
        }
    }

    /// <summary>Екземпляри, що ще йдуть далі: без відмови й не no-op.</summary>
    private static IEnumerable<PatchItem> Active(List<PatchItem> items) => items.Where(i => i.Active);

    /// <summary>
    /// Крок одного екземпляра: поштучно — як є (відмова кидається); у пакеті — відмова стає наслідком екземпляра.
    /// </summary>
    /// <remarks>
    /// ⚠ Скасування — не відмова екземпляра: воно зупиняє пакет цілком.
    /// </remarks>
    private static async Task StepAsync(PatchItem item, bool isolate, Func<Task> step)
    {
        if (!isolate)
        {
            await step().ConfigureAwait(false);
            return;
        }

        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            item.Failure = ex;
        }
    }

    /// <summary>
    /// Контексти екземплярів: один — <see cref="LoadContextAsync"/> як є; кілька — екземпляри, рядки й профіль
    /// одним читанням на пакет (рядки — на період), видимість документа — раз на документ.
    /// </summary>
    private async Task LoadContextsAsync(List<PatchItem> items, bool isolate, CancellationToken ct)
    {
        var active = Active(items).ToList();
        if (active.Count == 0)
        {
            return;
        }

        if (active.Count == 1)
        {
            var only = active[0];
            await StepAsync(only, isolate, async () =>
                only.Context = await LoadContextAsync(only.Request, only.Resolved, ct).ConfigureAwait(false))
                .ConfigureAwait(false);
            return;
        }

        var userId = ResolveUserId();
        var instances = await rowStore
            .ResolveTableInstancesAsync([.. active.Select(i => i.Request.TableInstanceId)], ct)
            .ConfigureAwait(false);

        // Екземпляр, якого пакетне читання не знайшло, — та сама відмова, що й у поштучного.
        var instanceOf = new Dictionary<long, TableInstanceRef>();
        foreach (var item in active)
        {
            await StepAsync(item, isolate, async () =>
                instanceOf[item.Request.TableInstanceId] = instances.TryGetValue(item.Request.TableInstanceId, out var found)
                    ? found
                    : await rowStore.ResolveTableInstanceAsync(item.Request.TableInstanceId, ct).ConfigureAwait(false))
                .ConfigureAwait(false);
        }

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        // Видимість документа — раз на документ (відмова — для всіх його екземплярів).
        // ✎ D-603/D-118: рішення про читання — одним пакетним питанням на всі документи пакета.
        var documentsOfBatch = Active(items).GroupBy(i => instanceOf[i.Request.TableInstanceId].DocumentId).ToList();
        var readable = await access
            .CanReadDocumentsAsync(profile, [.. documentsOfBatch.Select(d => d.Key)], ct)
            .ConfigureAwait(false);
        foreach (var document in documentsOfBatch)
        {
            try
            {
                // Документа, якого пакет не знайшов, у словнику немає — поштучне питання з тією самою відмовою.
                await RequireDocumentReadableAsync(
                        profile, document.Key, ct, readable.TryGetValue(document.Key, out var decided) ? decided : null)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var item in document)
                {
                    item.Failure = ex;
                }
            }
        }

        var snapshots = new Dictionary<int, TemplateVersionSnapshot>();
        foreach (var item in Active(items))
        {
            var instance = instanceOf[item.Request.TableInstanceId];
            await StepAsync(item, isolate, async () =>
            {
                // ⛔ D-6: схована від читача таблиця для нього НЕ ІСНУЄ — 404 ДО будь-якої відмови, що називає її.
                await DocumentVisibility.RequireTableVisibleAsync(access, profile, instance, ct).ConfigureAwait(false);
                EnsureAddressMatches(item.Request, instance);

                if (!snapshots.ContainsKey(instance.TemplateVersionId))
                {
                    snapshots[instance.TemplateVersionId] = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }

        // Рядки — одним читанням на період (ключ партиції).
        foreach (var byPeriod in Active(items).GroupBy(i => instanceOf[i.Request.TableInstanceId].PeriodKey))
        {
            var rows = await rowStore
                .GetRowsBatchAsync([.. byPeriod.Select(i => i.Request.TableInstanceId)], new PeriodKey(byPeriod.Key), ct)
                .ConfigureAwait(false);

            foreach (var item in byPeriod)
            {
                var instance = instanceOf[item.Request.TableInstanceId];
                await StepAsync(item, isolate, () =>
                {
                    item.Context = BuildContext(
                        item.Request, userId, profile, instance, snapshots[instance.TemplateVersionId],
                        rows.GetValueOrDefault(item.Request.TableInstanceId, Array.Empty<RowState>()));
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Права на комірки й нові рядки: один екземпляр — <see cref="EnsureAccessAsync"/> як є; кілька — двома пакетними
    /// рішеннями служби доступу (той самий <c>CheckAccess</c> на кожен екземпляр).
    /// </summary>
    private async Task EnsureAccessOfItemsAsync(List<PatchItem> items, bool isolate, CancellationToken ct)
    {
        var active = Active(items).ToList();
        if (active.Count <= 1)
        {
            foreach (var item in active)
            {
                await StepAsync(item, isolate, () => EnsureAccessAsync(item.Request, item.Context, ct)).ConfigureAwait(false);
            }

            return;
        }

        var addresses = active.ToDictionary(i => i.Request.TableInstanceId, i => AccessAddresses(i.Context));
        var profile = active[0].Context.Profile;

        var cellRequests = active
            .Where(i => addresses[i.Request.TableInstanceId].Count > 0)
            .Select(i => new CellsAccessRequest(i.Request.TableInstanceId, i.Context.PeriodKey, addresses[i.Request.TableInstanceId]))
            .ToList();
        var decisions = cellRequests.Count == 0
            ? new Dictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>()
            : await access.CanEditCellsBatchAsync(profile, cellRequests, ct).ConfigureAwait(false);

        var rowKeys = active
            .Where(i => i.Context.Creations.Count > 0)
            .ToDictionary(
                i => i.Request.TableInstanceId,
                IReadOnlyCollection<string> (i) => [.. i.Context.Creations.Select(r => r.RowKey)]);
        var newRows = rowKeys.Count == 0
            ? new Dictionary<long, IReadOnlyDictionary<string, NewRowAccess>>()
            : await access.CanCreateRowsBatchAsync(profile, rowKeys, ct).ConfigureAwait(false);

        foreach (var item in active)
        {
            var id = item.Request.TableInstanceId;
            await StepAsync(item, isolate, () =>
            {
                // ⛔ Рішення, якого служба не повернула, — відмова (`CheckAccess`), як і в поштучного.
                CheckAccess(
                    item.Request, item.Context, addresses[id],
                    addresses[id].Count == 0 ? null : decisions.GetValueOrDefault(id),
                    item.Context.Creations.Count == 0 ? null : newRows.GetValueOrDefault(id));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
    }

    /// <summary>Ознака пізньої правки кожного екземпляра (<see cref="DetermineIsLateEditAsync"/>).</summary>
    private async Task DetermineLateEditOfItemsAsync(List<PatchItem> items, bool isolate, CancellationToken ct)
    {
        // ✎ D-603/D-118 (пакет): екземпляри, у яких пізню правку вирішує лише власний період оригіналу аркуша (без місячних
        // колонок інших періодів і річного агрегату), — стан періоду й «перевідкритий аркуш» одним читанням на період.
        // Правило те саме, що в IsLateEditInPeriodAsync; решта — поштучно, як і доти.
        var simple = Active(items).Skip(1).Any()
            ? Active(items)
                .Where(i => i.Context.InstancePeriodGoverns
                            && i.Context.AnnualPeriods.Count == 0
                            && i.Context.ColumnPeriods.Count == 0
                            && i.Context.Instance.SheetCopyId is null)
                .ToList()
            : [];

        foreach (var byPeriod in simple.GroupBy(i => i.Request.PeriodKey))
        {
            var period = byPeriod.Key;
            var states = await periods
                .FindPeriodStatesOfDocumentsAsync([.. byPeriod.Select(i => i.Context.Instance.DocumentId).Distinct()], period, ct)
                .ConfigureAwait(false);

            var undecided = new List<PatchItem>();
            foreach (var item in byPeriod)
            {
                var state = states.GetValueOrDefault(item.Context.Instance.DocumentId);
                if (state == PeriodState.Grace
                    || (state == PeriodState.Closed
                        && item.Context.Profile.BypassJournal?.Pending.Any(n => n.Kind == AdminBypassKind.ClosedPeriod && n.PeriodKey == period) == true))
                {
                    item.IsLateEdit = true;
                }
                else
                {
                    undecided.Add(item);
                }
            }

            if (undecided.Count == 0)
            {
                continue;
            }

            var sheets = new Dictionary<long, IReadOnlyCollection<int>>();
            foreach (var byDocument in undecided.GroupBy(i => i.Context.Instance.DocumentId))
            {
                sheets[byDocument.Key] = [.. byDocument.Select(i => i.Context.Table.SheetDefId).Distinct()];
            }

            var reopened = await periods.DocumentsWithReopenedSheetAsync(sheets, period, ct).ConfigureAwait(false);

            // ⚠ Відповідь — на документ за всіма його аркушами пакета; поштучно — за аркушем екземпляра. Документ з
            // кількома аркушами в пакеті — перепитується поштучно (той самий запит, що й доти).
            foreach (var item in undecided)
            {
                if (!reopened.Contains(item.Context.Instance.DocumentId))
                {
                    item.IsLateEdit = false;
                }
                else if (sheets[item.Context.Instance.DocumentId].Count == 1)
                {
                    item.IsLateEdit = true;
                }
                else
                {
                    var context = item.Context;
                    await StepAsync(item, isolate, async () =>
                        item.IsLateEdit = await periods
                            .HasReopenedSheetAsync(context.Instance.DocumentId, [context.Table.SheetDefId], period, ct)
                            .ConfigureAwait(false))
                        .ConfigureAwait(false);
                }
            }
        }

        var decided = simple.ToHashSet();
        foreach (var item in Active(items).Where(i => !decided.Contains(i)))
        {
            var context = item.Context;
            await StepAsync(item, isolate, async () =>
                item.IsLateEdit = await DetermineIsLateEditAsync(
                        context.Instance.DocumentId, [context.Table.SheetDefId], item.Request.PeriodKey, ct,
                        context.ColumnPeriods, context.InstancePeriodGoverns, context.AnnualPeriods,
                        includesOriginal: context.Instance.SheetCopyId is null,
                        sheetCopyIds: context.Instance.SheetCopyId is { } copy ? [copy] : null,
                        profile: context.Profile)
                    .ConfigureAwait(false))
                .ConfigureAwait(false);
        }
    }

    /// <summary>Батч одного екземпляра і те, що про нього вже з'ясовано (поштучний виклик — один такий).</summary>
    private sealed class PatchItem(PatchCellsRequest request, TableInstanceRef? resolved)
    {
        public PatchCellsRequest Request { get; } = request;

        /// <summary>Екземпляр, розв'язаний викликачем (`WR-04` п. 2); <c>null</c> — розв'язати тут.</summary>
        public TableInstanceRef? Resolved { get; } = resolved;

        public RequestContext Context { get; set; } = null!;

        /// <summary>Заплановані зміни; після запису — застосовані (зі справжніми Id нових рядків і версіями).</summary>
        public CellChangeLists Changes { get; set; } = null!;

        public List<Validation.ValidationMessage> RequiredInputMessages { get; set; } = [];

        public List<Validation.ValidationMessage> Messages { get; set; } = [];

        public bool IsLateEdit { get; set; }

        public string? RecalculationJobId { get; set; }

        /// <summary>Відмова екземпляра (пакет); <c>null</c> — немає.</summary>
        public Exception? Failure { get; set; }

        /// <summary>Порожній батч (V-02): відповідь уже є, писати нічого.</summary>
        public bool Done { get; set; }

        public PatchCellsResponse? Response { get; set; }

        public int AppliedCells { get; set; }

        // --- стан ОДНІЄЇ спроби транзакції запису (стратегія повторів може виконати тіло вдруге) ---

        /// <summary>Відмова під блокуванням у поточній спробі транзакції: екземпляр не пишеться.</summary>
        public Exception? TxFailure { get; set; }

        /// <summary>Зміни зі справжніми Id нових рядків (поточна спроба).</summary>
        public CellChangeLists? Applied { get; set; }

        /// <summary>What of <see cref="Applied"/> goes to the store: without the rows in which nothing changes; <c>null</c> - routed or not written yet.</summary>
        public CellChangeLists? Written { get; set; }

        /// <summary>Q-17: запис у колонки з іншим власником (поточна спроба); <c>null</c> — без маршрутизації.</summary>
        public RoutedWrite? Routed { get; set; }

        public bool Active => Failure is null && !Done;
    }

    /// <summary>
    /// ✎ D-603 (пакет): те, що в межах ОДНОГО виклику однакове для багатьох екземплярів, — читається раз: шапка
    /// документа, методології таблиці. Поштучний виклик читає рівно те саме й стільки ж разів (по одному).
    /// </summary>
    private sealed class BatchMemo
    {
        private readonly Dictionary<long, IReadOnlyDictionary<string, Ecr.Expressions.Evaluation.ExpressionValue>> _headers = [];
        private readonly Dictionary<int, IReadOnlyList<int>> _methodologies = [];

        /// <summary>✎ D-603/D-118: шапки всіх документів пакета — одним читанням (поштучно не кличеться).</summary>
        public async Task PrefetchHeadersAsync(IDocumentHeaderStore store, IReadOnlyCollection<long> documentIds, CancellationToken ct)
        {
            foreach (var (documentId, values) in await store.GetExpressionValuesManyAsync(documentIds, ct).ConfigureAwait(false))
            {
                _headers[documentId] = values;
            }
        }

        public async Task<IReadOnlyDictionary<string, Ecr.Expressions.Evaluation.ExpressionValue>> HeaderValuesAsync(
            IDocumentHeaderStore store, long documentId, CancellationToken ct)
        {
            if (!_headers.TryGetValue(documentId, out var values))
            {
                values = await store.GetExpressionValuesAsync(documentId, ct).ConfigureAwait(false);
                _headers[documentId] = values;
            }

            return values;
        }

        public async Task<IReadOnlyList<int>> MethodologyIdsAsync(
            IMethodologyStore store, int tableDefId, CancellationToken ct)
        {
            if (!_methodologies.TryGetValue(tableDefId, out var ids))
            {
                ids = await store.GetMethodologyIdsBoundToTableAsync(tableDefId, ct).ConfigureAwait(false);
                _methodologies[tableDefId] = ids;
            }

            return ids;
        }
    }

    /// <summary>
    /// HSE401: перегляд рядково-локальних формул для відредагованих рядків (≤ <see cref="Recalculation.IRowLocalPreview.MaxRows"/>).
    /// Лише для вигляду - збій перегляду НІКОЛИ не валить уже збережений PATCH; істина - фоновий перерахунок.
    /// </summary>
    private async Task<IReadOnlyList<ComputedCellDto>?> PreviewComputedAsync(
        RequestContext context, CellChangeLists changes, CancellationToken ct)
    {
        // Запис у стовпці з іншим власником (Q-17) ішов у чужі екземпляри - перегляд для таких не рахуємо.
        if (preview is null || changes.Routed is not null || changes.Touched.Count == 0)
        {
            return null;
        }

        var edited = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var rowId in changes.Touched)
        {
            if (changes.RowKeyById.TryGetValue(rowId, out var rowKey))
            {
                edited[rowKey] = rowId;
            }
        }

        try
        {
            var computed = await preview.PreviewAsync(context.Instance, edited, ct).ConfigureAwait(false);
            if (computed is not { Count: > 0 })
            {
                return computed;
            }

            // ⛔ F13-p158: перегляд — те саме читання, що й зріз (GetTableSliceHandler): прихована колонка чи колонка
            // поза межами читання автора не повертається, інакше відповідь PATCH стала б оракулом її значення.
            var scope = await ReadableColumnsAsync(context, ct).ConfigureAwait(false);
            return [.. computed.Where(cell => context.ColumnDefs.TryGetValue(cell.ColumnCode, out var column)
                && !column.IsDeleted && !column.IsHidden && scope.CanReadColumn(column.Id))];
        }
#pragma warning disable CA1031 // перегляд не має права валити збережений запис
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// Єдине правило насіння для поштучного й книжкового шляхів (п.10а): ручні значення формул (D-461) відсіву не
    /// мають, решта - без комірок із незмінним значенням.
    /// </summary>
    private static CellChangeLists SeedSource(
        PatchCellsRequest request, CellChangeLists applied, IReadOnlyDictionary<CellAddress, CellValueData>? previous)
        => previous is null || request.Rows.Any(r => r.Cells.Any(c => c.OverrideReason is not null))
            ? applied
            : WithoutUnchanged(applied, previous);

    /// <summary>
    /// ✎ B27-UX (stale-banner-audit): рядки батчу, у яких НІЧОГО не змінилося (те саме значення; очищення вже порожньої
    /// комірки), не «торкаються» — ні <c>ModifiedAt</c>/версія рядка, ні захоплення очікуваної версії.
    /// </summary>
    /// <remarks>
    /// ⛔ Дефект: такий рядок піднімав версію БЕЗ жодного запису в журналі значень (U-22/RC16-2 — зміни без зміни не
    /// журналяться), тож опитування змін аркуша бачило рядок із новою версією й без автора й показувало самому автору (і всім
    /// іншим) «This sheet was updated by another user» без імені й часу. Данина — без змін даних: версія рядка про
    /// незмінене нічого не каже. Нові рядки (створені цим батчем), рядки зі зміненою коміркою й будь-який рядок, для якого
    /// <paramref name="previous"/> не знає комірки, лишаються як були (консервативно: зайвий дотик краще за пропущений).
    /// ⛔ The cells of such a row are not written either: the row claims no version, so the write would lay the old value over what another person has entered
    /// since <paramref name="previous"/> was read. The answer names the version that was sent and checked (<see cref="TouchedRowVersionsAsync"/>).
    /// ⛔ A cell whose mark of a manual value is set or taken away is a change also with the same number: the mark is written already, and without the version
    /// of the row it would stand beside a number of another person.
    /// </remarks>
    private static CellChangeLists WithoutNoOpRows(
        CellChangeLists changes, IReadOnlyDictionary<CellAddress, CellValueData> previous, HashSet<string> createdRowKeys,
        FormulaOverridePlan? marks)
    {
        var changed = new HashSet<long>();
        foreach (var u in changes.Upserts)
        {
            if (IsChange(changes, u.Address, u.Address, u.Value, previous, marks))
            {
                changed.Add(u.Address.TableRowId);
            }
        }

        foreach (var d in changes.Deletes)
        {
            if (IsChange(changes, d, d, value: null, previous, marks))
            {
                changed.Add(d.TableRowId);
            }
        }

        return OnlyRows(changes, changed, createdRowKeys);
    }

    /// <summary>Whether a cell of the batch changes anything (<see cref="WithoutNoOpRows"/>): its value or its mark of a manual value.</summary>
    /// <param name="changes">The batch.</param>
    /// <param name="address">The cell in the opened month.</param>
    /// <param name="keptAt">Where it is kept: the same address, or that of another month.</param>
    /// <param name="value">The new value; <c>null</c> - a clearing.</param>
    /// <param name="previous">Values by the addresses the cells are kept at.</param>
    /// <param name="marks">Marks of manual values the batch sets or takes away.</param>
    /// <remarks>
    /// The total of a division is always one, the same number too: the parts are written beside it, so its row has to be held and compared. Otherwise a number
    /// that comes between the read and the commit stands beside parts of another one.
    /// </remarks>
    private static bool IsChange(
        CellChangeLists changes, CellAddress address, CellAddress keptAt, CellValueData? value,
        IReadOnlyDictionary<CellAddress, CellValueData> previous, FormulaOverridePlan? marks)
    {
        if (Permits.History.PermitSplitWrite.Active)
        {
            return true;
        }

        if (marks is not null && KeyOf(changes, address) is { } key && (marks.Reasons.ContainsKey(key) || marks.Restores.Contains(key)))
        {
            return true;
        }

        return previous.TryGetValue(keptAt, out var was) ? was != value : value is not null;
    }

    /// <summary>The batch without the rows that neither change nor are created by it.</summary>
    private static CellChangeLists OnlyRows(CellChangeLists changes, HashSet<long> changed, HashSet<string> createdRowKeys)
    {
        bool Real(long id)
            => id < 0 || changed.Contains(id)
               || (changes.RowKeyById.TryGetValue(id, out var key) && createdRowKeys.Contains(key));
        return changes with
        {
            Upserts = [.. changes.Upserts.Where(u => Real(u.Address.TableRowId))],
            Deletes = [.. changes.Deletes.Where(d => Real(d.TableRowId))],
            Touched = [.. changes.Touched.Where(Real)],
            ExpectedRowVersions = changes.ExpectedRowVersions.Where(p => Real(p.Key)).ToDictionary(p => p.Key, p => p.Value),
        };
    }

    /// <summary>
    /// The versions for the answer: of the write, and for a row that was only checked (<see cref="OnlyRows"/>) the one that was sent. ⛔ Never the version
    /// of now for such a row: it may be of another person's save, and the next edit would go over a value that nobody here has seen.
    /// </summary>
    private static CellChangeLists WithVersions(CellChangeLists applied, CellChangeLists? real, IReadOnlyDictionary<long, string> ofWrite)
    {
        if (real is not { } written || written.Touched.Count == applied.Touched.Count)
        {
            return applied with { NewRowVersions = ofWrite };
        }

        var versions = new Dictionary<long, string>(ofWrite);
        foreach (var id in applied.Touched.Except(written.Touched))
        {
            if (applied.ExpectedRowVersions.TryGetValue(id, out var sent))
            {
                versions[id] = sent;
            }
        }

        return applied with { NewRowVersions = versions };
    }

    /// <summary>Зміни без комірок, чиє значення рівне попередньому (стерти відсутню комірку теж нема чого).</summary>
    private static CellChangeLists WithoutUnchanged(
        CellChangeLists applied, IReadOnlyDictionary<CellAddress, CellValueData> previous)
        => applied with
        {
            Upserts = [.. applied.Upserts.Where(u => !(previous.TryGetValue(u.Address, out var was) && was == u.Value))],
            Deletes = [.. applied.Deletes.Where(previous.ContainsKey)],
        };

    /// <summary>AN-142: насіння без текстових комірок якоря (вони не входять у числа, тож каскаду не потребують).</summary>
    private static List<RecalculationSeed> WithoutAnnualText(RequestContext context, IReadOnlyList<RecalculationSeed> seeds)
        => context.AnnualTextColumns.Count == 0
            ? [.. seeds]
            : [.. seeds.Where(s => !context.AnnualTextColumns.Contains(s.ColumnDefId))];

    /// <summary>Записані чи стерті колонки екземпляра — для хука вікон рядків (HSE301 A1).</summary>
    private static RowWindowChange ChangedColumns(TableInstanceRef instance, CellChangeLists applied)
        => new(
            instance.TableInstanceId,
            instance.PeriodKey,
            instance.TableDefId,
            [.. applied.Upserts.Select(u => u.Address.ColumnDefId).Concat(applied.Deletes.Select(d => d.ColumnDefId)).Distinct()]);

    /// <summary>
    /// Скільки розбіжних комірок їде в <c>conflicts</c>; решта — лічильником
    /// <see cref="MoreConflictsDetail"/> (<c>BE-06</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Стеля, а не «віддамо скільки є». Батч буває на кілька тисяч комірок
    /// (вставка з Excel), і перелік такого розміру в тілі відмови — це і трафік,
    /// і діалог, у якому нічого не знайти. Сто — стільки, скільки людина справді
    /// переглядає, і рівно бюджет запису (`100 комірок` у tz/08 §8.2).
    /// </remarks>
    private const int MaxConflictDetails = 100;

    /// <summary>Вікно журналу, у якому шукається автор чужої правки, у місяцях.</summary>
    /// <remarks>
    /// ⚠ Те саме число, що стеля вікна історії ОДНІЄЇ комірки в `BE-03`: питання
    /// тут таке саме («що було з цим числом»), і два різні вікна на одне питання
    /// одного дня розійшлися б.
    /// </remarks>
    private const int ConflictAuditWindowMonths = 13;

    /// <summary>Походження зміни, яку зробила ЛЮДИНА.</summary>
    private const string UserEditOrigin = CellChangeOrigins.UserEdit;

    /// <summary>Ім'я автора для зміни, яку зробила не людина.</summary>
    private const string SystemUser = "system";

    /// <summary>Ключ у <c>Details</c>: скільки розбіжних комірок не вмістилося в перелік.</summary>
    private const string MoreConflictsDetail = "moreConflicts";

    /// <summary>
    /// Контекст, зібраний з БД і знімка метаданих для одного виклику
    /// <see cref="HandleAsync"/>: структура таблиці, поточний стан рядків і
    /// розподіл запиту на створення/оновлення.
    /// </summary>
    private sealed record RequestContext(
        PeriodKey PeriodKey,
        int UserId,
        AccessProfile Profile,
        TableInstanceRef Instance,
        TemplateVersionSnapshot Snapshot,
        TableDef Table,
        Dictionary<string, ColumnDef> ColumnDefs,
        Dictionary<string, int> Columns,
        IReadOnlyDictionary<string, string> Versions,
        IReadOnlyDictionary<string, long> RowIds,
        List<PatchRow> Creations,
        List<PatchRow> Updates)
    {
        /// <summary>
        /// Адреси комірок, правку яких дозволено політикою <c>Warn</c> поза вікном
        /// доступу (<c>ФВ-2.16</c>, <c>D-239</c>): наповнює <c>CheckAccess</c>,
        /// читає <c>BuildAuditRecords</c> (<c>IsOutOfWindow = 1</c>).
        /// </summary>
        /// <remarks>
        /// ⚠ Лише оновлення наявних комірок: у нових рядків адреси ще немає.
        /// </remarks>
        public HashSet<CellAddress> OutOfWindow { get; } = [];

        /// <summary>
        /// Months of the sheet found SUBMITTED under the lock, in this attempt: values of a source written into them are named in
        /// the history of the sheet.
        /// </summary>
        public HashSet<int> SubmittedPeriods { get; } = [];

        /// <summary>
        /// <c>ColumnDefId</c> колонок, комірки яких дозволено САМЕ передачею зрізу
        /// (<see cref="EditDecision.ViaAssignment"/>): повторна перевірка під
        /// блокуванням вимагає, щоб передача там усе ще діяла.
        /// </summary>
        public HashSet<int> LiftedColumns { get; } = [];

        /// <summary>
        /// У документа є передачі зрізу (<see cref="EditDecision.AssignmentsPresent"/> дозволеного
        /// рішення): під блокуванням аркуша їх треба прочитати знову. <c>false</c> — документ без
        /// передач, повторного читання немає.
        /// </summary>
        public bool AssignmentsPresent { get; set; }

        /// <summary>
        /// P2-A: ключі періодів, ІНШИХ ніж період екземпляра, стан яких керує дозволеними комірками батчу (місячні
        /// колонки <c>MonthsInColumns</c>, <see cref="EditDecision.ColumnPeriod"/>). Під блокуванням аркуша стан
        /// аркуша кожного з них перечитується; <c>IsLateEdit</c> рахується і за ними.
        /// </summary>
        public SortedSet<int> ColumnPeriods { get; } = [];

        /// <summary>
        /// fx-integration-approved-month: months whose column an integration writes from another month
        /// (<see cref="EditDecision.IntegrationMonths"/>); empty for a person.
        /// </summary>
        public SortedSet<int> IntegrationOwnerMonths { get; } = [];

        /// <summary>The same: months that share a value an integration writes.</summary>
        public SortedSet<int> IntegrationSharedMonths { get; } = [];

        /// <summary>Months that would show the new rows of an integration (<see cref="EditDecision.NewRowMonths"/>): locked, not refused.</summary>
        public SortedSet<int> IntegrationNewRowMonths { get; } = [];

        /// <summary>F110: placeholder ids of missing rows a source only clears cells of (<see cref="ClearedOnlyRows"/>); they are not created.</summary>
        public HashSet<long> ClearedOnly { get; set; } = [];

        /// <summary>F13: the approved months that do not take the new rows (this attempt); <c>null</c> - no such row was created.</summary>
        public IReadOnlySet<int>? ClosedToNewRows { get; set; }

        /// <summary>The instances for mirrored rows were found under the locks of the document (this attempt of the transaction).</summary>
        public bool MirrorIsPrepared { get; set; }

        /// <summary>
        /// What was read under the locks of the document, when all of them are held already (this attempt); <c>null</c> — the write takes
        /// its locks step by step.
        /// </summary>
        public HeldLocks? Held { get; set; }

        /// <summary>
        /// The shared values an integration writes, by what protects them: the sheets that read the column and the approvals that
        /// are older than the row. Kept apart, not merged: an old row and a row added after an approval may be in one write.
        /// </summary>
        public List<(HashSet<int> Readers, IReadOnlySet<(int SheetDefId, int Period)>? OlderApprovals)> IntegrationShared { get; } = [];

        /// <summary>P2-A: у батчі є комірка (чи новий рядок), яку керує період САМОГО екземпляра.</summary>
        public bool OwnPeriodWritten { get; set; }

        /// <summary>
        /// P2-A: період екземпляра керує записом: є його комірка, або періодів колонок немає зовсім
        /// (звичайна таблиця). <c>false</c> лише коли ВСІ комірки батчу — місячні колонки інших місяців.
        /// </summary>
        public bool InstancePeriodGoverns => OwnPeriodWritten || (ColumnPeriods.Count == 0 && AnnualPeriods.Count == 0);

        /// <summary>
        /// Q-17: ключі періодів календаря року, агрегат яких керує дозволеними комірками батчу (введені не-місячні
        /// стовпці таблиці «місяці в колонках», <see cref="EditDecision.AnnualPeriods"/>). Порожньо — прапор
        /// вимкнено чи таких комірок немає.
        /// </summary>
        public SortedSet<int> AnnualPeriods { get; } = [];

        /// <summary>
        /// ✎ B134 (D-457 п.3): нові рядки батчу таблиці Q-17 створюються в якорі й усіх наявних екземплярах року — тут ці
        /// екземпляри (за зростанням періоду, з екземпляром запиту й лінивим якорем); <c>null</c> — дзеркалення немає
        /// (прапор вимкнено, таблиця не «місяці в колонках», копія аркуша, нових рядків немає). Ставиться під блокуванням
        /// структури (<see cref="PrepareRowMirrorAsync"/>), скидається на кожній спробі транзакції.
        /// </summary>
        public List<TableInstanceRef>? MirrorInstances { get; set; }

        /// <summary>✎ B134: екземпляр якоря року (стеля <c>MaxDynamicRows</c> — за ним); <c>null</c> — дзеркалення немає.</summary>
        public TableInstanceRef? MirrorAnchor { get; set; }

        /// <summary>AN-142: у батчі є річна комірка НЕ-текстового якоря (чи новий рядок) — агрегат аркушів замикає її повністю.</summary>
        public bool AnnualNumericWritten { get; set; }

        /// <summary>AN-142: усі річні комірки батчу — текст якоря; поданий (не затверджений) аркуш їх не замикає.</summary>
        public bool AnnualTextOnly => AnnualPeriods.Count > 0 && !AnnualNumericWritten;

        /// <summary>AN-142: колонки текстових комірок якоря - їхні правки не ставлять перерахунок.</summary>
        public HashSet<int> AnnualTextColumns { get; } = [];

        /// <summary>
        /// ✎ B79: у батчі є комірка загального стовпця, від якого залежать розрахунки місяців
        /// (<see cref="EditDecision.DependentInput"/>): під блокуваннями аркушів року затверджений місяць відхиляє запис
        /// (<see cref="DependentMonthsRule"/>), поданий — ні.
        /// </summary>
        public bool DependentInputWritten { get; set; }

        /// <summary>
        /// Approvals older than the row of EVERY shared cell of the batch (<see cref="EditDecision.ApprovedBeforeRow"/>): only
        /// these do not refuse the write under the locks. <c>null</c> — no shared cell seen yet.
        /// </summary>
        public HashSet<(int SheetDefId, int Period)>? ApprovedBeforeRows { get; set; }

        /// <summary>
        /// ✎ B79 (квіз 16.11): ІНШІ аркуші, чиї формули читають записані стовпці з залежними, — їхні місяці року запис бере
        /// під спільні замки в каноничному порядку (<see cref="DependentReaderLocks"/>) і повторює правило.
        /// </summary>
        public HashSet<DependentReaderSheet> DependentReaderSheets { get; } = [];

        /// <summary>
        /// ✎ D-461: комірки батчу <c>(RowKey, ColumnDefId)</c>, писати які дозволено САМЕ як ручне значення замість
        /// формули (<see cref="EditDecision.ViaFormulaOverride"/>). Наповнює <c>CheckAccess</c>.
        /// </summary>
        public HashSet<(string RowKey, int ColumnDefId)> OverrideCells { get; } = [];

        /// <summary>✎ D-461: план ручних значень/повернень формули; <c>null</c> — у батчі їх немає.</summary>
        public FormulaOverridePlan? OverridePlan { get; set; }

        /// <summary>
        /// Rule (h): ids of permit-type Lookup columns of the table (target is a permit type header or a permit group);
        /// <c>null</c> until first asked (<see cref="PermitColumnIdsAsync"/>).
        /// </summary>
        public IReadOnlySet<int>? PermitColumnIds { get; set; }
    }

    /// <summary>Розподіл змін по upsert/delete разом із супутнім станом.</summary>
    /// <param name="Upserts">Комірки для запису або оновлення.</param>
    /// <param name="Deletes">Комірки для видалення.</param>
    /// <param name="Touched">Рядки, яким треба підняти <c>ModifiedAt</c>.</param>
    /// <param name="RowKeyById">Зворотна мапа <c>TableRow.Id</c> → <c>RowKey</c>.</param>
    /// <param name="ExpectedRowVersions">
    /// <c>TableRow.Id</c> → <c>baseVersion</c>, заявлена клієнтом. Їде в
    /// сховище, щоб звірка версії сталася ТИМ САМИМ запитом, що й запис
    /// (<see cref="CellChangeSet.ExpectedRowVersions"/>).
    /// </param>
    /// <param name="NewRowVersions">
    /// <c>TableRow.Id</c> → нова версія після запису — те, що повернуло сховище
    /// (<see cref="ICellStore.ApplyAsync"/>); <c>null</c> до запису.
    /// </param>
    /// <param name="Routed">
    /// Q-17: насіння перерахунку по фізичних екземплярах, коли частину комірок записано власникам; <c>null</c> —
    /// маршрутизації не було (насіння з <c>Upserts</c>/<c>Deletes</c>).
    /// </param>
    /// <param name="NewRowIds">
    /// ✎ B131: справжні <c>TableRow.Id</c> рядків, створених цим батчем (після <see cref="WithRealRowIds"/>); <c>null</c>
    /// — нових рядків немає або ще не створені. Насіння «новий рядок × колонка з дефолтом» (D-491).
    /// </param>
    private sealed record CellChangeLists(
        List<CellRecord> Upserts,
        List<CellAddress> Deletes,
        List<long> Touched,
        Dictionary<long, string> RowKeyById,
        Dictionary<long, string> ExpectedRowVersions,
        IReadOnlyDictionary<long, string>? NewRowVersions = null,
        IReadOnlyList<RecalcGroup>? Routed = null,
        IReadOnlyList<long>? NewRowIds = null);

    /// <summary>
    /// Розв'язує особу користувача, структуру таблиці зі знімка метаданих і
    /// поточний стан рядків — усе, без чого решта кроків не може почати
    /// вирішувати.
    /// </summary>
    private async Task<RequestContext> LoadContextAsync(
        PatchCellsRequest request, TableInstanceRef? resolvedInstance, CancellationToken ct)
    {
        var userId = ResolveUserId();

        // 1. Структура зі знімка метаданих — без звернення до БД (D-16).
        //    Потрібна, щоб резолвити коди колонок у ColumnDefId; вигадувати
        //    їх не можна, це частина первинного ключа комірки.
        //
        // ⚠ `WR-04` п. 2: контролер уже розв'язав екземпляр (перевіряючи його
        // належність документу з URL) і передає його сюди — другий такий самий
        // запит був зайвим. Викликачі поза HTTP (`ExcelImporter`) передають
        // `null`, і тоді екземпляр розв'язується тут, як і раніше.
        //
        // ⛔ Переданий екземпляр мусить бути ТИМ, про який запит: інакше права
        // й структура рахувалися б для одного екземпляра, а запис ішов би в
        // інший. Розбіжність — помилка викликача, не користувача.
        if (resolvedInstance is not null && resolvedInstance.TableInstanceId != request.TableInstanceId)
        {
            throw new ArgumentException(
                $"Розв'язаний екземпляр {resolvedInstance.TableInstanceId} не збігається із запитом {request.TableInstanceId}.",
                nameof(resolvedInstance));
        }

        var instance = resolvedInstance
                       ?? await rowStore.ResolveTableInstanceAsync(request.TableInstanceId, ct).ConfigureAwait(false);

        var profile = await EnsureDocumentReadableAsync(userId, instance.DocumentId, ct).ConfigureAwait(false);

        // ⛔ D-6: схована від читача таблиця для нього НЕ ІСНУЄ — 404 ДО будь-якої відмови, що називає її
        // (409 `ECR-ROW-0409` із кодом таблиці й RowMode, період екземпляра, версії).
        await DocumentVisibility
            .RequireTableVisibleAsync(
                access, profile, instance, ct)
            .ConfigureAwait(false);
        EnsureAddressMatches(request, instance);

        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);

        // 2. Поточний стан рядків — ОДИН запит на батч, не на рядок.
        //
        // ⚠ `WR-04` п. 3: версії й ідентифікатори — одним читанням. Доти це
        // були два запити з однаковим предикатом (`GetRowVersionsAsync` +
        // `GetRowIdsAsync`).
        var rows = await rowStore.GetRowsAsync(request.TableInstanceId, new PeriodKey(request.PeriodKey), ct)
            .ConfigureAwait(false);

        return BuildContext(request, userId, profile, instance, snapshot, rows);
    }

    /// <summary>Автор запису; анонім — відмова.</summary>
    private int ResolveUserId()
    {
        // ⛔ Кожна відмова цього обробника несе `messageKey` — ключ каталогу
        // `sys_ecr.UiString`, який резолвить
        // `ExceptionHandlingMiddleware.ResolveGenericMessageAsync` мовою
        // користувача (`Q-314`). Українське речення поруч ЛИШАЄТЬСЯ: воно —
        // запасний варіант, коли ключа в каталозі немає, і саме його бачить
        // журнал сервера. Мови продукту — `en`/`ru`/`kz`, української серед
        // них немає, тож без ключа `Detail` їхав двомовним поруч із уже
        // локалізованим `Title` (`D-95`).
        //
        // ⚠ Ключі мають СУФІКС (`err.<код>.<що саме>`), а не форму рівно
        // `err.<код>`: останню читає `LocalizedTitleAsync` для ЗАГОЛОВКА, і
        // збіг зробив би заголовок і подробицю одним і тим самим реченням,
        // надрукованим двічі. Суфікс потрібен і сам по собі — на одному коді
        // тут висить до трьох різних відмов (`ECR-ROW-0409`).
        //
        // ⚠ Числа їдуть у `Details` РЯДКАМИ: `ResolveGenericMessageAsync`
        // підставляє лише поля типу `string` (решта — структура для клієнта,
        // не текст), тож `int` тихо лишився б незаміненим плейсхолдером.
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401",
                         "Анонімний запит не може змінювати дані.",
                         new Dictionary<string, object?>
                         {
                             ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite",
                         });

        return userId;
    }

    /// <summary>Профіль прав автора; документ, якого він не бачить, — «не знайдено».</summary>
    private async Task<AccessProfile> EnsureDocumentReadableAsync(int userId, long documentId, CancellationToken ct)
    {
        // ⛔ Видимість документа — ПЕРШОЮ, до будь-якої відмови, що щось
        // розповідає про таблицю (V-02). Далі по шляху відмови називають ключі
        // наявних рядків (`ECR-ROW-0409`), версії й чужі значення
        // (`ECR-CELL-0409`), період екземпляра — і все це раніше діставалося
        // користувачеві із забороною на проєкт, бо права на комірки
        // перевірялися лише ПІСЛЯ них і лише для непорожнього батчу.
        //
        // ⚠ Відповідь — та сама, що й на читання (`GET /documents/{id}`): 404,
        // а не 403. Різниця між «заборонено» і «не знайдено» сама була б
        // відомістю про те, що документ існує.
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        await RequireDocumentReadableAsync(profile, documentId, ct).ConfigureAwait(false);
        return profile;
    }

    /// <summary>
    /// Видимість документа для вже побудованого профілю (<see cref="EnsureDocumentReadableAsync"/>; пакет — раз на
    /// документ).
    /// </summary>
    /// <param name="profile">Профіль автора.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="known">
    /// ✎ D-603 (пакет): рішення про читання, уже отримане пакетом (<see cref="IAccessDecisionService.CanReadDocumentsAsync"/>);
    /// <c>null</c> — спитати тут.
    /// </param>
    private async Task RequireDocumentReadableAsync(
        AccessProfile profile, long documentId, CancellationToken ct, EditDecision? known = null)
    {
        if (known is { } decision)
        {
            // Та сама відмова, що й у DocumentVisibility.RequireVisibleAsync: невидимий — 404.
            if (!decision.IsAllowed)
            {
                throw DocumentVisibility.NotFound(documentId);
            }

            if (!profile.IsIntegrationWriter)
            {
                await DocumentVisibility.RequirePermissionAsync(access, profile, documentId, "Document.View", ct)
                    .ConfigureAwait(false);
            }

            return;
        }

        // ⛔ PT-8: той самий вхід, що й на читанні зрізу (`GetTableSliceHandler`): видимість документа
        // (невидимий — 404) І право Document.View у його проєкті (видимий без права — 403). Без права
        // запис проходив за самим грантом, а відмови `ECR-ROW-0409`/`ECR-CELL-0409` нижче віддавали
        // ключі рядків і чужі значення тому, кому читання заборонене.
        //
        // ⚠ Системний записувач збору (`IsIntegrationWriter`, профіль фонової задачі — людина його отримати не може,
        // `ICurrentUser`) прав ролей не має взагалі: для нього лишається перевірка видимості, як доти.
        if (profile.IsIntegrationWriter)
        {
            await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);
            return;
        }

        await DocumentVisibility
            .RequireVisibleAsync(access, profile, documentId, "Document.View", ct)
            .ConfigureAwait(false);
    }

    /// <summary>The period of the request is the period of the table instance, and the version the page shows is its version (F381).</summary>
    private static void EnsureAddressMatches(PatchCellsRequest request, TableInstanceRef instance)
    {
        // ⛔ Період із ТІЛА звіряється з періодом екземпляра таблиці
        // (`DIRECTIVE-14-ARCH.md`, `DAT-04`). Не звірявся ніде: розбіжність
        // доїжджала до порушення зовнішнього ключа, і назовні виходив голий
        // `500` — помилка в запиті виглядала як збій сервера, а клієнт не мав
        // чого розрізняти (`02-contracts.md` §7).
        //
        // ⚠ Перевірка ТУТ, а не в `CellsController`, хоч директива називає
        // контролер: обробника кличе не лише HTTP (`ExcelImporter.ApplyAsync`
        // ходить у нього напряму), а екземпляр таблиці належить рівно одному
        // періоду. У контролері правило захищало б один шлях із двох.
        //
        // ⚠ Випадок не теоретичний: період і аркуш живуть в адресі
        // (`ФВ-14.29`), тож застаріла вкладка з попереднім періодом надсилає
        // рівно таку пару.
        if (instance.PeriodKey != request.PeriodKey)
        {
            throw new BusinessRuleException(
                // ФВ-1.11: порушення меж періоду документа — `ECR-PRD-0422` на всіх
                // шляхах (раніше тут був `ECR-REQ-0422`; D-223 переглянуто).
                ErrorCodes.PeriodOutOfProject,
                $"Період {request.PeriodKey} не збігається з періодом {instance.PeriodKey} екземпляра таблиці {request.TableInstanceId}.",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["messageKey"] = "err.ECR-PRD-0422.periodMismatch",
                    ["periodKey"] = request.PeriodKey.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["expectedPeriodKey"] = instance.PeriodKey.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["tableInstanceId"] = request.TableInstanceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        DocumentStructure.EnsureShown(request.TemplateVersionId, instance.TemplateVersionId, instance.DocumentId);
    }

    /// <summary>
    /// Контекст запиту з уже прочитаних особи, екземпляра, знімка метаданих і
    /// живих рядків — без звернень до бази.
    /// </summary>
    private static RequestContext BuildContext(
        PatchCellsRequest request,
        int userId,
        AccessProfile profile,
        TableInstanceRef instance,
        TemplateVersionSnapshot snapshot,
        IReadOnlyList<RowState> rows)
    {
        var periodKey = new PeriodKey(request.PeriodKey);

        var table = snapshot.Sheets
            .SelectMany(sh => sh.Tables)
            .FirstOrDefault(t => t.Id == instance.TableDefId)
            // ✎ 2026-09-25 (B-14, Documents+Reporting+Projects+Units+Localization
            // зріз): ДО цього коментар тут пояснював, чому кидок лишається БЕЗ
            // `messageKey` — «неможливо потрапити діями оператора, адресований
            // тому, хто читає журнал сервера». Рішення мало сенс 2026-09-18,
            // коли ключа під цей факт не існувало. Відтоді
            // `err.ECR-TMPL-0404.table` заведений (`ColumnDefHandlers.FindTable`,
            // 2026-09-23) і вже показується операторові в аналогічних ситуаціях
            // («таблиці з таким Id немає в цій версії») — той самий факт,
            // незалежно від шляху (правило 2 рецепту). Тримати цей один випадок
            // без ключа означало б не «безпечніше», а лише непослідовно: та сама
            // фраза локалізована в одному обробнику й ні — у сусідньому.
            ?? throw new NotFoundException(
                "ECR-TMPL-0404", $"Table {instance.TableDefId} is not in the structure of version {instance.TemplateVersionId}.",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.table",
                    ["tableDefId"] = instance.TableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["versionId"] = instance.TemplateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        // ⚠ У мапі — сам ColumnDef, а не лише Id. Значення розбирається за
        // ОГОЛОШЕНИМ типом колонки: через HTTP усе приходить JsonElement-ом, і
        // здогадка за виглядом значення клала число в текст, а ідентифікатор
        // запису довідника — у ValueNumeric (`A7-01`).
        //
        // ⛔ Мапа будується ЛИШЕ з колонок ЦІЄЇ таблиці. Код колонки унікальний
        // у межах таблиці, а не версії шаблону: у реальному шаблоні дев'яносто
        // таблиць, і `C2` є майже в кожній. До `A7-27` тут стояло групування
        // по всій версії з `g.First()` — тобто код резолвився в колонку
        // ВИПАДКОВОЇ таблиці.
        //
        // ⚠ Дані від цього НЕ псувалися, і це заслуга схеми, а не коду:
        // `FK_CellValue_Column` складений (`D-84`) —
        // `(TableDefId, ColumnDefId) → cfg.ColumnDef (TableDefId, Id)`, — тому
        // комірка з колонкою чужої таблиці відхиляється базою. Дефект давав
        // відмову запису, а не тихий запис не туди.
        //
        // ⛔ Саме тому цей ключ не можна спрощувати до `ColumnDefId`: він
        // єдиний, хто ловить помилку адресації, і зробив це раніше за будь-який
        // тест.
        var columnDefs = snapshot.ColumnsById.Values
            .Where(c => c.TableDefId == instance.TableDefId)
            .ToDictionary(c => c.Code, StringComparer.Ordinal);

        var columns = columnDefs.ToDictionary(p => p.Key, p => p.Value.Id, StringComparer.Ordinal);

        var versions = rows.ToDictionary(r => r.RowKey, r => r.RowVersion, StringComparer.Ordinal);
        var rowIds = rows.ToDictionary(r => r.RowKey, r => r.Id, StringComparer.Ordinal);

        // 3. Створення і оновлення розділяються за BaseVersion (R-B2):
        //    null означає намір СТВОРИТИ рядок, а не «мені байдуже до версії».
        var creations = request.Rows.Where(r => r.BaseVersion is null).ToList();
        //
        // ⛔ Оновлення без жодної комірки — не оновлення (V-02): прав на нього
        // перевірити нема на чому (адрес немає), а `BuildCellChanges`
        // однаково «торкнувся» б рядка й документа. Такий рядок просто не
        // входить у батч.
        var updates = request.Rows.Where(r => r.BaseVersion is not null && r.Cells is { Count: > 0 }).ToList();

        return new RequestContext(
            periodKey, userId, profile, instance, snapshot, table, columnDefs, columns, versions, rowIds, creations, updates);
    }

    /// <summary>
    /// Перевіряє намір створення рядків проти режиму таблиці (Fixed/Dynamic),
    /// стелі динамічних рядків і дублікатів ключа зі станом, що вже є в БД.
    /// </summary>
    private static void EnforceRowCreationRules(RequestContext context)
    {
        var table = context.Table;
        var creations = context.Creations;

        // ⛔ Q-148 (аудит, узгодження шляхів запису). До цього PATCH /cells
        // створював рядок БУДЬ-ЯКИМ ключем у БУДЬ-ЯКОМУ режимі — той самий
        // намір, що POST /rows законно відхиляв (`CreateRowHandler`:
        // `ECR-ROW-0409`, RowMode). Два шляхи запису в ту саму таблицю давали
        // протилежні відповіді на те саме питання.
        //
        // ⚠ Рішення людини — «вужче формулювання»: не заборонити створення в
        // Fixed цілком (це зробило б таблицю незаповнюваною до `W8`), а
        // дозволити ЛИШЕ матеріалізацію шаблонного рядка (ключ є в
        // `snapshot.RowsByKey`) і заборонити вигаданий ключ. Після `W8`
        // (`MaterializeFixedRowsAsync`) фіксовані рядки й так заводяться при
        // відкритті періоду — тож на практиці цей шлях або відхиляє вигаданий
        // ключ, або впаде нижче на «рядок уже існує»; про запас лишається
        // безпечним, якщо матеріалізація колись відстане від відкриття.
        if (creations.Count > 0 && !table.AllowsDynamicRows)
        {
            var invalidKeys = creations
                .Where(r => !context.Snapshot.RowsByKey.ContainsKey((context.Instance.TableDefId, r.RowKey)))
                .Select(r => r.RowKey)
                .ToList();

            if (invalidKeys.Count > 0)
            {
                throw new BusinessRuleException(
                    "ECR-ROW-0409",
                    $"Таблиця {table.Code} має RowMode = {table.RowMode}: рядки задані шаблоном, "
                    + $"довільний ключ не приймається. Неприпустимі ключі: {string.Join(", ", invalidKeys)}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-ROW-0409.fixedRowMode",
                        ["tableCode"] = table.Code,
                        ["tableName"] = table.NameL10n,
                        ["rowMode"] = table.RowMode.ToString(),
                        // ⚠ Самі ключі лишаються СПИСКОМ і в шаблон каталогу не
                        // підставляються: перелік довільної довжини в реченні
                        // читається гірше за той самий перелік, який клієнт
                        // отримує структурою і показує списком.
                        ["rowKeys"] = invalidKeys,
                    });
            }
        }

        var duplicates = creations.Where(r => context.Versions.ContainsKey(r.RowKey)).Select(r => r.RowKey).ToList();
        if (duplicates.Count > 0)
        {
            throw new BusinessRuleException(
                "ECR-ROW-0409",
                $"Рядки з такими ключами вже існують: {string.Join(", ", duplicates)}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-ROW-0409.rowKeysExist",
                    ["rowKeys"] = duplicates,
                });
        }
    }

    /// <summary>The limit of rows of the table, for the rows the write really creates.</summary>
    /// <remarks>F110: after <see cref="ClearedOnlyRows"/> is known: a clearing in a full table adds no row.</remarks>
    private static void EnforceRowLimit(RequestContext context)
    {
        // ⛔ Та сама знахідка Q-148: `MaxDynamicRows` перевіряв лише
        // `CreateRowHandler`, і той самий стелю можна було обійти пакетним
        // записом через PATCH.
        //
        // ⚠ Тут — лише ШВИДКИЙ шлях (без транзакції, під RCSI). Гарантію дає
        // повторна перевірка під винятковим блокуванням аркуша
        // (<see cref="EnsureRowLimitUnderLockAsync"/>, `C3b`).
        if (CreatesRowsUnderCeiling(context))
        {
            CheckRowLimit(context, context.RowIds.Count);
        }
    }

    /// <summary>
    /// Відмова «батч перевищив би <c>MaxDynamicRows</c>» — одна форма для
    /// швидкого шляху й для перевірки під блокуванням.
    /// </summary>
    private static BusinessRuleException DynamicRowLimitExceeded(TableDef table, int existing, int adding, int maxRows)
        => new(
            "ECR-ROW-0409",
            $"Створення {adding} рядків перевищило б межу динамічних рядків таблиці "
            + $"{table.Code}: {existing} наявних + {adding} нових > {maxRows}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ROW-0409.dynamicRowLimit",
                ["tableCode"] = table.Code,
                ["tableName"] = table.NameL10n,
                ["existing"] = existing.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["adding"] = adding.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["max"] = maxRows.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    /// <summary>Перевіряє версії рядків, що оновлюються, проти поточного стану.</summary>
    /// <remarks>
    /// ⛔ Це ШВИДКИЙ ШЛЯХ, а не гарантія. Порівняння відбувається в пам'яті C#
    /// і за багато кроків до запису — між ним і <see cref="PersistChangesAsync"/>
    /// чужий батч встигає закомітитись цілком. Саме тому окрема, АТОМАРНА
    /// звірка живе всередині транзакції запису
    /// (<see cref="CellChangeSet.ExpectedRowVersions"/>); доки її не було, цей
    /// метод створював враження оптимістичного блокування, не даючи його.
    ///
    /// ⚠ Цінність саме тут — у ПОВНОТІ відповіді: перелічуються ВСІ розбіжні
    /// рядки з ключем, колонкою і чинною версією, чого запит-захоплення
    /// (`UPDATE … WHERE RowVersion = …`) сказати вже не може.
    /// </remarks>
    private async Task EnsureNoVersionConflictsAsync(RequestContext context, CancellationToken ct)
    {
        // 4. Конфлікти версій. Збираємо ВСІ, а не падаємо на першому:
        //    користувач має побачити повну картину розбіжностей.
        var stale = new List<StaleCell>();
        foreach (var row in context.Updates)
        {
            if (!context.Versions.TryGetValue(row.RowKey, out var current))
            {
                // Рядка немає взагалі: ані значення, ані автора назвати нема
                // звідки — і саме тому всі три поля лишаються `null`.
                stale.Add(new StaleCell(row.RowKey, "*", null, string.Empty, null, null));
                continue;
            }

            // ⚠ L6-13: версія — Base64 (`Convert.ToBase64String(rowversion)`), а
            // Base64 розрізняє регістр: `Ordinal`, а не `OrdinalIgnoreCase`.
            if (string.Equals(current, row.BaseVersion, StringComparison.Ordinal))
            {
                continue;
            }

            // ⚠ `TryGetValue`, а не `ColumnDefIdOf`: невідомий код колонки — це
            // `ECR-CELL-0422` нижче по шляху, і перетворювати відмову версії на
            // відмову структури тут означало б назвати користувачеві не ту
            // причину. Без ідентифікатора комірка просто лишається без
            // подробиць — рядок конфлікту від цього не зникає.
            var rowId = context.RowIds.TryGetValue(row.RowKey, out var id) ? id : (long?)null;

            foreach (var cell in row.Cells)
            {
                var columnDefId = context.Columns.TryGetValue(cell.ColumnCode, out var column)
                    ? column
                    : (int?)null;

                stale.Add(new StaleCell(row.RowKey, cell.ColumnCode, cell.Value, current, rowId, columnDefId));
            }
        }

        if (stale.Count == 0)
        {
            return;
        }

        // ⚠ Стеля подробиць. Понад неї — лічильник, а не мовчання: користувач
        // має знати, що перелік обрізано (`BE-06`).
        var shown = stale.Count > MaxConflictDetails ? stale.GetRange(0, MaxConflictDetails) : stale;

        // ⛔ Рядки рахуються по ПОВНОМУ переліку, а не по показаному: «рядків із
        // розбіжністю — 100» на батчі з трьохсот було б неправдою саме в тому
        // числі, яке користувач побачить першим.
        var staleRows = stale.Select(c => c.RowKey).Distinct(StringComparer.Ordinal).Count();

        throw new ConcurrencyConflictException(
            "ECR-CELL-0409",
            $"Батч відхилено: рядків із розбіжністю версії — {staleRows}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CELL-0409.batchStale",
                ["rowCount"] = staleRows.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["conflicts"] = await DescribeConflictsAsync(context, shown, ct).ConfigureAwait(false),

                // ⚠ Рядком, як і решта чисел у `Details`: підстановку в шаблон
                // каталогу `ResolveGenericMessageAsync` робить лише для полів
                // типу `string` (див. коментар у `LoadContextAsync`).
                [MoreConflictsDetail] = (stale.Count - shown.Count)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    /// <summary>
    /// Дочитує до переліку розбіжностей те, чого в пам'яті обробника немає:
    /// чинне значення комірки, автора й момент останньої зміни (<c>BE-06</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Два ДОДАТКОВІ запити, і обидва — ЛИШЕ на шляху відмови. Гарячий шлях
    /// (батч без конфлікту) сюди не заходить узагалі, тож бюджет запису
    /// «p95 300 мс на 100 комірок» не зачеплено жодним читанням.
    ///
    /// ⛔ Чому ДВА, а не «нуль, бо значення вже в пам'яті», як припускає
    /// директива. Обробник дістає з рядків рівно ВЕРСІЇ:
    /// <c>IRowStore.GetRowVersionsAsync</c> повертає <c>RowKey → RowVersion</c>
    /// (`IRowStore.cs:43-44`), і саме її результат лежить у
    /// <c>RequestContext.Versions</c> (`LoadContextAsync`, `:278`). Значень
    /// комірок у пам'яті НЕМАЄ — єдине читання значень
    /// (<see cref="ReadPreviousValuesAsync"/>) відбувається на багато кроків
    /// ПІЗНІШЕ й лише для комірок, які батч записує, тобто на шляху конфлікту не
    /// виконується ніколи. Тягти значення в кожен <c>GetRowVersionsAsync</c>
    /// заради відмови означало б платити зрізом на КОЖНОМУ успішному записі.
    ///
    /// ⚠ Вікно журналу — 13 місяців, те саме, що стеля історії однієї комірки в
    /// `BE-03`. Воно обов'язкове (інакше засічка пробиває всі партиції), а
    /// коротше вікно мовчки лишало б без автора саме той випадок, який до
    /// конфлікту й призводить найчастіше: вкладку, відкриту давно.
    ///
    /// ⛔ S6 (ФВ-6.6): перевірка версії йде ДО перевірки прав
    /// (<see cref="EnsureAccessAsync"/>), тож у батчі може стояти колонка, якої
    /// автор не бачить. Для неї чинне значення, автор і момент зміни НЕ
    /// дочитуються — рядок конфлікту лишається, але без подробиць, як у
    /// колонки, чий код не резолвиться: інакше застарілий <c>baseVersion</c>
    /// був би оракулом значення прихованої колонки. Межі читання питаються
    /// лише тут, на шляху відмови.
    /// </remarks>
    private async Task<List<CellConflictDto>> DescribeConflictsAsync(
        RequestContext context, IReadOnlyList<StaleCell> stale, CancellationToken ct)
    {
        // A cell of another month is read where it lies: at the address of the opened month there is nothing, and the user
        // would be shown "empty" instead of the value he is about to overwrite.
        var owners = await OwnersOfAsync(context, stale, ct).ConfigureAwait(false);
        CellAddress At(long rowId, int columnDefId)
            => owners.GetValueOrDefault((rowId, columnDefId), new CellAddress(context.PeriodKey, rowId, columnDefId));

        if (stale.Any(cell => cell.ColumnDefId is not null))
        {
            var scope = await access.ReadScopeAsync(context.Profile, context.Instance.DocumentId, ct).ConfigureAwait(false);
            stale = [.. stale.Select(cell => cell.ColumnDefId is { } columnDefId
                                             && !scope.InPeriod(At(cell.TableRowId ?? 0, columnDefId).PeriodKey).CanReadColumn(columnDefId)
                ? cell with { ColumnDefId = null }
                : cell)];
        }

        var addressable = stale
            .Where(cell => cell.TableRowId is not null && cell.ColumnDefId is not null)
            .Select(cell => (TableRowId: cell.TableRowId!.Value, ColumnDefId: cell.ColumnDefId!.Value))
            .Distinct()
            .ToList();

        var values = new Dictionary<CellAddress, CellValueData>();
        var lastChanges = new Dictionary<(long TableRowId, int ColumnDefId), LastCellChange>();

        if (addressable.Count > 0)
        {
            var stored = await cellStore
                .ReadCellsAsync([.. addressable.Select(c => At(c.TableRowId, c.ColumnDefId)).Distinct()], ct)
                .ConfigureAwait(false);

            var last = await auditReader
                .ReadLastChangesAsync(
                    context.Instance.DocumentId,
                    [.. addressable.Select(c => (At(c.TableRowId, c.ColumnDefId).TableRowId, c.ColumnDefId)).Distinct()],
                    clock.UtcNow.AddMonths(-ConflictAuditWindowMonths),
                    ct)
                .ConfigureAwait(false);

            // Back to the addresses of the opened month - the ones the rest of this list speaks in.
            foreach (var (rowId, columnDefId) in addressable)
            {
                var at = At(rowId, columnDefId);
                if (stored.TryGetValue(at, out var value))
                {
                    values[new CellAddress(context.PeriodKey, rowId, columnDefId)] = value;
                }

                if (last.TryGetValue((at.TableRowId, columnDefId), out var change))
                {
                    lastChanges[(rowId, columnDefId)] = change;
                }
            }
        }

        return [.. stale.Select(cell => Describe(context, cell, values, lastChanges))];
    }

    /// <summary>Один рядок переліку розбіжностей.</summary>
    private static CellConflictDto Describe(
        RequestContext context,
        StaleCell cell,
        Dictionary<CellAddress, CellValueData> values,
        Dictionary<(long TableRowId, int ColumnDefId), LastCellChange> lastChanges)
    {
        if (cell.TableRowId is not { } rowId || cell.ColumnDefId is not { } columnDefId)
        {
            return new CellConflictDto(
                cell.RowKey, cell.ColumnCode, cell.YourValue,
                TheirValue: null, TheirUser: null, TheirOrigin: null, TheirChangedAt: null,
                cell.CurrentVersion);
        }

        var theirValue = values.TryGetValue(new CellAddress(context.PeriodKey, rowId, columnDefId), out var stored)
            ? Scalar(stored)
            : null;

        if (!lastChanges.TryGetValue((rowId, columnDefId), out var last))
        {
            // Значення є, автора у вікні журналу немає — і це чесно `null`, а не
            // «система»: «ніхто не міняв у вікні» і «змінила машина» — різні
            // твердження.
            return new CellConflictDto(
                cell.RowKey, cell.ColumnCode, cell.YourValue, theirValue,
                TheirUser: null, TheirOrigin: null, TheirChangedAt: null, cell.CurrentVersion);
        }

        // ⛔ Не людина — і імені людини тут бути не може. Перерахунок теж несе
        // `ChangedByUserId` (той, хто його запустив), і підставити його ім'я
        // означало б сказати «Серікбаєв змінив 12.40» про число, яке порахувала
        // формула. ⚠ Імпорт книги (`Import`, `ImportOverwrite`) — навпаки, число
        // ввела й застосувала людина, і «system» тут ховав би автора (AN-115).
        var byPerson = CellChangeOrigins.IsHuman(last.Origin);

        return new CellConflictDto(
            cell.RowKey,
            cell.ColumnCode,
            cell.YourValue,
            theirValue,
            byPerson ? last.ChangedByDisplayName : SystemUser,
            last.Origin,
            last.ChangedAt,
            cell.CurrentVersion);
    }

    /// <summary>Значення комірки як скаляр для відповіді клієнтові.</summary>
    /// <remarks>
    /// ⚠ Не <see cref="Describe(CellValueData)"/>: той віддає ТЕКСТ для журналу,
    /// а тут число має лишитися числом. Діалог конфлікту ставить чуже значення
    /// поруч зі своїм, і «12.40» рядком проти <c>12.4</c> числом читалося б як
    /// ще одна розбіжність.
    ///
    /// ⚠ Явна порожнеча (<c>IsEmpty</c>) — це <c>null</c>: комірку свідомо
    /// лишили порожньою, і показувати замість неї нуль означало б підмінити
    /// намір значенням.
    /// </remarks>
    private static object? Scalar(CellValueData value)
    {
        if (value.IsEmpty)
        {
            return null;
        }

        if (value.ValueNumeric is { } number)
        {
            return number;
        }

        if (value.ValueString is { } text)
        {
            return text;
        }

        if (value.ValueBool is { } flag)
        {
            return flag;
        }

        if (value.ValueDate is { } date)
        {
            return date;
        }

        if (value.ValueRegistryEntryId is { } entryId)
        {
            return entryId;
        }

        return value.ValueUnitId;
    }

    /// <summary>Комірка, чия версія рядка розійшлася, до дочитування подробиць.</summary>
    /// <param name="RowKey">Ключ рядка.</param>
    /// <param name="ColumnCode">Код колонки; <c>*</c> — розійшовся весь рядок.</param>
    /// <param name="YourValue">Що надіслав автор батчу.</param>
    /// <param name="CurrentVersion">Чинна версія рядка.</param>
    /// <param name="TableRowId">Рядок у БД; <c>null</c> — його немає.</param>
    /// <param name="ColumnDefId">Колонка в БД; <c>null</c> — код не резолвиться.</param>
    private sealed record StaleCell(
        string RowKey,
        string ColumnCode,
        object? YourValue,
        string CurrentVersion,
        long? TableRowId,
        int? ColumnDefId);

    /// <summary>
    /// Права — ОДНИМ викликом на зріз і ОДНИМ на створювані рядки. Поштучна
    /// перевірка комірок не вкладається в бюджет 300 мс.
    /// </summary>
    /// <remarks>
    /// ⛔ Створення і оновлення питаються ОКРЕМО, і це не симетрія заради
    /// симетрії. Рішення зрізу ключуються <c>CellAddress</c>, у якій є
    /// <c>RowId</c>; у рядка, якого ще немає, його немає — тож
    /// <c>updates</c> і <c>creations</c> принципово не вміщаються в один
    /// запит. Саме тут і був дефект: адреси збиралися лише з <c>updates</c>,
    /// на батчі з самих створень <c>addresses.Count == 0</c>, і ВЕСЬ блок
    /// прав пропускався. Запис у ЗАКРИТИЙ період віддавав <c>200</c> і клав
    /// значення в базу.
    /// </remarks>
    private async Task EnsureAccessAsync(PatchCellsRequest request, RequestContext context, CancellationToken ct)
    {
        var addresses = AccessAddresses(context);

        // ⛔ `DIRECTIVE-14-ARCH.md`, `WR-03`. `CanEditSliceAsync` рахує
        // рішення на ВЕСЬ зріз (rows × columns), а тут потрібні лише
        // адреси батчу — `CanEditCellsAsync` фільтрує рядки за
        // `PeriodKey` і `Id IN (…)` і рахує рішення лише на них.
        var decisions = addresses.Count == 0
            ? null
            : await access
                .CanEditCellsAsync(context.Profile, request.TableInstanceId, context.PeriodKey, addresses, ct)
                .ConfigureAwait(false);

        var newRows = context.Creations.Count == 0
            ? null
            : await access
                .CanCreateRowsAsync(
                    context.Profile, request.TableInstanceId, context.Creations.Select(r => r.RowKey).ToList(), ct)
                .ConfigureAwait(false);

        CheckAccess(request, context, addresses, decisions, newRows);
    }

    /// <summary>Адреси наявних рядків батчу, на які питаються права.</summary>
    private static List<CellAddress> AccessAddresses(RequestContext context)
    {
        var addresses = new List<CellAddress>();
        foreach (var row in context.Updates)
        {
            if (!context.RowIds.TryGetValue(row.RowKey, out var rowId))
            {
                continue;
            }
            foreach (var cell in row.Cells)
            {
                addresses.Add(new CellAddress(context.PeriodKey, rowId, ColumnDefIdOf(context.Columns, cell.ColumnCode)));
            }
        }

        return addresses;
    }

    /// <summary>
    /// P2-A: чий період керує дозволеною коміркою — екземпляра (<c>OwnPeriodWritten</c>) чи місячної колонки іншого
    /// місяця (<c>ColumnPeriods</c>).
    /// </summary>
    private static void NoteGoverningPeriod(RequestContext context, EditDecision decision)
    {
        if (decision.NewRowMonths is { } newRowMonths)
        {
            context.IntegrationNewRowMonths.UnionWith(newRowMonths);
            context.DependentReaderSheets.UnionWith(decision.DependentReaderSheets ?? []);
        }

        if (decision.IntegrationMonths is { } months)
        {
            (months.Shared ? context.IntegrationSharedMonths : context.IntegrationOwnerMonths).UnionWith(months.Periods);
            context.DependentReaderSheets.UnionWith(decision.DependentReaderSheets ?? []);
            if (months.Shared)
            {
                var readers = (decision.DependentReaderSheets ?? []).Select(r => r.SheetDefId).ToHashSet();
                if (!context.IntegrationShared.Exists(s => ReferenceEquals(s.OlderApprovals, decision.ApprovedBeforeRow) && s.Readers.SetEquals(readers)))
                {
                    context.IntegrationShared.Add((readers, decision.ApprovedBeforeRow));
                }
            }
        }

        if (decision.AnnualPeriods is { } annualPeriods)
        {
            context.AnnualPeriods.UnionWith(annualPeriods);
        }
        else if (decision.ColumnPeriod is { } columnPeriod && columnPeriod != context.PeriodKey.Value)
        {
            context.ColumnPeriods.Add(columnPeriod);
        }
        else
        {
            context.OwnPeriodWritten = true;
        }
    }

    /// <summary>
    /// AN-142: річна комірка - текст якоря (<see cref="EditDecision.AnnualTextOnly"/>) чи ні. Нова комірка нового рядка
    /// текстом не вважається: створення рядка поданий аркуш не пропускає ніколи.
    /// </summary>
    private static void NoteAnnualText(RequestContext context, EditDecision decision, int columnDefId, bool creation)
    {
        if (decision.AnnualPeriods is null)
        {
            return;
        }

        // ✎ B79: стовпець із залежними розрахунками — поза річним агрегатом: його під блокуванням судить правило
        // залежних місяців. Перерахунок ставиться як для будь-якої правки (це не «текст якоря»).
        // fx-shared-value-edit-in-approved-month: any shared value - a month approved between the decision and the locks
        // refuses the write (the same check under the locks of the year that B79 runs for columns with dependents).
        context.DependentInputWritten |= decision.SharedYearInput;
        if (decision.SharedYearInput)
        {
            if (context.ApprovedBeforeRows is null)
            {
                context.ApprovedBeforeRows = [.. decision.ApprovedBeforeRow ?? new HashSet<(int, int)>()];
            }
            else
            {
                context.ApprovedBeforeRows.IntersectWith(decision.ApprovedBeforeRow ?? new HashSet<(int, int)>());
            }
        }

        if (decision.DependentInput)
        {
            // ✎ Квіз 16.11: власні затверджені місяці під замком перевіряються, лише коли стовпець читає формула цього ж
            // аркуша (читачі лише на інших аркушах — рішення поза транзакцією, `sheets` відмови).
            context.DependentInputWritten |= !decision.DependentOnlyOtherSheets;
            context.DependentReaderSheets.UnionWith(decision.DependentReaderSheets ?? []);
            return;
        }

        if (decision.AnnualTextOnly && !creation)
        {
            // Перерахунок пропускається лише коли поблажка справді спрацювала (аркуш Submitted).
            if (decision.AnnualTextRelaxed)
            {
                context.AnnualTextColumns.Add(columnDefId);
            }
        }
        else
        {
            context.AnnualNumericWritten = true;
        }
    }

    /// <summary>
    /// Рішення про права на батч — однакове для поштучного й книжкового шляху;
    /// відсутнє рішення — відмова.
    /// </summary>
    private void CheckAccess(
        PatchCellsRequest request,
        RequestContext context,
        List<CellAddress> addresses,
        IReadOnlyDictionary<CellAddress, EditDecision>? decisions,
        IReadOnlyDictionary<string, NewRowAccess>? newRows)
    {
        var denied = new List<EditDecision>();

        // ⛔ `ФВ-2.16`, `AllowWithConfirmation`: дозволені комірки, правку яких
        // людина мусить підтвердити. Доти підтвердження жило ЛИШЕ в діалозі
        // клієнта (`DocumentGrid.onBeforeEdit`), а сервер про нього не питав —
        // вставка, протягування чи прямий `PATCH` писали такі комірки мовчки.
        var needsConfirmation = 0;

        if (addresses.Count > 0)
        {
            decisions ??= new Dictionary<CellAddress, EditDecision>();
            Dictionary<long, string>? rowKeyById = null;

            // Перевіряємо лише ті адреси, які справді змінюються: рішення
            // приходять лише на них, але явний цикл (а не голе "усе allowed")
            // лишається — щоб не загубити перевірку `IsAllowed` нижче.
            //
            // ⛔ Немає рішення — ВІДМОВА, так само як для створень нижче
            // (`DIRECTIVE-14-ARCH.md`, `DAT-04`; `S-15` частини 1). Тут стояло
            // `decisions.TryGetValue(a, out var d) && !d.IsAllowed`: адреса,
            // якої обчислювач не повернув, ПРОХОДИЛА як дозволена — тобто в
            // одному методі жили дві протилежні політики замовчування, і
            // небезпечніша з них припадала на оновлення, тобто на гарячий шлях.
            //
            // ⚠ Мовчазна відсутність рішення — не теоретична: рядок,
            // створений паралельним запитом між читаннями, у словник не
            // потрапляє.
            foreach (var address in addresses)
            {
                if (!decisions.TryGetValue(address, out var decision))
                {
                    denied.Add(EditDecision.Deny(
                        EditDenyReason.NoGrant,
                        $"Рішення про доступ на комірку рядка {address.TableRowId} не отримано."));
                    continue;
                }

                if (!decision.IsAllowed)
                {
                    denied.Add(decision);
                }
                else if (decision.RequiresConfirmation)
                {
                    needsConfirmation++;
                }
                else if (decision.OutOfWindowMark)
                {
                    context.OutOfWindow.Add(address);
                }

                if (decision.IsAllowed)
                {
                    NoteGoverningPeriod(context, decision);
                    NoteAnnualText(context, decision, address.ColumnDefId, creation: false);
                }

                if (decision.IsAllowed && decision.ViaAssignment)
                {
                    context.LiftedColumns.Add(address.ColumnDefId);
                }

                if (decision.IsAllowed && decision.AssignmentsPresent)
                {
                    context.AssignmentsPresent = true;
                }

                if (decision.IsAllowed && decision.ViaFormulaOverride)
                {
                    rowKeyById ??= context.RowIds.ToDictionary(p => p.Value, p => p.Key);
                    if (rowKeyById.TryGetValue(address.TableRowId, out var overrideRowKey))
                    {
                        NoteFormulaOverride(context, decision, overrideRowKey, address.ColumnDefId);
                    }
                }
            }
        }

        if (context.Creations.Count > 0)
        {
            newRows ??= new Dictionary<string, NewRowAccess>();
            var ownMonthApproved = 0;
            var yearly = IsYearly(context);
            (SortedSet<int> Months, List<string> RowKeys) approvedValues = ([], []);

            foreach (var row in context.Creations)
            {
                // ⛔ Немає рішення — ВІДМОВА. Служба зобов'язана відповісти на
                // кожен запитаний ключ, і протилежне замовчування («рішення
                // немає, отже можна») — це той самий дефект, лише переписаний
                // акуратніше.
                if (!newRows.TryGetValue(row.RowKey, out var allowed))
                {
                    denied.Add(EditDecision.Deny(
                        EditDenyReason.NoGrant,
                        $"Рішення про доступ на рядок {row.RowKey} не отримано."));
                    continue;
                }

                if (!allowed.Row.IsAllowed)
                {
                    denied.Add(allowed.Row);
                    continue;
                }

                // P2-A: сам новий рядок належить періоду екземпляра.
                // ✎ D-474: у маршрутизованій таблиці («місяці в колонках», Q-17) склад рядків спільний на рік — рішення на
                // рядок несе `AnnualPeriods` (`AccessDecisionService.NewRowDecisions`), і під блокуванням створенням керує
                // річний агрегат статусів аркуша, як у `CreateRowHandler`, а не статус аркуша ЯКОРЯ. Створення не є
                // «текстом якоря» (AN-142): поданий агрегат його не пропускає.
                if (allowed.Row.AnnualPeriods is { Count: > 0 } rowAnnual)
                {
                    context.AnnualPeriods.UnionWith(rowAnnual);
                    context.AnnualNumericWritten = true;
                }
                else
                {
                    context.OwnPeriodWritten = true;
                }

                // ⚠ Колонки перевіряються ОКРЕМО від рядка: грант оголошується
                // в тому числі на колонку (`ResourceKind.Column`), тож «писати
                // в цю таблицю можна» і «писати в цю колонку можна» — різні
                // відповіді, і друга потрібна саме там, де рядок створюють.
                foreach (var cell in row.Cells)
                {
                    var columnDefId = ColumnDefIdOf(context.Columns, cell.ColumnCode);

                    // ⛔ L6-13: немає рішення на колонку — ВІДМОВА, як і для адрес
                    // оновлення вище. Доти тут жила третя, протилежна політика
                    // («рішення немає, отже можна»): `TryGetValue && !IsAllowed`.
                    if (!allowed.Columns.TryGetValue(columnDefId, out var decision))
                    {
                        denied.Add(EditDecision.Deny(
                            EditDenyReason.NoGrant,
                            $"Рішення про доступ на колонку {cell.ColumnCode} нового рядка {row.RowKey} не отримано."));
                    }
                    else if (!decision.IsAllowed)
                    {
                        denied.Add(decision);

                        // R4: a value of an approved month in a new row of a year table: of the month on the screen, and in a
                        // yearly version, whose page shows all the months, of any.
                        if (decision is { Reason: EditDenyReason.DocumentApproved, AnnualPeriods: null }
                            && allowed.Row.AnnualPeriods is { Count: > 0 }
                            && (decision.ColumnPeriod ?? context.PeriodKey.Value) is var month
                            && (yearly || month == context.PeriodKey.Value))
                        {
                            ownMonthApproved++;
                            approvedValues.Months.Add(month);
                            if (approvedValues.RowKeys.Count == 0 || approvedValues.RowKeys[^1] != row.RowKey)
                            {
                                approvedValues.RowKeys.Add(row.RowKey);
                            }
                        }
                    }
                    else if (decision.RequiresConfirmation)
                    {
                        needsConfirmation++;
                    }

                    if (decision.IsAllowed)
                    {
                        NoteGoverningPeriod(context, decision);
                        NoteAnnualText(context, decision, columnDefId, creation: true);
                    }

                    if (decision.IsAllowed && decision.ViaAssignment)
                    {
                        context.LiftedColumns.Add(columnDefId);
                    }

                    if (decision.IsAllowed && decision.AssignmentsPresent)
                    {
                        context.AssignmentsPresent = true;
                    }

                    NoteFormulaOverride(context, decision, row.RowKey, columnDefId);
                }
            }

            if (ownMonthApproved > 0 && ownMonthApproved == denied.Count)
            {
                throw yearly ? NewRowValuesOfApprovedMonths(context, approvedValues) : NewRowsOfApprovedMonth(context);
            }
        }

        if (denied.Count > 0)
        {
            var first = denied[0];

            // ✎ B79: відмова через затверджені місяці несе їхній перелік (`months`) — клієнт пропонує повернути саме їх.
            if (first.Reason == EditDenyReason.DependentMonthsLocked)
            {
                var locked = denied.Where(d => d.Reason == EditDenyReason.DependentMonthsLocked).ToList();
                var months = new SortedSet<int>(locked.SelectMany(d => d.BlockingMonths ?? []));

                // ✎ B79 (квіз 16.11): і аркуші-читачі з місяцями — об'єднання по всіх відхилених комірках батчу.
                var sheets = locked
                    .SelectMany(d => d.BlockingSheets ?? [])
                    .GroupBy(b => (b.SheetDefId, b.SheetCode))
                    .OrderBy(g => g.Key.SheetCode, StringComparer.Ordinal)
                    .Select(g => new DependentMonthsBlock(
                        g.Key.SheetDefId, g.Key.SheetCode, [.. g.SelectMany(b => b.Months).Distinct().Order()]))
                    .ToList();

                throw DependentMonthsRule.Denied(denied.Count, months, sheets);
            }

            throw new AccessDeniedException(
                "ECR-ACCS-0403",
                $"Заборонених комірок у батчі: {denied.Count}. Причина першої: {first.Reason}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-ACCS-0403.deniedCells",
                    ["deniedCount"] = denied.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    // ⚠ У шаблон каталогу йде `reason` (ім'я `EditDenyReason`),
                    // а НЕ `detail`: подробиця рішення сама буває готовим
                    // українським реченням, і підставити її означало б лише
                    // перенести двомовність усередину локалізованого тексту.
                    //
                    // ⛔ B-06: і в подробицях ключа `detail` теж НЕМАЄ. Він
                    // лягав у `problem+json` другим `detail` поруч зі
                    // стандартним, і клієнт читав саме його — українське
                    // речення `first.Detail` замість локалізованого тексту.
                    // Речення лишається в журналі сервера через `.Message`.
                    ["reason"] = first.Reason.ToString(),
                });
        }

        EnsureConfirmed(request, needsConfirmation);
    }

    /// <summary>Причина відмови батчу без підтвердження — у <c>Details.reason</c>.</summary>
    private const string ConfirmationRequiredReason = "ConfirmationRequired";

    /// <summary>
    /// Відхиляє ЦІЛИЙ батч правки людини, у якому є комірки
    /// <c>AllowWithConfirmation</c>, якщо підтвердження не надіслано
    /// (<c>ФВ-2.16</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Перевірка на СЕРВЕРІ, а не лише в діалозі: інакше діалог обходиться
    /// прямим запитом або будь-яким шляхом клієнта, який про нього забув (саме
    /// так і було з вставкою та протягуванням).
    ///
    /// ⚠ Лише для <c>UserEdit</c>. Підтвердження — дія людини; системні
    /// походження (<c>Import</c>, <c>Integration</c>) кличуть обробник поза
    /// HTTP, і їм нема кого питати. Через HTTP інше походження заявити не можна
    /// (<see cref="CellChangeOrigins.RequireClientOrigin"/>), тож обійти
    /// перевірку, підписавшись системою, клієнт не може.
    ///
    /// ⚠ Код — наявний <c>ECR-ACCS-0403</c>: це відмова доступу до комірки, як
    /// і <c>deniedCells</c>; розрізняє їх <c>messageKey</c> і <c>reason</c>.
    /// Порядок — ПІСЛЯ жорстких заборон: комірка, якої писати не можна взагалі,
    /// важливіша за ту, яку можна з підтвердженням.
    /// </remarks>
    private static void EnsureConfirmed(PatchCellsRequest request, int needsConfirmation)
    {
        if (needsConfirmation == 0
            || request.Confirmed == true
            || !string.Equals(request.Origin, UserEditOrigin, StringComparison.Ordinal))
        {
            return;
        }

        throw new AccessDeniedException(
            "ECR-ACCS-0403",
            $"Комірок, що вимагають підтвердження, у батчі: {needsConfirmation}; підтвердження не надіслано.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.confirmationRequired",
                ["confirmationCount"] = needsConfirmation.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["reason"] = ConfirmationRequiredReason,
            });
    }

    /// <summary>
    /// Розкладка на три операції (R-B4): значення → upsert, value = null →
    /// delete, isEmpty → upsert з IsEmpty = 1. Поле, ВІДСУТНЄ в запиті, сюди
    /// не потрапляє взагалі — саме тому «не чіпати» і «стерти» лишаються
    /// різними намірами.
    /// </summary>
    /// <remarks>
    /// ⛔ `DAT-04` п. 1. Тут-таки раніше СТВОРЮВАЛИСЯ нові рядки
    /// (<c>rowStore.CreateRowsAsync</c> із власним автокомітним
    /// <c>SaveChangesAsync</c>) — ДО валідації, до обов'язкових входів, до
    /// перевірки посилань і поза транзакцією запису. Будь-яка відмова батчу,
    /// що створює рядок (<c>ECR-CELL-0422</c>, <c>ECR-CALC-0437</c>,
    /// <c>ECR-CELL-4223</c>, <c>ECR-CELL-0409</c> зі сховища), давала клієнтові
    /// відмову, а в <c>doc.TableRow</c> лишала порожній рядок-сироту; повтор
    /// того самого батчу падав уже на <c>ECR-ROW-0409</c>.
    ///
    /// ⚠ Тепер нові рядки адресуються тимчасовими від'ємними ідентифікаторами
    /// (<see cref="PlaceholderRowId"/>): уся перевірка працює з адресами так
    /// само, як і з наявними рядками, а справжні <c>TableRow.Id</c> підставляє
    /// <see cref="MaterializeNewRowsAsync"/> — всередині транзакції запису.
    /// Від'ємні — бо <c>doc.TableRowSeq</c> видає лише додатні, і сплутати
    /// тимчасову адресу зі справжньою неможливо.
    /// </remarks>
    /// <param name="context">Контекст запиту.</param>
    /// <param name="culture">
    /// Культура розбору числа, що прийшло текстом, — за мовою користувача
    /// (рішення 2026-09-29, <c>NumberCulture</c>).
    /// </param>
    private static CellChangeLists BuildCellChanges(RequestContext context, System.Globalization.CultureInfo culture)
    {
        var upserts = new List<CellRecord>();
        var deletes = new List<CellAddress>();
        var touched = new List<long>();

        // ⛔ Заявлена клієнтом версія збирається ТУТ і їде далі в сховище, бо
        // порівняння у <see cref="EnsureNoVersionConflictsAsync"/> саме по собі
        // нічого не гарантує: воно робиться в пам'яті C# і ЗАДОВГО до запису.
        // Між ним і `PersistChangesAsync` чужий батч встигає закомітитись
        // цілком — це і був тихий lost update, через який обидва аналітики
        // діставали `200`, а перша правка зникала без сліду.
        var expectedRowVersions = new Dictionary<long, string>();

        // ⛔ Зворотна мапа `TableRow.Id` → `RowKey` збирається ТУТ, а не в
        // аудиті: рядок, який щойно створили, у `rowIds` не потрапляє ніколи
        // (та мапа прочитана до вставки), а саме його ключ і треба записати.
        // До цього аудит писав `RowKey: string.Empty` на кожному записі —
        // тобто колонка, заведена «щоб журнал читався без join», не давала
        // жодної адреси, і за журналом неможливо було сказати, ЯКИЙ рядок
        // змінили (директива №09 `W8` п.4).
        var rowKeyById = context.RowIds.ToDictionary(pair => pair.Value, pair => pair.Key);

        // ⚠ Порядок розбору значень лишається тим самим, що й до `DAT-04`:
        // спершу нові рядки, потім наявні — тож і перша відмова батчу та сама.
        if (context.Creations.Count > 0)
        {
            EnsureCreationValuesReadable(context.Creations, context.ColumnDefs, culture, context.OverrideCells);

            for (var i = 0; i < context.Creations.Count; i++)
            {
                var row = context.Creations[i];
                var id = PlaceholderRowId(i);
                touched.Add(id);
                rowKeyById[id] = row.RowKey;
                Distribute(row, id, context.PeriodKey, context.ColumnDefs, context.Instance.TableDefId, upserts, deletes, culture,
                    context.OverrideCells);
            }
        }

        foreach (var row in context.Updates)
        {
            if (!context.RowIds.TryGetValue(row.RowKey, out var id))
            {
                continue;
            }
            touched.Add(id);

            // ⚠ `BaseVersion` тут не може бути null за побудовою: `Updates` —
            // це рівно ті рядки, які `LoadContextAsync` відібрав за
            // `BaseVersion is not null` (null означає намір СТВОРИТИ, R-B2).
            expectedRowVersions[id] = row.BaseVersion!;
            Distribute(row, id, context.PeriodKey, context.ColumnDefs, context.Instance.TableDefId, upserts, deletes, culture,
                context.OverrideCells);
        }

        return new CellChangeLists(upserts, deletes, touched, rowKeyById, expectedRowVersions);
    }

    /// <summary>
    /// Тимчасовий ідентифікатор <paramref name="creationIndex"/>-го нового рядка
    /// батчу — до того, як рядок з'явиться в базі (`DAT-04` п. 1).
    /// </summary>
    private static long PlaceholderRowId(int creationIndex) => -(creationIndex + 1L);

    /// <summary>Чи адреса вказує на рядок, якого в базі ще немає.</summary>
    private static bool IsPlaceholder(long rowId) => rowId < 0;

    /// <summary>
    /// Створює нові рядки батчу і повертає зміни, у яких тимчасові адреси
    /// замінено справжніми <c>TableRow.Id</c>. Кличеться ЛИШЕ всередині
    /// транзакції запису.
    /// </summary>
    /// <remarks>
    /// ⛔ `DAT-04` п. 1: рядки створюються тією самою транзакцією, що й
    /// значення, аудит і «дотик» документа, — після всіх відмов, які можна
    /// дати без <c>rowId</c>. <c>RowStore.CreateRowsAsync</c> робить власний
    /// <c>SaveChangesAsync</c>, але через той самий <c>DbContext</c>, тож він
    /// ПРИЄДНУЄТЬСЯ до відкритої транзакції, а не комітить сам. Відкат батчу
    /// (конфлікт версії зі сховища, закритий аркуш) тепер відкочує і рядки.
    ///
    /// ⛔ Q-164 (аудит фази 2, продуктивність): ОДИН пакетний виклик на весь
    /// батч, а не <c>CreateRowAsync</c> у циклі — той коштував двох походів у
    /// базу НА КОЖЕН новий рядок.
    ///
    /// ⚠ Результат — НОВИЙ набір списків, а вхідний <paramref name="planned"/>
    /// не змінюється: стратегія повторів (<c>EnableRetryOnFailure</c>) може
    /// виконати замикання транзакції вдруге, і друга спроба мусить знову
    /// бачити тимчасові адреси, а не вже підмінені першою.
    /// </remarks>
    private async Task<CellChangeLists> MaterializeNewRowsAsync(
        PatchCellsRequest request, RequestContext context, CellChangeLists planned, DateTime now, CancellationToken ct)
    {
        if (context.Creations.Count == 0)
        {
            return planned;
        }

        // F110: a source that takes its numbers back creates no row; the number goes from the month that keeps it.
        var clearedOnly = context.ClearedOnly;
        var creations = RowsToCreate(context);
        if (creations.Count == 0)
        {
            return WithRealRowIds(context, planned, [], clearedOnly);
        }

        // ✎ B134 (D-457 п.3): таблиця Q-17 — рядки в якорі й усіх наявних екземплярах року, як POST rows.
        if (context.MirrorInstances is { } mirror)
        {
            var (ownIds, mirrored) = await CreateMirroredRowsAsync(
                    request, context, creations, mirror, now, ct)
                .ConfigureAwait(false);
            await WriteRowAuditAsync(mirrored, ct).ConfigureAwait(false);
            return WithRealRowIds(context, planned, ownIds, clearedOnly);
        }

        var newIds = await rowStore
            .CreateRowsAsync(
                request.TableInstanceId, context.PeriodKey,
                [.. creations.Select(row => RowKey.Create(row.RowKey))], ordinal: 0, ct)
            .ConfigureAwait(false);

        // ⛔ Журнал рядків — у ЦІЙ транзакції (відкат батчу забирає й «додано рядок»).
        await WriteRowAuditAsync(
            RowAddedRecords(
                request, context.Instance, context.PeriodKey, creations, newIds, context.UserId, now,
                AuditCorrelationId()),
            ct).ConfigureAwait(false);

        return WithRealRowIds(context, planned, newIds, clearedOnly);
    }

    /// <summary>
    /// F110: the missing rows of the batch in which a source only clears cells. They are not created: the row would be one more empty
    /// line on the page of the month and in the export, and it holds nothing to clear.
    /// </summary>
    /// <remarks>
    /// Only of an integration: a person who saves an empty row has added it on purpose. A row without any cell is created as before.
    /// </remarks>
    /// <returns>Placeholder ids; the clearings keep them as their address until the routing has found the month that keeps the number.</returns>
    private static HashSet<long> ClearedOnlyRows(PatchCellsRequest request, RequestContext context, CellChangeLists planned)
    {
        if (request.Origin != CellChangeOrigins.Integration || context.Creations.Count == 0)
        {
            return [];
        }

        var cleared = planned.Deletes.Select(d => d.TableRowId).Where(IsPlaceholder).ToHashSet();
        cleared.ExceptWith(planned.Upserts.Select(u => u.Address.TableRowId));
        return cleared;
    }

    /// <summary>F110: the missing rows the write really creates.</summary>
    private static List<PatchRow> RowsToCreate(RequestContext context)
        => context.ClearedOnly.Count == 0
            ? context.Creations
            : [.. context.Creations.Where((_, i) => !context.ClearedOnly.Contains(PlaceholderRowId(i)))];

    /// <summary>F110: without the clearings of rows that were not created and whose number no other month keeps.</summary>
    private static CellChangeLists WithoutAbsentRows(CellChangeLists changes)
        => changes.Deletes.Any(d => IsPlaceholder(d.TableRowId))
            ? changes with { Deletes = [.. changes.Deletes.Where(d => !IsPlaceholder(d.TableRowId))] }
            : changes;

    /// <summary>Зміни, у яких тимчасові адреси нових рядків замінено справжніми.</summary>
    /// <param name="context">The request.</param>
    /// <param name="planned">The planned changes.</param>
    /// <param name="newIds">Ids of the created rows, in the order of the creations.</param>
    /// <param name="notCreated">Placeholder ids of the rows that were not created (<see cref="ClearedOnlyRows"/>).</param>
    private static CellChangeLists WithRealRowIds(
        RequestContext context, CellChangeLists planned, IReadOnlyList<long> newIds, HashSet<long>? notCreated = null)
    {
        var realIds = new Dictionary<long, long>(context.Creations.Count);
        var created = 0;
        for (var i = 0; i < context.Creations.Count; i++)
        {
            if (notCreated?.Contains(PlaceholderRowId(i)) != true)
            {
                realIds[PlaceholderRowId(i)] = newIds[created++];
            }
        }

        bool Absent(long rowId) => notCreated?.Contains(rowId) == true;
        long Real(long rowId) => IsPlaceholder(rowId) && !Absent(rowId) ? realIds[rowId] : rowId;
        CellAddress RealAddress(CellAddress address) => IsPlaceholder(address.TableRowId)
            ? new CellAddress(address.PeriodKey, Real(address.TableRowId), address.ColumnDefId)
            : address;

        return new CellChangeLists(
            [.. planned.Upserts.Select(u => IsPlaceholder(u.Address.TableRowId)
                ? u with { Address = RealAddress(u.Address) }
                : u)],
            [.. planned.Deletes.Select(RealAddress)],
            [.. planned.Touched.Where(id => !Absent(id)).Select(Real)],
            planned.RowKeyById.ToDictionary(pair => Real(pair.Key), pair => pair.Value),

            // Версії заявляються лише для наявних рядків — підміняти нічого.
            planned.ExpectedRowVersions,
            NewRowIds: newIds);
    }

    /// <summary>
    /// Gate обов'язкових вхідних колонок методології — директива «обов'язкові
    /// вхідні колонки методології», §1.3: рядок, методологію якого вже видно з
    /// прив'язки й правил, не можна зберегти з незаповненим Block-входом.
    /// </summary>
    /// <remarks>
    /// ⛔ Рядок без визначеної методології — поведінка НЕ МІНЯЄТЬСЯ жодного
    /// разу: перевірка виходить одразу, щойно з'ясовується, що таблиця не
    /// прив'язана до жодної методології (найчастіший випадок), без жодного
    /// додаткового читання бази понад одне (<c>GetMethodologyIdsBoundToTableAsync</c>).
    ///
    /// ⛔ Не через <c>Ecr.Calculations.MethodologyResolver</c>: той належить
    /// проєкту, який САМ залежить від <c>Ecr.Application</c> (тут), і
    /// послатися на нього означало б цикл посилань проєктів. Спільний
    /// предикат зіставлення — <see cref="MethodologyRuleMatcher"/> (`Ecr.Domain`,
    /// залежність якого — нуль), яким користуються ОБИДВА боки замість двох
    /// копій логіки. Вибір чинної версії на дату — та сама LINQ-вибірка над
    /// <see cref="MethodologyVersionKey.Currency"/>, що й
    /// <c>MethodologyResolver.ResolveVersionAsync</c>: десяток рядків, не
    /// другий рушій.
    ///
    /// ⚠ Комірки читаються ОДНИМ пакетним запитом на ВЕСЬ батч (усі зачеплені
    /// рядки × усі потрібні колонки), і лише тоді, коли є бодай одна прив'язана
    /// методологія з непорожнім правилом і непорожнім переліком вимог. Без
    /// цього читання неможливо знати, чи заповнена вже збережена (не в ЦЬОМУ
    /// патчі) колонка — перевіряється UNION бази й поточної правки, як вимагає
    /// директива, а не сам лише патч.
    /// </remarks>
    /// <param name="context">Контекст запиту.</param>
    /// <param name="changes">Зміни батчу.</param>
    /// <param name="origin">
    /// Походження батчу. ⛔ F1-01 (аудит 9): блокує лише батч ЛЮДИНИ
    /// (<see cref="CellChangeOrigins.IsHuman"/>); для інтеграції вимога лишається попередженням.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="memo">✎ D-603: спільне на виклик (пакет) — прив'язки таблиці раз на таблицю; <c>null</c> — без нього.</param>
    private async Task<List<Validation.ValidationMessage>> EnforceRequiredInputsAsync(
        RequestContext context, CellChangeLists changes, string? origin, CancellationToken ct, BatchMemo? memo = null)
    {
        var messages = new List<Validation.ValidationMessage>();

        if (changes.Touched.Count == 0)
        {
            return messages;
        }

        // ✎ D-603 (пакет): прив'язки таблиці — раз на таблицю пакета.
        var methodologyIds = memo is null
            ? await methodologies.GetMethodologyIdsBoundToTableAsync(context.Instance.TableDefId, ct).ConfigureAwait(false)
            : await memo.MethodologyIdsAsync(methodologies, context.Instance.TableDefId, ct).ConfigureAwait(false);

        // ✎ R3 F2 (AC-6/AC-5): правило таблиці з обов'язковим статусом — відповідь PATCH несе позначку «Required» статусу
        // рядка з даними одразу (без Refresh); подання блокує, збереження — ні.
        var statusRule = rowExclusion is null
            ? null
            : await rowExclusion.TableRuleAsync(context.Instance.TemplateVersionId, context.Instance.TableDefId, ct).ConfigureAwait(false)
                is { StatusRequired: true } required ? required : null;

        if (methodologyIds.Count == 0 && statusRule is null)
        {
            return messages;
        }

        var bounds = methodologyIds.Count == 0
            ? null
            : await periods
                .FindPeriodBoundsAsync(context.Instance.DocumentId, context.PeriodKey.Value, ct)
                .ConfigureAwait(false);

        // ⚡ Усі прив'язані методології — пакетом (≤ 4 звернення на запис), а не 3-5 звернень на КОЖНУ методологію
        // (Land, T3_00: 15 із ~36 звернень одного PATCH). Вибір версії й порядок — ті самі.
        var applicable = bounds is null
            ? []
            : await ResolveApplicableAsync(
                    methodologyIds, bounds.PeriodEnd, context.Instance.TemplateVersionId, context.Instance.TableDefId, ct)
                .ConfigureAwait(false);

        if (applicable.Count == 0 && statusRule is null)
        {
            return messages;
        }

        var dataColumns = statusRule is null ? [] : RowStatusRequirement.DataColumns(context.Table, statusRule.StatusColumnDefId);
        List<int> neededColumnIds =
        [
            .. RequiredInputColumnIds(applicable)
                .Concat(statusRule is null ? [] : [statusRule.StatusColumnDefId, .. dataColumns])
                .Distinct(),
        ];
        var addresses = RequiredInputAddresses(context, changes, neededColumnIds);

        // ✎ Q-17: таблиця «місяці в колонках» у не-власному періоді — базовий стан ЛОГІЧНИЙ (як у сітці); адреси
        // власників читаються тим самим пакетним запитом. Маршрутизація вимкнена — план null, читання як було.
        var ownerPlan = await PlanOwnerBaselineAsync(
                [(context, changes, neededColumnIds)], ct)
            .ConfigureAwait(false);

        var baseline = await ReadRequiredInputBaselineAsync(addresses, ownerPlan, ct).ConfigureAwait(false);

        return EvaluateRequiredInputs(
            context, changes, applicable, baseline, origin, currentUser.Language, statusRule, dataColumns);
    }

    /// <summary>
    /// Колонки для зіставлення правил (<c>MatchJson</c>) і перевірки вимог,
    /// разом — щоб прочитати їх ОДНИМ пакетним запитом на всі рядки батчу.
    /// </summary>
    private static List<int> RequiredInputColumnIds(IReadOnlyList<ApplicableMethodology> applicable)
        => MethodologyRequiredInputs.ColumnIds(applicable);

    /// <summary>Збережені комірки, без яких не видно, чи заповнено вхід методології.</summary>
    private static List<CellAddress> RequiredInputAddresses(
        RequestContext context, CellChangeLists changes, IReadOnlyList<int> neededColumnIds)
    {
        // ⚠ Нові рядки (тимчасові від'ємні адреси, `DAT-04` п. 1) у базі ще не
        // існують — питати про них сховище нема сенсу: їхній стан — це рівно
        // те, що несе сам батч.
        return (
            from rowId in changes.Touched
            where !IsPlaceholder(rowId)
            from columnId in neededColumnIds
            select new CellAddress(context.PeriodKey, rowId, columnId))
            .ToList();
    }

    /// <summary>
    /// Вимоги методологій до рядків батчу над UNION бази й поточної правки —
    /// без звернень до бази.
    /// </summary>
    private static List<Validation.ValidationMessage> EvaluateRequiredInputs(
        RequestContext context,
        CellChangeLists changes,
        IReadOnlyList<ApplicableMethodology> applicable,
        IReadOnlyDictionary<CellAddress, CellValueData> baseline,
        string? origin,
        string? language,
        TableRowExclusionRule? statusRule = null,
        IReadOnlyList<int>? dataColumns = null)
    {
        // ⛔ F1-01 (аудит 9): вимога методології — вимога до ЛЮДИНИ, яка зберігає рядок.
        // Інтеграція ручних входів не заповнює й не заповнить; блок на її батчі
        // (`MaterializeCollectedDataJob` пише всі поля сутності в таблиці одним батчем)
        // означав, що жодне число з PI не лягає в таблицю, доки людина не заповнить ручну
        // колонку, а задача падає без повтору. Для системного походження — попередження,
        // для людини правило не змінюється: її наступна правка рядка так само впреться в
        // незаповнений вхід.
        var humanBatch = CellChangeOrigins.IsHuman(origin);

        var messages = new List<Validation.ValidationMessage>();
        var neededColumnIds = RequiredInputColumnIds(applicable);

        var patchByRow = changes.Upserts
            .GroupBy(u => u.Address.TableRowId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(u => u.Address.ColumnDefId, u => u.Value));
        var deletedByRow = changes.Deletes
            .GroupBy(d => d.TableRowId)
            .ToDictionary(g => g.Key, g => g.Select(d => d.ColumnDefId).ToHashSet());
        var totals = Recalculation.FormulaOutputs.TotalsOfRows(context.Table);

        foreach (var rowId in changes.Touched)
        {
            string? ValueOf(int columnId)
            {
                if (deletedByRow.TryGetValue(rowId, out var deleted) && deleted.Contains(columnId))
                {
                    return null;
                }

                if (patchByRow.TryGetValue(rowId, out var patched)
                    && patched.TryGetValue(columnId, out var patchedValue))
                {
                    return Text(patchedValue);
                }

                return baseline.TryGetValue(new CellAddress(context.PeriodKey, rowId, columnId), out var stored)
                    ? Text(stored)
                    : null;
            }

            var rowKey = changes.RowKeyById.GetValueOrDefault(rowId, string.Empty);

            // ✎ 25.11: вимога заповнена і тоді, коли запису комірки немає, а читання підставить дефолт (C-5, B175) —
            // як у сітці й формулах. Явна порожнеча (запис IsEmpty чи стирання в цьому батчі) дефолту не має.
            bool IsFilled(int columnId)
                => ValueOf(columnId) is not null
                   || totals(rowKey, columnId)
                   || (!(deletedByRow.TryGetValue(rowId, out var cleared) && cleared.Contains(columnId))
                       && !(patchByRow.TryGetValue(rowId, out var written) && written.ContainsKey(columnId))
                       && !baseline.ContainsKey(new CellAddress(context.PeriodKey, rowId, columnId))
                       && Recalculation.ColumnDefaultValues.HasEffectiveDefault(context.Table, rowKey, columnId));
            // ✎ R3 F1 (Q1): запис комірки є (у батчі записано або в базі) — дефолт статусу (B175) не підставляється.
            // ✎ R3 F2 (AC-11): стирання в цьому батчі (value = null → DELETE рядка doc.CellValue) = «запису немає»: після
            // коміту читання зрізу розрахунку підставить дефолт (RUNNING), тож ворота бачать те саме.
            bool IsStored(int columnId)
                => !(deletedByRow.TryGetValue(rowId, out var erased) && erased.Contains(columnId))
                   && ((patchByRow.TryGetValue(rowId, out var put) && put.ContainsKey(columnId))
                       || baseline.ContainsKey(new CellAddress(context.PeriodKey, rowId, columnId)));
            var missing = MethodologyRequiredInputs.EvaluateRow(
                applicable, neededColumnIds, ValueOf, IsFilled, humanBatch, rowKey: rowKey, isStored: IsStored);

            // ✎ R3 F2 (AC-6/AC-5): статус правила таблиці обов'язковий у рядку з ВВЕДЕНИМИ даними — позначка у відповіді PATCH.
            if (statusRule is not null
                && RowStatusRequirement.IsMissing(
                    statusRule, context.Table, rowKey, dataColumns ?? [],
                    c => ValueOf(c) is not null && !IsCalculatedValue(c),
                    ValueOf(statusRule.StatusColumnDefId),
                    IsStored(statusRule.StatusColumnDefId)))
            {
                missing.StatusMissing = (statusRule.StatusColumnDefId, humanBatch);
            }

            bool IsCalculatedValue(int columnId)
                => !(patchByRow.TryGetValue(rowId, out var p) && p.ContainsKey(columnId))
                   && baseline.TryGetValue(new CellAddress(context.PeriodKey, rowId, columnId), out var b) && b.IsCalculated;
            messages.AddRange(missing.Messages(context.Instance.TableDefId, context.Snapshot.ColumnsById, rowKey, language));
        }

        return messages;
    }

    /// <summary>Чинні методології таблиці з вимогами (D-577: сам вибір — <see cref="MethodologyRequiredInputs"/>).</summary>
    private async Task<ApplicableMethodology?> ResolveApplicableAsync(
        int methodologyId, DateOnly onDate, int templateVersionId, int tableDefId, CancellationToken ct)
        => (await ResolveApplicableAsync([methodologyId], onDate, templateVersionId, tableDefId, ct)
            .ConfigureAwait(false)).FirstOrDefault();

    /// <summary>Те саме для кількох методологій — пакетом (<see cref="MethodologyRequiredInputs.ResolveAsync"/>).</summary>
    private async Task<List<ApplicableMethodology>> ResolveApplicableAsync(
        IReadOnlyList<int> methodologyIds, DateOnly onDate, int templateVersionId, int tableDefId, CancellationToken ct)
    {
        // ✎ Рішення координатора 27.11: вимоги лише до колонок цієї таблиці (знімок версії — з пам'яті, без звернення до бази).
        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == tableDefId);
        return await new MethodologyRequiredInputs(methodologies, columnMapper, rowExclusion)
            .ResolveAsync(
                methodologyIds, onDate, templateVersionId, tableDefId, ct,
                tableColumns: table?.Columns.Select(c => c.Id).ToHashSet())
            .ConfigureAwait(false);
    }

    // ⚠ Колонки предиката (раніше тут `MatchJsonColumnIds`) беруться з `MethodologyRuleMatcher.ColumnIds` над уже
    // ЛОКАЛІЗОВАНИМ `MatchJson` (C1): зламаний предикат не має жодної потрібної колонки, а не валить обробник.

    /// <summary>Значення комірки як текст (<see cref="MethodologyRequiredInputs.Text"/>).</summary>
    private static string? Text(CellValueData value) => MethodologyRequiredInputs.Text(value);

    /// <summary>
    /// Валідація. ⚠ Блокує запис ЛИШЕ комірковий Error (R-B3, D-90):
    /// заборона зберегти проміжний стан зробила б роботу з великою таблицею
    /// неможливою — користувач заповнює її не за один раз.
    /// </summary>
    /// <remarks>
    /// ⚠ Обов'язкові вхідні колонки методології перевіряються ОКРЕМО від
    /// коміркової/рядкової валідації, а не домішуються в той самий список
    /// перед підрахунком блокуючих: інакше відмова, чия причина —
    /// «методологія рядка не бачить заповненого входу», доїхала б клієнту як
    /// <c>ECR-CELL-0422</c> — той самий код, що й звичайна помилка формату
    /// значення, — і людина шукала б причину не там (директива «обов'язкові
    /// вхідні колонки методології», §1.3).
    ///
    /// ⛔ S6 (ФВ-6.6): повідомлення про колонку, якої користувач НЕ бачить
    /// (правило рядка з ціллю в прихованій колонці, обов'язковий вхід
    /// методології в прихованій колонці), у відповідь не їде — ні в
    /// <c>422</c>, ні в <see cref="PatchCellsResponse.Validation"/>: код
    /// правила, адреса й текст називали б її. Блокування при цьому те саме —
    /// рахується по ВСІХ повідомленнях, тож запис, що порушує правило в
    /// прихованій колонці, так само відхиляється, лише без розкриття.
    /// Лічильники (<c>cellCount</c>, <c>rowCount</c>) — по всіх: відмова вже
    /// каже, що причина є, а число не називає ні колонки, ні значення.
    /// </remarks>
    private async Task<List<Validation.ValidationMessage>> EnsureValidationPassesAsync(
        RequestContext context,
        PatchCellsRequest request,
        CellChangeLists changes,
        IReadOnlyList<Validation.ValidationMessage> requiredInputMessages,
        IReadOnlyDictionary<string, Ecr.Expressions.Evaluation.ExpressionValue> headerValues,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, Ecr.Expressions.Evaluation.ExpressionValue>>? registryFields,
        CancellationToken ct)
    {
        var messages = Validate(
            context.Snapshot, context.Instance.TableDefId, request, changes.Upserts, changes.RowKeyById, headerValues,
            registryFields, address => IsManualOverride(context, changes, address));
        var visible = await VisibleMessagesFilterAsync(
            context, request, messages.Concat(requiredInputMessages), ct).ConfigureAwait(false);

        var blocking = messages.Where(m => m.BlocksSave).ToList();
        if (blocking.Count > 0)
        {
            throw ValidationBlocked(blocking, visible);
        }

        var blockingRequiredInputs = requiredInputMessages.Where(m => m.BlocksSave).ToList();
        if (blockingRequiredInputs.Count > 0)
        {
            var affectedRows = blockingRequiredInputs.Select(m => m.RowKey).Distinct().Count();

            throw new BusinessRuleException(
                "ECR-CALC-0437",
                $"Не заповнено обов'язкові вхідні колонки методології: рядків із помилкою — "
                + $"{affectedRows}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0437.requiredInputs",
                    ["rowCount"] = affectedRows.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["cells"] = blockingRequiredInputs
                        .Where(visible)
                        .Select(m => new { m.RowKey, m.ColumnCode, m.RuleCode, m.Message, m.Methodologies })
                        .ToList(),
                });
        }

        messages.AddRange(requiredInputMessages);

        return messages.Where(visible).ToList();
    }

    /// <summary>
    /// Які повідомлення можна показати автору батчу: ті, що не називають
    /// колонки, якої він не бачить (S6).
    /// </summary>
    /// <remarks>
    /// ⚠ Межі читання (<see cref="IAccessDecisionService.ReadScopeAsync"/>,
    /// одне звернення до бази) питаються ЛИШЕ тоді, коли хоч одне повідомлення
    /// називає колонку, якої батч НЕ пише. Колонку, яку батч пише, користувач
    /// бачить: <see cref="EnsureAccessAsync"/> уже пропустив запис у неї, а
    /// заборона читання забороняє й запис (ФВ-6.6). Тож чистий <c>PATCH</c> і
    /// звичайні коміркові повідомлення не платять жодного звернення
    /// (<c>PatchCellsQueryCountTests</c>, стеля та сама).
    /// </remarks>
    private async Task<Func<Validation.ValidationMessage, bool>> VisibleMessagesFilterAsync(
        RequestContext context,
        PatchCellsRequest request,
        IEnumerable<Validation.ValidationMessage> messages,
        CancellationToken ct)
    {
        var written = request.Rows
            .SelectMany(r => r.Cells)
            .Select(c => c.ColumnCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool Own(Validation.ValidationMessage m) => m.ColumnCode is null || written.Contains(m.ColumnCode);

        if (messages.All(Own))
        {
            return static _ => true;
        }

        var scope = await ReadableColumnsAsync(context, ct).ConfigureAwait(false);
        var tableDefId = context.Instance.TableDefId;

        return m => Own(m) || scope.CanReadAt(tableDefId, m.ColumnCode);
    }

    /// <summary>
    /// Директива registry-lookup, PR A2: комірка <c>Lookup</c> не може
    /// посилатися на запис довідника, якого не існує.
    /// </summary>
    /// <remarks>
    /// ⛔ До цієї перевірки таке значення доходило до
    /// <see cref="IUnitOfWork.SaveChangesAsync"/> і падало сирим порушенням
    /// <c>FK_CellValue_Entry</c> (`Q-222`, `Q-316`) — `500` без коду й тексту,
    /// зрозумілого користувачу. Перевірка ТУТ, ДО запису, дає ту саму чисту
    /// бізнес-помилку, що інші структурні відмови комірки.
    ///
    /// ⚠ Один запит на весь батч (<see cref="IRegistryStore.FindExistingEntryIdsAsync"/>),
    /// а не по одному на комірку: бюджет запису лишається p95 300 мс на
    /// 100 комірок незалежно від того, скільки з них <c>Lookup</c>-типу.
    ///
    /// ⚠ Викликається ПІСЛЯ <see cref="EnsureValidationPassesAsync"/> навмисно:
    /// та перевірка вже гарантує, що <c>Lookup</c>-комірка несе НЕПОРОЖНІЙ
    /// <c>ValueRegistryEntryId</c> (інакше — <c>ECR-CELL-0422</c>) — питати
    /// існування порожнього ідентифікатора немає сенсу.
    /// </remarks>
    /// <exception cref="BusinessRuleException"><c>ECR-CELL-4223</c>.</exception>
    /// <remarks>
    /// ⛔ <c>C7</c>: існування — не єдина умова. Сервер приймав будь-який
    /// ІСНУЮЧИЙ запис, тобто в обхід пікера (прямий <c>PATCH</c>, вставка,
    /// імпорт книги) у комірку лягав запис чужого довідника, вимкнений,
    /// видалений чи нечинний на дату періоду. Тепер ЗМІНА значення на такий
    /// запис відхиляється тим самим кодом, кожна причина — своїм ключем
    /// тексту (<see cref="LookupRejection"/>).
    ///
    /// ⚠ Те саме значення, що вже стоїть у комірці, пропускається: запис
    /// міг стати нечинним ПІСЛЯ того, як його обрали, і повтор (undo,
    /// вставка того самого, імпорт незміненої книги) не є новим вибором.
    /// Порівнюється з <paramref name="previous"/> — тими старими значеннями,
    /// які обробник однаково читає для аудиту.
    ///
    /// ⚠ Дата чинності — ОСТАННІЙ день періоду (<see cref="PeriodBounds.PeriodEnd"/>):
    /// та сама, що в пікері (<c>DocumentGrid.periodEndDateIso</c>), сканері
    /// осиротілих рядків і знімку довідників розрахунку (ФВ-8.5).
    /// </remarks>
    private async Task EnsureRegistryReferencesExistAsync(
        RequestContext context,
        CellChangeLists changes,
        IReadOnlyDictionary<CellAddress, CellValueData> previous,
        CancellationToken ct)
    {
        var lookups = LookupCells(context, changes);

        if (lookups.Count == 0)
        {
            return;
        }

        var requestedIds = lookups.Select(cell => cell.EntryId!.Value).Distinct().ToList();
        var standings = (await registries.FindEntryStandingsAsync(requestedIds, ct).ConfigureAwait(false))
            .ToDictionary(s => s.Id);

        CheckLookupsExist(context, lookups, standings);

        var changed = ChangedLookups(lookups, previous);

        if (changed.Count == 0)
        {
            return;
        }

        await Permits.Groups.LookupTargetMatcher.EnsureFreshOnMismatchAsync(
            groups, LookupPairs(context, changed, standings), ct).ConfigureAwait(false);

        // ⛔ S18 (час): «чужий довідник / поза складом групи / Deny» відмовляє ДО читання меж періоду - так само рано, як
        // «запису немає» (CheckLookupsExist), тож відповідь не відрізняється ще й одним запитом у БД (P3-1).
        var viewProjectId = await LookupViewProjectAsync(context, ct).ConfigureAwait(false);
        CheckLookupsBelong(context, changed, standings, groups, viewProjectId);

        // ⚠ Межі періоду читаються лише тоді, коли є що перевіряти на дату.
        // Немає періоду (`null`) — перевірки на дату немає; решта причин діють.
        var bounds = await periods
            .FindPeriodBoundsAsync(context.Instance.DocumentId, context.PeriodKey.Value, ct)
            .ConfigureAwait(false);

        // ✎ Rule (h): in a table with month columns a permit-type column is judged by the months that hold data
        // (EnsurePermitValidityCoversDataAsync), not by the last day of the instance period — the instance of a
        // «months in columns» table carries the whole year, and a permit valid March–November must be choosable for a
        // row with data in March–November even when the instance period is January.
        var dateExempt = Permits.Validity.PermitMonthCoverage.MonthColumns(context.Table).Count > 0
            ? await PermitColumnIdsAsync(context, ct).ConfigureAwait(false)
            : null;

        CheckLookupStandings(context, changed, standings, bounds, dateExempt);
    }

    /// <summary>
    /// Змінені посилання на запис, що не належить цілі колонки (чужий довідник, поза складом групи, Deny на реєстр) -
    /// відмова «запису немає» (AN-93, S18): та сама, що й для неіснуючого запису, без оракула існування.
    /// </summary>
    private void CheckLookupsBelong(
        RequestContext context,
        List<(CellAddress Address, long? EntryId)> changed,
        Dictionary<long, RegistryEntryStanding> standings,
        Permits.Groups.ILookupTargetResolver? groups,
        int? viewProjectId)
    {
        // PRMG: ціль-група приймає записи реєстрів складу (збіг реєстру - швидкий шлях без резолвера; Deny - як «немає»).
        // Рішення людини 25.10: без Registry.View вибір запису - теж «немає» (проєкт документа - лише для scoped-ролей).
        // HSE401: фільтр колонки `level=X` - запис іншого рівня відмовляється тією самою відповіддю, що й чужий довідник
        // (без оракула: рівень чужого запису не розкривається).
        var chooser = access.ForChoosingIn(context.Profile, context.Instance.DocumentId);
        var foreign = changed
            .Where(cell => !Permits.Groups.LookupTargetMatcher.Belongs(
                groups,
                chooser,
                context.Snapshot.ColumnsById[cell.Address.ColumnDefId].LookupRegistryDefId,
                standings[cell.EntryId!.Value].RegistryDefId,
                viewProjectId)
                || !MatchesLevelFilter(
                    context.Snapshot.ColumnsById[cell.Address.ColumnDefId].LookupFilter,
                    standings[cell.EntryId!.Value].LevelCode))
            .Select(cell => DescribeLookup(context, cell))
            .ToList();

        if (foreign.Count > 0)
        {
            // ⛔ AN-93 (аудит R11): запис ЧУЖОГО довідника - та сама відповідь, що й «немає такого» (як N1-08 для
            // полів шапки). Різниця `missingEntry` / `foreignRegistry` казала б, чи існує запис у довіднику, який
            // читач, можливо, не бачить (Deny на довідник): оракул існування за перебором id.
            throw MissingEntryRefusal(foreign);
        }
    }

    /// <summary>Чи запис рівня <paramref name="entryLevel"/> проходить фільтр колонки <c>level=X</c> (немає фільтра - проходить).</summary>
    private static bool MatchesLevelFilter(string? lookupFilter, string? entryLevel)
        => LookupFilterSpec.LevelOf(lookupFilter) is not { } required
           || string.Equals(required, entryLevel, StringComparison.OrdinalIgnoreCase);

    /// <summary>Проєкт документа для перевірки <c>Registry.View</c> у scoped-ролі; для решти - <c>null</c> без запиту.</summary>
    private async Task<int?> LookupViewProjectAsync(RequestContext context, CancellationToken ct)
        => Permits.Groups.LookupTargetMatcher.ViewProjectNeeded(access.ForChoosingIn(context.Profile, context.Instance.DocumentId))
            ? await access.DocumentProjectIdAsync(context.Instance.DocumentId, ct).ConfigureAwait(false)
            : null;

    /// <summary>Пари (ціль колонки, реєстр запису) змінених посилань - для оновлення знімка груп лише при незбігу.</summary>
    private static IEnumerable<(int? Target, int EntryRegistryId)> LookupPairs(
        RequestContext context,
        List<(CellAddress Address, long? EntryId)> changed,
        Dictionary<long, RegistryEntryStanding> standings)
        => changed
            .Where(cell => standings.ContainsKey(cell.EntryId!.Value))
            .Select(cell => (
                context.Snapshot.ColumnsById[cell.Address.ColumnDefId].LookupRegistryDefId,
                standings[cell.EntryId!.Value].RegistryDefId));

    /// <summary><c>Lookup</c>-комірки батчу з непорожнім посиланням.</summary>
    private static List<(CellAddress Address, long? EntryId)> LookupCells(
        RequestContext context, CellChangeLists changes)
        => changes.Upserts
            .Where(record => context.Snapshot.ColumnsById.TryGetValue(
                record.Address.ColumnDefId, out var column) && column.DataType == CellDataType.Lookup)
            .Select(record => (record.Address, EntryId: record.Value.ValueRegistryEntryId))
            .Where(cell => cell.EntryId is not null)
            .ToList();

    /// <summary>
    /// Посилання, що ЗМІНЮЮТЬ значення комірки: те саме, що вже стоїть, не є
    /// новим вибором (<c>C7</c>).
    /// </summary>
    private static List<(CellAddress Address, long? EntryId)> ChangedLookups(
        List<(CellAddress Address, long? EntryId)> lookups,
        IReadOnlyDictionary<CellAddress, CellValueData> previous)
        => lookups
            .Where(cell => !(previous.TryGetValue(cell.Address, out var stored)
                             && stored.ValueRegistryEntryId == cell.EntryId))
            .ToList();

    /// <summary>Опис <c>Lookup</c>-комірки у відмові.</summary>
    private static object DescribeLookup(RequestContext context, (CellAddress Address, long? EntryId) cell) => new
    {
        RowKey = context.RowIds.FirstOrDefault(p => p.Value == cell.Address.TableRowId).Key,
        ColumnCode = context.Snapshot.ColumnsById[cell.Address.ColumnDefId].Code,
        EntryId = cell.EntryId!.Value,
    };

    /// <summary>Посилання на неіснуючий запис довідника — відмова.</summary>
    private static void CheckLookupsExist(
        RequestContext context,
        List<(CellAddress Address, long? EntryId)> lookups,
        Dictionary<long, RegistryEntryStanding> standings)
    {
        var missing = lookups
            .Where(cell => !standings.ContainsKey(cell.EntryId!.Value))
            .Select(cell => DescribeLookup(context, cell))
            .ToList();

        if (missing.Count > 0)
        {
            throw MissingEntryRefusal(missing);
        }
    }

    /// <summary>Відмова «запис довідника не існує» — одна й та сама для неіснуючого й чужого довідника (AN-93).</summary>
    private static BusinessRuleException MissingEntryRefusal(List<object> cells)
        => new(
            ErrorCodes.CellRegistryEntryMissing,
            $"Посилання на неіснуючий запис довідника: комірок — {cells.Count}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CELL-4223.missingEntry",
                ["cellCount"] = cells.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["cells"] = cells,
            });

    /// <summary>
    /// Змінені посилання на чужий, видалений, вимкнений чи нечинний на кінець
    /// періоду запис — відмова з найглибшою причиною (<c>C7</c>).
    /// </summary>
    private static void CheckLookupStandings(
        RequestContext context,
        List<(CellAddress Address, long? EntryId)> changed,
        Dictionary<long, RegistryEntryStanding> standings,
        PeriodBounds? bounds,
        IReadOnlySet<int>? dateExemptColumns = null)
    {
        // Дата чинності — останній день періоду: D-158 (10-decisions.md), як пікер сітки, OrphanScanner і знімок розрахунку.
        var asOf = bounds?.PeriodEnd;

        // Належність цілі (чужий довідник / група / Deny) уже перевірено в CheckLookupsBelong ДО читання меж періоду.
        LookupRejection? Reject((CellAddress Address, long? EntryId) cell)
        {
            var standing = standings[cell.EntryId!.Value];

            if (standing.IsDeleted)
            {
                return LookupRejection.Deleted;
            }

            if (!standing.IsActive)
            {
                return LookupRejection.Inactive;
            }

            // ✎ Rule (h): a permit column of a month table is checked against its months with data instead.
            if (dateExemptColumns is not null && dateExemptColumns.Contains(cell.Address.ColumnDefId))
            {
                return null;
            }

            return asOf is { } date && !standing.IsValidOn(date) ? LookupRejection.NotValidOnDate : null;
        }

        var rejected = changed
            .Select(cell => (Cell: cell, Reason: Reject(cell)))
            .Where(r => r.Reason is not null)
            .ToList();

        if (rejected.Count == 0)
        {
            return;
        }

        // Одна відмова — одна причина: найглибша з тих, що трапились у батчі
        // (порядок значень переліку). Решту користувач побачить наступною
        // спробою, якщо виправить лише цю.
        var reason = rejected.Min(r => r.Reason!.Value);
        var cells = rejected.Where(r => r.Reason == reason).Select(r => DescribeLookup(context, r.Cell)).ToList();
        var count = cells.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);

        throw reason switch
        {
            LookupRejection.Deleted => new BusinessRuleException(
                ErrorCodes.CellRegistryEntryMissing,
                $"Запис довідника видалено: комірок — {cells.Count}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-4223.deletedEntry",
                    ["cellCount"] = count,
                    ["cells"] = cells,
                }),
            LookupRejection.Inactive => new BusinessRuleException(
                ErrorCodes.CellRegistryEntryMissing,
                $"Запис довідника вимкнено: комірок — {cells.Count}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-4223.inactiveEntry",
                    ["cellCount"] = count,
                    ["cells"] = cells,
                }),
            _ => new BusinessRuleException(
                ErrorCodes.CellRegistryEntryMissing,
                $"Запис довідника не чинний на {asOf:yyyy-MM-dd}: комірок — {cells.Count}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-4223.entryNotValidOnDate",
                    ["cellCount"] = count,
                    ["asOf"] = asOf?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    ["cells"] = cells,
                }),
        };
    }

    /// <summary>
    /// Чому <c>Lookup</c>-комірка не може взяти існуючий запис (<c>C7</c>).
    /// Порядок значень — пріоритет у відмові батчу: перше — найглибша причина.
    /// </summary>
    private enum LookupRejection
    {
        /// <summary>Запис видалено логічно.</summary>
        Deleted,

        /// <summary>Запис вимкнено.</summary>
        Inactive,

        /// <summary>Запис не чинний на останній день періоду.</summary>
        NotValidOnDate,
    }

    /// <summary>
    /// Комірка <c>Unit</c> не може посилатися на одиницю, якої немає в
    /// довіднику (B-02, UX-прохід, четвертий раунд).
    /// </summary>
    /// <remarks>
    /// ⛔ Дзеркало <see cref="EnsureRegistryReferencesExistAsync"/>: для
    /// <c>Lookup</c> неіснуючий запис давно дає <c>422 ECR-CELL-4223</c>, а для
    /// <c>Unit</c> те саме значення доходило до сховища й падало на
    /// <c>FK_CellValue_Unit</c> (<c>NormalizedCellStore</c>) — голий <c>500</c>.
    /// Код той самий, ключ тексту — ОКРЕМИЙ: «запис довідника» про одиницю був
    /// би неправдою, і користувач шукав би не той довідник.
    ///
    /// ⚠ Довідник одиниць читається лише коли в батчі Є комірка <c>Unit</c>:
    /// звичайний батч чисел не платить за нього нічого. Сам довідник — десятки
    /// рядків одним запитом (<see cref="IUnitCatalog"/>).
    /// </remarks>
    /// <exception cref="BusinessRuleException"><c>ECR-CELL-4223</c>.</exception>
    private async Task EnsureUnitReferencesExistAsync(
        RequestContext context, CellChangeLists changes, CancellationToken ct)
    {
        var unitCells = UnitCells(context, changes);

        if (unitCells.Count == 0)
        {
            return;
        }

        var catalog = await units.GetAsync(ct).ConfigureAwait(false);
        CheckUnitsExist(context, unitCells, catalog.Units.Values.Select(u => u.Id).ToHashSet());
    }

    /// <summary><c>Unit</c>-комірки батчу з непорожнім посиланням.</summary>
    private static List<CellRecord> UnitCells(RequestContext context, CellChangeLists changes)
        => changes.Upserts
            .Where(record => context.Snapshot.ColumnsById.TryGetValue(
                record.Address.ColumnDefId, out var column) && column.DataType == CellDataType.Unit)
            .Where(record => record.Value.ValueUnitId is not null)
            .ToList();

    /// <summary>Посилання на одиницю, якої немає в довіднику, — відмова.</summary>
    private static void CheckUnitsExist(RequestContext context, List<CellRecord> unitCells, HashSet<int> known)
    {
        var byRowId = context.RowIds.ToDictionary(p => p.Value, p => p.Key);
        var missing = unitCells
            .Where(record => !known.Contains(record.Value.ValueUnitId!.Value))
            .Select(record => new
            {
                RowKey = byRowId.GetValueOrDefault(record.Address.TableRowId),
                ColumnCode = context.Snapshot.ColumnsById[record.Address.ColumnDefId].Code,
                UnitId = record.Value.ValueUnitId!.Value,
            })
            .ToList();

        if (missing.Count == 0)
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.CellRegistryEntryMissing,
            $"Посилання на неіснуючу одиницю виміру: комірок — {missing.Count}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CELL-4223.missingUnit",
                ["cellCount"] = missing.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["cells"] = missing,
            });
    }

    /// <summary>
    /// Стан ПЕРЕД записом: старі значення комірок, які буде змінено. ⛔
    /// Читається ДО <c>ApplyAsync</c> — після нього старого значення вже
    /// немає ніде, а саме воно і є половиною запису аудиту.
    /// </summary>
    /// <remarks>
    /// ⚠ Один запит на батч, не на комірку: адреси відомі всі одразу
    /// (<c>ICellStore.ReadCellsAsync</c>), і бюджет 300 мс на 100 комірок
    /// інакше не витримати.
    /// <para>
    /// ✎ LAND-YEAR G6 (D-494, «лише річна розкладка»): у версії <c>YearWithMonthColumns</c>
    /// (<see cref="IMonthColumnRouter.RoutesComputedVersion"/>) «попереднє» колонки з чужим власником (місячна <c>M09</c>
    /// у річному перегляді — власник 202609) береться у ВЛАСНИКА за <c>RowKey</c> — те саме, що бачить сітка й куди ляже
    /// запис (<see cref="PlanOwnerBaselineAsync"/>/<see cref="ReadRequiredInputBaselineAsync"/>). Інакше <c>C7</c>
    /// («той самий вимкнений запис, що вже стоїть, проходить») і D-461 (текст замість числової формули) судили б за
    /// порожньою або застарілою фізичною коміркою перегляду. Версії <c>PerMonthCopies</c> під прапором Q-17 — фізично,
    /// як і доти: план власників коштує 1–14 запитів на PATCH, і D-494 обмежує його річною розкладкою.
    /// </para>
    /// </remarks>
    private async Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadPreviousValuesAsync(
        IReadOnlyList<(RequestContext Context, CellChangeLists Changes)> items, CancellationToken ct)
    {
        var addressesToWrite = items.SelectMany(x => AddressesToWrite(x.Changes)).ToList();
        if (addressesToWrite.Count == 0)
        {
            return new Dictionary<CellAddress, CellValueData>();
        }

        var yearItems = monthRouter is { Enabled: true } router
            ? items.Where(x => router.RoutesComputedVersion(x.Context.Instance.TemplateVersionId)).ToList()
            : [];
        if (yearItems.Count == 0)
        {
            return await cellStore.ReadCellsAsync(addressesToWrite, ct).ConfigureAwait(false);
        }

        var ownerPlan = await PlanOwnerBaselineAsync(
                [.. yearItems.Select(x => (
                    x.Context, x.Changes,
                    (IReadOnlyCollection<int>)[.. AddressesToWrite(x.Changes).Select(a => a.ColumnDefId).Distinct()]))],
                ct)
            .ConfigureAwait(false);
        var logical = await ReadRequiredInputBaselineAsync(addressesToWrite, ownerPlan, ct).ConfigureAwait(false);

        // Лише наявні адреси запису: тимчасові адреси нових рядків попереднього значення не мають (`DAT-04` п. 1).
        var requested = addressesToWrite.ToHashSet();
        return logical
            .Where(pair => requested.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <summary>Наявні комірки, чиє старе значення потрібне аудиту й <c>C7</c>.</summary>
    /// <remarks>
    /// ⚠ Комірки нових рядків (тимчасові адреси, `DAT-04` п. 1) пропускаються:
    /// рядка ще немає, отже й попереднього значення немає — так само, як і
    /// тоді, коли рядок створювався до цього читання.
    /// </remarks>
    private static List<CellAddress> AddressesToWrite(CellChangeLists changes)
        => changes.Upserts.Select(u => u.Address).Concat(changes.Deletes)
            .Where(a => !IsPlaceholder(a.TableRowId))
            .ToList();

    /// <summary>
    /// ⛔ <c>IsLateEdit</c> ОБЧИСЛЮЄТЬСЯ (`D-70`, директива №09 `W8` п.6). Тут
    /// стояв літерал <c>false</c> — у трьох місцях одразу, — при тому що
    /// <c>Period.IsLateEditWindow</c> існував і не мав жодного читача.
    /// Журнал, у якому пізніх правок не буває ніколи, гірший за відсутність
    /// колонки: він відповідає на питання, і відповідає неправдою.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>Reopen</c> ПЕРІОДУ входить сюди сам: він переводить період у
    /// <c>Grace</c> (<c>Period.Reopen</c>). А <c>Reopen</c> АРКУША (ФВ-5.20a,
    /// <c>D-70</c> б) період не чіпає — він лишається <c>Open</c>, тож окрема
    /// умова: аркуш відкрито й відтоді не затверджено знову
    /// (<see cref="IPeriodStore.HasReopenedSheetAsync"/>).
    /// </remarks>
    /// <remarks>
    /// ✎ P2-A: крім періоду екземпляра (коли його комірки є в батчі) пізньою вважається й правка комірки місячної
    /// колонки, період якої в <c>Grace</c> чи перевідкритий (<paramref name="columnPeriods"/>). Ознака одна на батч:
    /// змішаний батч (власні комірки + колонка періоду в <c>Grace</c>) позначається пізнім цілком.
    /// </remarks>
    private async Task<bool> DetermineIsLateEditAsync(
        long documentId,
        IReadOnlyCollection<int> sheetDefIds,
        int periodKeyValue,
        CancellationToken ct,
        IEnumerable<int>? columnPeriods = null,
        bool instancePeriodGoverns = true,
        SortedSet<int>? annualPeriods = null,
        bool includesOriginal = true,
        IReadOnlyCollection<long>? sheetCopyIds = null,
        AccessProfile? profile = null)
    {
        if (instancePeriodGoverns
            && await IsLateEditInPeriodAsync(documentId, sheetDefIds, periodKeyValue, ct, includesOriginal, sheetCopyIds, profile)
                .ConfigureAwait(false))
        {
            return true;
        }

        // ✎ Q-17: річна правка пізня, лише коли немає жодного Open, але є Grace (AnnualPeriodRule).
        if (annualPeriods is { Count: > 0 })
        {
            var states = new List<PeriodState>(annualPeriods.Count);
            foreach (var annualPeriod in annualPeriods)
            {
                if (await periods.FindPeriodStateAsync(documentId, annualPeriod, ct).ConfigureAwait(false) is { } found)
                {
                    states.Add(found);
                }
            }

            if (AnnualPeriodRule.IsLate(states))
            {
                return true;
            }
        }

        foreach (var columnPeriod in columnPeriods ?? [])
        {
            if (await IsLateEditInPeriodAsync(documentId, sheetDefIds, columnPeriod, ct, includesOriginal, sheetCopyIds, profile)
                    .ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> IsLateEditInPeriodAsync(
        long documentId, IReadOnlyCollection<int> sheetDefIds, int periodKeyValue, CancellationToken ct,
        bool includesOriginal = true, IReadOnlyCollection<long>? sheetCopyIds = null, AccessProfile? profile = null)
    {
        var periodState = await periods
            .FindPeriodStateAsync(documentId, periodKeyValue, ct)
            .ConfigureAwait(false);
        // ✎ AC-45: у закритий період пише лише адміністратор усього — така правка теж пізня. ✎ access-med AC-3: «закритий» —
        // лише коли обхід закритого періоду справді спрацював (слід у журналі запиту); решті Closed — як на main (не пізня).
        if (periodState == PeriodState.Grace
            || (periodState == PeriodState.Closed
                && profile?.BypassJournal?.Pending.Any(n => n.Kind == AdminBypassKind.ClosedPeriod && n.PeriodKey == periodKeyValue) == true))
        {
            return true;
        }

        // RS: «перевідкритий» — стан ТОГО аркуша, у який пишуть: оригінал або власне копія (не будь-яка з них).
        if (includesOriginal
            && await periods.HasReopenedSheetAsync(documentId, sheetDefIds, periodKeyValue, ct).ConfigureAwait(false))
        {
            return true;
        }

        foreach (var copyId in sheetCopyIds ?? [])
        {
            if (await periods.HasReopenedSheetCopyAsync(documentId, sheetDefIds, periodKeyValue, copyId, ct)
                    .ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Одна транзакція: значення, «дотик» рядків, «дотик» документа й аудит.
    /// Аудит поза транзакцією дав би журнал, у якому є зміни, яких у даних
    /// немає.
    /// </summary>
    /// <remarks>
    /// ⛔ Тихе загублене оновлення (lost update). Транзакція тут була, але
    /// перевірка версії до неї не входила: <see cref="EnsureNoVersionConflictsAsync"/>
    /// порівнювала <c>baseVersion</c> у пам'яті C# за багато кроків ДО цього
    /// блоку, а самі записи не несли предиката на <c>RowVersion</c> —
    /// <c>MERGE doc.CellValue WITH (HOLDLOCK)</c> звіряв лише адресу комірки,
    /// <c>RowStore.TouchRowsAsync</c> — лише <c>Id</c>. У вікно між перевіркою
    /// і записом уміщався ВЕСЬ чужий батч: двоє правлять ту саму комірку,
    /// обидва отримують <c>200</c>, другий мовчки затирає першого, а рядок
    /// аудиту стверджує перехід, якого не було. Перевірка, відірвана від
    /// запису, перевіркою не є.
    ///
    /// ⚠ Фікс: заявлені версії їдуть у сховище
    /// (<see cref="CellChangeSet.ExpectedRowVersions"/>), і звірка стає ПЕРШОЮ
    /// дією ЦІЄЇ транзакції — одним <c>UPDATE … WHERE RowVersion = …</c>, який
    /// або захоплює рядок, або не знаходить його
    /// (<c>NormalizedCellStore.ClaimRowsAsync</c>). Розбіжність відкочує весь
    /// батч і доїжджає сюди тим самим <c>ECR-CELL-0409</c>, що й перевірка
    /// «до запису».
    ///
    /// ⚠ <see cref="EnsureNoVersionConflictsAsync"/> лишається — але вже як швидкий
    /// шлях, а не як гарантія: вона дешево відхиляє звичайний випадок
    /// (клієнт відкрив сітку вчора) і, на відміну від сховища, знає
    /// <c>RowKey</c>, колонку й нову версію, тобто складає клієнтові повний
    /// перелік розбіжностей. Прибрати її означало б зробити типову відмову
    /// біднішою заради симетрії.
    ///
    /// ⛔ Q-243 (критичний, аудит цілісності). До тієї правки коментар вище
    /// був НЕПРАВДОЮ: чотири кроки нижче були чотирма незалежними,
    /// самостійно закомміченими одиницями — <c>cellStore.ApplyAsync</c> сам
    /// відкривав і комітив ВЛАСНУ <c>SqlTransaction</c> (`NormalizedCellStore`),
    /// <c>rowStore.TouchRowsAsync</c> ішов окремим автокомітним
    /// <c>ExecuteUpdateAsync</c>, <c>audit.WriteCellChangesAsync</c> писав
    /// сирим <c>SqlCommand</c> без жодної відкритої транзакції (порт
    /// <c>IUnitOfWork.BeginTransactionAsync</c> існував, але його не
    /// викликав НІХТО в `Ecr.Application` — підтверджено пошуком по
    /// репозиторію), і лише «дотик» документа комітився разом із
    /// <c>uow.SaveChangesAsync</c> наприкінці. Збій/розрив з'єднання/скасування
    /// між будь-якими двома кроками лишав дані змінені БЕЗ відповідного рядка
    /// аудиту (або «дотик» без аудиту, або аудит без «дотику» документа) —
    /// реальна діра в системі, чиє призначення — звітність, придатна для
    /// перевірки регулятором.
    ///
    /// ⚠ Фікс: увесь блок — одним викликом <c>IUnitOfWork.ExecuteInTransactionAsync</c>,
    /// коміт — ОДИН, наприкінці, після успіху всього замикання.
    /// <c>NormalizedCellStore.ApplyAsync</c> тепер приєднується до цієї
    /// ambient-транзакції замість відкриття власної (Q-243);
    /// <c>RowStore.TouchRowsAsync</c> (`ExecuteUpdateAsync`) і
    /// <c>DocumentStore.TouchAsync</c> (теж <c>ExecuteUpdateAsync</c>, не трекнута
    /// зміна — виконується одразу) автоматично приєднуються до тієї самої
    /// транзакції — обидва йдуть через ТОЙ САМИЙ <c>EcrDbContext</c>, що й
    /// <c>uow</c> (один DI-скоуп на запит). <c>AuditWriter.CreateCommand</c>
    /// уже вмів приєднатися до відкритої транзакції — йому просто нізвідки
    /// було її взяти.
    ///
    /// ⛔ Перша спроба фіксу (окремі виклики
    /// <c>IUnitOfWork.BeginTransactionAsync</c>/<c>CommitAsync</c> навколо
    /// цих самих кроків, БЕЗ обгортки в одне замикання) впала на реальному
    /// DbContext (<c>EnableRetryOnFailure</c>): <c>RowStore.TouchRowsAsync</c>
    /// (`ExecuteUpdateAsync`) кидав <c>InvalidOperationException</c> — EF
    /// Core вимагає, щоб уся транзакція (Begin + робота + Commit) йшла
    /// ОДНИМ замиканням усередині <c>CreateExecutionStrategy().ExecuteAsync</c>.
    /// Юніт-тести цього не ловили (їхній <c>EcrDbContext</c> ретраю не має);
    /// зловив реальний прогін <c>Ecr.Scenarios.Tests</c> проти піднятого
    /// <c>Ecr.Api</c>. Звідси <c>ExecuteInTransactionAsync</c> замість пари
    /// Begin/Commit — див. коментар порту в <c>IUnitOfWork.cs</c>.
    /// </remarks>
    private async Task PersistItemsAsync(
        List<PatchItem> items,
        DateTime now,
        IReadOnlyDictionary<CellAddress, CellValueData> previous,
        ChangeRecalculation recalculation,
        bool isolate,
        CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return;
        }

        if (!isolate)
        {
            await PersistChangesAsync(items[0], now, previous, recalculation, ct).ConfigureAwait(false);
            return;
        }

        // ✎ D-603 (пакет): відмова САМОГО запису (застаріла версія рядка, рядок, створений між читанням і вставкою)
        // відкочує транзакцію пакета — винний стає наслідком свого екземпляра, транзакція повторюється без нього.
        // Не названий сховищем збій (з'єднання, дедлок) — виняток усього пакета, як і доти.
        var pending = items;
        while (pending.Count > 0)
        {
            var writing = new WriteCursor();
            try
            {
                await PersistCoreAsync(pending, now, previous, recalculation, isolate: true, writing, ct).ConfigureAwait(false);
                return;
            }
            catch (EcrException ex) when (Culprit(ex, pending, writing) is { } culprit)
            {
                culprit.Failure = ex;
                pending = [.. pending.Where(i => i.Active)];

                // ⚠ Відкочена спроба могла лишити в контексті невставлені сутності (рядки винного) — не в наступну.
                uow.DiscardTracked();
            }
        }
    }

    /// <summary>Екземпляр, якому належить відмова запису: названий сховищем (<c>tableInstanceId</c>) або той, що писався.</summary>
    private static PatchItem? Culprit(EcrException error, List<PatchItem> pending, WriteCursor writing)
    {
        // Cells of another month are named by the instance that keeps them, and that one may be an item of the batch itself.
        if (error is ConcurrencyConflictException conflict && StaleCells(conflict) is not null && writing.Item is { } writer)
        {
            return writer;
        }

        if (error.Details?.GetValueOrDefault("tableInstanceId") is string named
            && long.TryParse(named, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id)
            && pending.Find(i => i.Request.TableInstanceId == id) is { } found)
        {
            return found;
        }

        return writing.Item;
    }

    /// <summary>Екземпляр, чий крок запису виконується зараз (<c>null</c> — крок одразу для кількох).</summary>
    private sealed class WriteCursor
    {
        public PatchItem? Item { get; set; }
    }

    /// <summary>
    /// Поштучний запис (<see cref="PersistItemsAsync"/> з одним екземпляром): транзакція й розбір конфлікту версій
    /// сховища (D1-01) — як і доти.
    /// </summary>
    private async Task PersistChangesAsync(
        PatchItem item,
        DateTime now,
        IReadOnlyDictionary<CellAddress, CellValueData> previous,
        ChangeRecalculation recalculation,
        CancellationToken ct)
    {
        try
        {
            await PersistCoreAsync([item], now, previous, recalculation, isolate: false, new WriteCursor(), ct).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException ex) when (StaleRowIds(ex) is { Count: > 0 } staleRowIds)
        {
            // ⛔ D1-01 (AN-104): транзакцію вже відкочено — дочитуємо ЧИННІ
            // версії й відповідаємо тією самою формою, що й швидкий шлях:
            // справжня колонка, `currentVersion`, «ваше / чинне», автор.
            // Без цього відмова сховища їхала як `*` з порожньою версією, а це
            // для клієнта означає «рядка більше немає»: «Keep mine» вимкнено,
            // утримувався весь пакет, і єдиною дією лишалось «Discard» — на
            // живому рядку, найчастіше після власного PATCH₁ того самого рядка.
            //
            // ⚠ Порожня версія лишається лише там, де рядка справді немає
            // (видалено між перевіркою й захопленням) — та сама семантика, що в
            // <see cref="EnsureNoVersionConflictsAsync"/>.
            var request = item.Request;
            var context = item.Context;
            var fresh = await rowStore
                .GetRowsAsync(request.TableInstanceId, context.PeriodKey, ct)
                .ConfigureAwait(false);
            // Той самий розбір, що й на вході (`BuildContext`), — лише з чинним
            // станом рядків; запит, структура й профіль ті самі.
            var refreshed = BuildContext(
                request, context.UserId, context.Profile, context.Instance, context.Snapshot, fresh);

            // Кидає з повним переліком, якщо версії розійшлися (звичайний випадок).
            await EnsureNoVersionConflictsAsync(refreshed, ct).ConfigureAwait(false);

            // Запасний: на момент дочитування версії знову збіглися — подробиць
            // назвати нема з чого, лишається адресна відмова сховища.
            throw StaleRowsConflict(item.Changes, staleRowIds);
        }
        catch (ConcurrencyConflictException ex) when (item.Routed is not null && StaleCells(ex) is { Count: > 0 } staleCells)
        {
            // The other month's cell was changed between our read and our lock; the store has named the values it holds.
            throw await SeenValueConflictAsync(item.Context, item.Routed.Physical.RowKeyById, staleCells, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Конфлікт версії зі сховища, переадресований з <c>TableRow.Id</c> на
    /// <c>RowKey</c>.
    /// </summary>
    private static ConcurrencyConflictException StaleRowsConflict(
        CellChangeLists changes, IReadOnlyList<long> staleRowIds)
    {
        // ⛔ Не проковтування: батч уже відкочено сховищем, і тут лише
        // перекладається АДРЕСАЦІЯ відмови. Сховище знає `TableRow.Id`,
        // клієнт — `RowKey`, і без цього перекладу гонка доїжджала б
        // клієнтові з тим самим `ECR-CELL-0409`, але з порожнім
        // `conflicts` — тобто сітка показала б «конфлікт», не сказавши, у
        // якому рядку.
        return new ConcurrencyConflictException(
            ErrorCodes.CellConflict,
            $"Батч відхилено: рядків із розбіжністю версії — {staleRowIds.Count}.",
            new Dictionary<string, object?>
            {
                // ⚠ Той самий ключ, що й у швидкому шляху
                // (`EnsureNoVersionConflicts`): для користувача це та сама
                // відмова, і два тексти на неї означали б, що та сама
                // причина читається по-різному залежно від того, чия правка
                // встигла раніше.
                ["messageKey"] = "err.ECR-CELL-0409.batchStale",
                ["rowCount"] = staleRowIds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["conflicts"] = staleRowIds
                    .Select(id => new CellConflictDto(
                        changes.RowKeyById.GetValueOrDefault(id, string.Empty),
                        // ⚠ `*` — той самий маркер «розійшовся весь рядок»,
                        // що й у `EnsureNoVersionConflictsAsync`: чия саме
                        // правка виграла, звідси не видно, і вигадувати
                        // колонку означало б назвати клієнтові неправду.
                        "*",
                        YourValue: null,
                        TheirValue: null,

                        // ⛔ `null`, а не `clock.UtcNow`. Колонки тут немає,
                        // отже немає й адреси, за якою питати журнал, — а
                        // поточний час сервера в полі «коли змінили» це не
                        // «приблизно», це неправда (`BE-06`). Дочитати
                        // подробиці цієї гілки можна лише разом із колонками
                        // батчу — окремим кроком, не тут.
                        TheirUser: null,
                        TheirOrigin: null,
                        TheirChangedAt: null,
                        CurrentVersion: string.Empty))
                    .ToList(),
            });
    }

    /// <summary>
    /// Перелік <c>TableRow.Id</c>, чия версія розійшлася, якщо конфлікт прийшов
    /// зі сховища; <c>null</c> — конфлікт іншого походження.
    /// </summary>
    private static IReadOnlyList<long>? StaleRowIds(ConcurrencyConflictException ex)
        => ex.Details is not null
           && ex.Details.TryGetValue(CellChangeSet.StaleRowIdsDetail, out var value)
            ? value as IReadOnlyList<long>
            : null;

    /// <summary>
    /// Сама транзакція: нові рядки, значення, «дотик» рядків, «дотик» документа
    /// й аудит — для одного екземпляра або пакета. Записані зміни (зі справжніми
    /// ідентифікаторами нових рядків) лягають у <see cref="PatchItem.Changes"/>.
    /// </summary>
    /// <remarks>
    /// ✎ D-603 (пакет): кроки — ті самі й у тому самому порядку, що й поштучно; кожен крок, що пише, — один на пакет
    /// (значення — <see cref="ICellStore.ApplyBatchAsync"/>, аудит, збереження), блокування й перевірки під ними — на
    /// екземпляр. Відмова під блокуванням у пакеті знімає лише свій екземпляр (<see cref="PatchItem.TxFailure"/>).
    /// </remarks>
    private async Task PersistCoreAsync(
        List<PatchItem> items,
        DateTime now,
        IReadOnlyDictionary<CellAddress, CellValueData> previous,
        ChangeRecalculation recalculation,
        bool isolate,
        WriteCursor writing,
        CancellationToken ct)
    {
        // ⚠ Блокування пакета — у порядку документа (далі період, екземпляр): усередині документа порядок той самий, що
        // й у поштучного, тож циклу з поштучними записами (і з іншим пакетом) немає.
        var ordered = items.Count == 1
            ? items
            : [.. items
                .OrderBy(i => i.Context.Instance.DocumentId)
                .ThenBy(i => i.Context.PeriodKey.Value)
                .ThenBy(i => i.Request.TableInstanceId)];

        var documentIds = ordered.Select(i => i.Context.Instance.DocumentId).Distinct().ToList();
        await uow.WriteDocumentsAsync(access, ordered[0].Context.Profile, documentIds, async innerCt =>
        {
            // ⚠ Стратегія повторів може виконати тіло вдруге: стан спроби — з чистого аркуша.
            recalculation.Reset();
            foreach (var item in ordered)
            {
                item.TxFailure = null;
                item.Applied = null;
                item.Written = null;
                item.Routed = null;
                item.Context.MirrorIsPrepared = false;
                item.Context.Held = null;
            }

            var atOnce = DocumentsLockedAtOnce(ordered);

            // ✎ D-603/D-118 (пакет): поспіль ідучі екземпляри з одним блокуванням аркуша (лише власний період, без нових
            // рядків, місячних колонок інших періодів, річного агрегату й аркушів-читачів) — одним пакетом блокувань
            // (ISheetEditGate.EnterEditsAsync: ті самі кроки в тому самому порядку); решта — поштучно на своєму місці
            // порядку. Поштучний запис — як і доти.
            for (var at = 0; at < ordered.Count;)
            {
                if (atOnce.Remove(ordered[at].Context.Instance.DocumentId))
                {
                    var documentId = ordered[at].Context.Instance.DocumentId;
                    var ofDocument = ordered.Skip(at).TakeWhile(i => i.Context.Instance.DocumentId == documentId).ToList();
                    await EnterDocumentAtOnceAsync(ofDocument, isolate, innerCt).ConfigureAwait(false);
                    foreach (var item in TxActive(ofDocument))
                    {
                        await TxStepAsync(item, isolate, () => EnsureSheetStillEditableAsync(item.Context, item.Changes, innerCt))
                            .ConfigureAwait(false);
                    }

                    at += ofDocument.Count;
                    continue;
                }

                var run = ordered.Count > 1
                    ? ordered.Skip(at).TakeWhile(i => LocksOnlyOwnSheet(i.Context) && !atOnce.Contains(i.Context.Instance.DocumentId)).ToList()
                    : [];
                if (run.Count > 1)
                {
                    var entries = await sheetGate
                        .EnterEditsAsync(
                            [.. run.Select(i => new SheetEditTarget(
                                i.Context.Instance.DocumentId, i.Context.PeriodKey.Value, i.Context.Table.SheetDefId,
                                i.Context.Instance.SheetCopyId, i.Context.Instance.TemplateVersionId))],
                            innerCt)
                        .ConfigureAwait(false);
                    for (var k = 0; k < run.Count; k++)
                    {
                        var item = run[k];
                        var entry = entries[k];
                        await TxStepAsync(item, isolate, () => EnsureSheetStillEditableAsync(item.Context, item.Changes, innerCt, entry))
                            .ConfigureAwait(false);
                    }

                    at += run.Count;
                    continue;
                }

                var single = ordered[at];
                await TxStepAsync(single, isolate, () => EnsureSheetStillEditableAsync(single.Context, single.Changes, innerCt))
                    .ConfigureAwait(false);
                at++;
            }

            // ⛔ AN-106 (P1-01): ліміт очікування блокувань — до стелі рядків і вставки нових рядків,
            // а не лише перед записом значень: під ескальованим блокуванням переносу версії вставка в
            // `doc.TableRow` чекала весь `CommandTimeout` і закінчувалась 500. Той самий єдиний `SET`.
            await cellStore.LimitLockWaitAsync(innerCt).ConfigureAwait(false);

            foreach (var item in TxActive(ordered))
            {
                await TxStepAsync(item, isolate, async () =>
                {
                    // ⛔ EA-B: передача зрізу повторно — під блокуванням аркуша, ПІСЛЯ ліміту очікування
                    // блокувань (інакше спільні блокування передач чекали б без стелі й дедлок 1205 ішов би
                    // 500, а не ECR-DOC-4091).
                    await EnsureAssignmentsHoldAsync(item.Context, item.Changes, innerCt).ConfigureAwait(false);

                    // ✎ B75: блокування рядка, створене між рішенням і цим замком, — та сама відмова RowLocked.
                    await EnsureRowsNotLockedAsync(item.Context, item.Changes, innerCt).ConfigureAwait(false);

                    await EnsureRowLimitUnderLockAsync(item.Request, item.Context, innerCt).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            var writers = TxActive(ordered).ToList();
            foreach (var item in writers)
            {
                writing.Item = item;

                // ⛔ `DAT-04` п. 1: рядки — ПІСЛЯ блокування аркуша й усіх відмов,
                // у цій самій транзакції. Див. <see cref="MaterializeNewRowsAsync"/>.
                var changes = await MaterializeNewRowsAsync(item.Request, item.Context, item.Changes, now, innerCt)
                    .ConfigureAwait(false);

                // ✎ Q-17: комірки колонок з іншим власником (місячний m / якір року) йдуть в екземпляр власника, решта
                // — як і раніше. `null` — прапор вимкнено або чужих комірок у батчі немає: старий шлях БЕЗ змін.
                item.Routed = await RouteForeignOwnersAsync(
                        item.Context, changes, item.IsLateEdit, previous, item.Request.Origin, innerCt)
                    .ConfigureAwait(false);
                if (item.Routed is null)
                {
                    changes = WithoutAbsentRows(changes);
                }

                // ✎ D-461: позначки ручних значень — тією самою транзакцією, і ПЕРЕД значеннями: перерахунок бере
                // блокування позначок (`IFormulaOverrideStore.LockKeysAsync`) до свого MERGE, тож або він чекає на коміт
                // цієї правки й бачить позначку, або правка чекає на нього й пише ручне значення ПІСЛЯ — ручне не
                // перезаписується ніколи. Порядок «позначки → рядки → комірки» однаковий у обох — без циклу (AN-139).
                await ApplyFormulaOverrideMarksAsync(item.Context, changes, item.Routed, now, innerCt).ConfigureAwait(false);
                item.Applied = changes;
            }

            // Значення: екземпляри без маршрутизації — одним записом сховища на пакет (поштучно — `ApplyAsync`).
            var plain = writers.Where(i => i.Routed is null).ToList();
            var sets = plain
                .Select(i =>
                {
                    var written = WithoutNoOpRows(
                        i.Applied!, previous, i.Context.Creations.Select(c => c.RowKey).ToHashSet(StringComparer.Ordinal), i.Context.OverridePlan);
                    i.Written = written;
                    return new CellChangeSet(
                        i.Request.TableInstanceId, written.Upserts, written.Deletes, written.Touched,
                        i.Context.UserId, i.IsLateEdit, written.ExpectedRowVersions, i.Context.PeriodKey);
                })
                .ToList();

            // Several writes in one transaction: the rows of all of them before the first cell (order "rows, then cells").
            var routedWrites = writers.Where(i => i.Routed is not null).Select(i => i.Routed!).ToList();
            if (routedWrites.Count + Math.Min(sets.Count, 1) > 1)
            {
                cellStore.PlanRows(
                    [
                        .. sets.Concat(routedWrites.SelectMany(r => r.OwnerSets.Prepend(r.ViewSet)))
                            .SelectMany(s => s.ClaimedRows().Concat(s.TouchedRows())),
                    ],
                    forEdit: true);
            }

            if (sets.Count == 1)
            {
                writing.Item = plain[0];
                var newVersions = await cellStore.ApplyAsync(sets[0], innerCt).ConfigureAwait(false);
                plain[0].Applied = WithVersions(plain[0].Applied!, plain[0].Written, newVersions);
            }
            else if (sets.Count > 1)
            {
                writing.Item = null;
                var written = await cellStore.ApplyBatchAsync(sets, innerCt).ConfigureAwait(false);
                foreach (var item in plain)
                {
                    item.Applied = WithVersions(
                        item.Applied!, item.Written,
                        written.TryGetValue(item.Request.TableInstanceId, out var own) ? own : new Dictionary<long, string>());
                }
            }

            foreach (var item in writers.Where(i => i.Routed is not null))
            {
                // Одноперіодні набори (екземпляр не повторюється): власний — із claim версій рядків запиту, чужі —
                // «дотик» рядків власників БЕЗ очікуваних версій (їх захищають значення, прочитані вище: ExpectedCells).
                writing.Item = item;
                var routed = item.Routed!;
                var batch = await cellStore.ApplyBatchAsync([routed.ViewSet, .. routed.OwnerSets], innerCt).ConfigureAwait(false);
                routed.ForgetAlreadyHeld();
                item.Written = routed.Written;
                item.Applied = WithVersions(
                    item.Applied!, item.Written,
                    batch.TryGetValue(item.Request.TableInstanceId, out var own) ? own : new Dictionary<long, string>());
                item.Context.OutOfWindow.UnionWith(routed.OutOfWindowPhysical);
            }

            foreach (var item in writers)
            {
                writing.Item = item;

                // ⚠ `WR-04` п. 4: нові версії «торкнутих» рядків — із самого запису
                // (див. <see cref="BuildResponseAsync"/>). Версії лише рядків ЕКЗЕМПЛЯРА ЗАПИТУ: рядки власників клієнт
                // не тримає.
                item.Applied = item.Applied! with { Routed = item.Routed?.Groups };

                // ✎ Feature (j) P2: a cleared month cell of a row with permit history takes its split parts with it — the
                // same transaction (no parts without the value they split). A source has seen no parts: it takes only those of the cells it has really emptied.
                var bySource = item.Context.Profile.IsIntegrationWriter;
                bool HeldValue(CellAddress address) => item.Routed is { } months
                    ? months.HeldValue.Contains(address)
                    : previous.TryGetValue(address, out var was) && !was.IsEmpty;
                await ClearPartsOfClearedCellsAsync(
                        item.Context, bySource && item.Written is { } real
                            ? real with
                            {
                                Upserts = [.. real.Upserts.Where(u => HeldValue(u.Address))],
                                Deletes = [.. real.Deletes.Where(HeldValue)],
                            }
                            : item.Applied, seenByPerson: !bySource, innerCt).ConfigureAwait(false);
            }

            writing.Item = null;

            // ⚠ `WR-04` п. 1: окремого `rowStore.TouchRowsAsync` тут більше
            // НЕМАЄ. `ApplyAsync` уже «торкнувся» ВСІХ рядків `changes.Touched`
            // у цій самій транзакції: рядки із заявленою версією — захопленням
            // (`ClaimRowsAsync`, `UPDATE … SET ModifiedAt`), решту (нові рядки
            // батчу й рядки без версії) — власним `TouchRowsAsync` сховища.
            // Другий `UPDATE` тих самих рядків нічого не додавав, крім звернення.

            // ⛔ Документ теж «торкається» (`H-23d`). До цього рядка `ModifiedAt` і
            // `ModifiedByUserId` документа назавжди лишалися моментом створення:
            // рядки оновлювалися, аудит писався, а перелік документів показував
            // дату, якої зміни не мали. Колонка, що показує неправду, знецінює й
            // сусідні — правдиві.
            //
            // ⚠ Тією ж транзакцією, що й значення: дата зміни без самої зміни
            // гірша за відсутність дати. ✎ D-603 (пакет): один раз на документ.
            var touched = writers.GroupBy(i => i.Context.Instance.DocumentId).ToList();
            if (touched.Count == 1)
            {
                var first = touched[0].First();
                await documents.TouchAsync(first.Context.Instance.DocumentId, first.Context.UserId, now, innerCt).ConfigureAwait(false);
            }
            else if (touched.Count > 1)
            {
                await documents
                    .TouchManyAsync([.. touched.Select(g => g.Key)], writers[0].Context.UserId, now, innerCt)
                    .ConfigureAwait(false);
            }

            // ✎ Q-17: аудит — на ФІЗИЧНИХ адресах (період і рядок власника); без маршрутизації це ті самі `changes`.
            // ✎ D-603 (пакет): записи всіх екземплярів — одним викликом журналу.
            if (writers.Count > 0)
            {
                var journal = writers.Select(i => (Item: i, Records: AuditRecordsOf(i, now, previous))).ToList();
                await audit.WriteCellChangesAsync([.. journal.SelectMany(j => j.Records)], innerCt).ConfigureAwait(false);
                await AddSourceRefreshedAsync(journal, clock.UtcNow, innerCt).ConfigureAwait(false);
            }

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            // ⛔ MI-02 (в): постановка — ОСТАННІЙ оператор транзакції, після
            // всього запису (<c>null</c> — черга поза базою, ставить викликач
            // після коміту). Повтор тіла стратегією EF поставить заново — рядок
            // першої спроби відкотився разом із нею.
            // The collection stores what its writes make old itself (`RecalcIntentsAtCommit`): stored twice it would be calculated twice.
            await recalculation
                .BeforeCommitAsync(
                    writers.Count > 0,
                    [
                        .. writers.Where(i => !i.Context.Profile.IsIntegrationWriter)
                            .SelectMany(i => RecalculationsOf(i, i.Applied!, previous)
                                .Select(p => new CalculationTarget(
                                    i.Context.Instance.DocumentId, new PeriodKey(p.PeriodKey ?? i.Request.PeriodKey))))
                            .Distinct(),
                    ],
                    token => EnqueueManyAsync(writers, previous, token), innerCt)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        foreach (var item in ordered)
        {
            if (item.TxFailure is { } refused)
            {
                item.Failure = refused;
                continue;
            }

            item.Changes = item.Applied!;
        }
    }

    /// <summary>
    /// Values of a source written into a submitted sheet: one row in the history of the sheet and month per transaction, with the
    /// number of cells that really changed. The sheet stays submitted.
    /// </summary>
    private async Task AddSourceRefreshedAsync(
        IReadOnlyList<(PatchItem Item, List<CellChangeRecord> Records)> journal, DateTime now, CancellationToken ct)
    {
        if (workflow is null)
        {
            return;
        }

        var sheets = journal
            .SelectMany(j => j.Records
                .Where(r => j.Item.Context.SubmittedPeriods.Contains(r.Address.PeriodKey.Value))
                .Select(r => (j.Item.Context.Instance.DocumentId, j.Item.Context.Table.SheetDefId,
                    j.Item.Context.Instance.SheetCopyId, PeriodKey: r.Address.PeriodKey.Value)))
            .GroupBy(s => s);
        foreach (var sheet in sheets)
        {
            await workflow
                .AddEventAsync(
                    ApprovalEvent.SourceRefreshed(
                        sheet.Key.DocumentId, sheet.Key.SheetDefId, sheet.Key.PeriodKey, sheet.Key.SheetCopyId,
                        SourceRefreshWords.Cells, sheet.Count(),
                        byUserId: null, now),
                    ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Записи аудиту екземпляра (Q-17 — на фізичних адресах власників).</summary>
    private List<CellChangeRecord> AuditRecordsOf(
        PatchItem item, DateTime now, IReadOnlyDictionary<CellAddress, CellValueData> previous)
    {
        var changes = item.Routed is { } routed ? routed.Physical : item.Applied!;
        var auditPrevious = item.Routed is { } physical ? physical.PreviousPhysical : previous;
        var (overrideReasons, restored, sourced) = AuditOverrides(item.Context, changes);
        return BuildAuditRecords(
            item.Request, changes.Upserts, changes.Deletes, item.Context.UserId, now, item.Context.Instance.DocumentId,
            changes.RowKeyById, auditPrevious, item.IsLateEdit, AuditCorrelationId(), item.Context.OutOfWindow,
            overrideReasons: overrideReasons, restored: restored, sourced: sourced);
    }

    /// <summary>Екземпляри поточної спроби транзакції без відмови під блокуванням.</summary>
    private static IEnumerable<PatchItem> TxActive(List<PatchItem> items) => items.Where(i => i.TxFailure is null);

    /// <summary>
    /// Перевірка під блокуванням: поштучно — кидає (транзакція відкочується); у пакеті — знімає екземпляр із запису.
    /// </summary>
    /// <remarks>
    /// ⚠ У пакеті ловиться лише відмова (<see cref="EcrException"/>): вона не псує транзакцію (перевірки лише читають і
    /// беруть блокування). Збій бази — виняток усього пакета.
    /// </remarks>
    private static async Task TxStepAsync(PatchItem item, bool isolate, Func<Task> step)
    {
        if (!isolate)
        {
            await step().ConfigureAwait(false);
            return;
        }

        try
        {
            await step().ConfigureAwait(false);
        }
        catch (EcrException ex)
        {
            item.TxFailure = ex;
        }
    }

    /// <summary>
    /// Перша дія транзакції запису: спільне блокування аркуша × періоду і стан
    /// аркуша, прочитаний ПІД ним.
    /// </summary>
    /// <remarks>
    /// ⛔ Що було. <see cref="EnsureAccessAsync"/> читав стан аркуша поза
    /// транзакцією, під RCSI — тобто бачив останній ЗАФІКСОВАНИЙ стан. Подання,
    /// що йшло паралельно, до свого коміту лишало аркуш <c>Draft</c>, правка
    /// проходила, і в підсумку була прийнята й зажурналізована, але в зріз
    /// подання не потрапила (<c>docs/build/UX-PASS-2026-09-23.md</c>). Те саме —
    /// коли правка перевірила права ДО подання, а писала ПІСЛЯ його коміту.
    ///
    /// ⚠ Що стало. Подання тримає виняткове блокування того самого ключа від
    /// початку до коміту (<c>SubmitSheetHandler</c>), тож тут є рівно два
    /// варіанти: подання ще не почалося — правка пише, і подання, взявши
    /// блокування після її коміту, її прочитає; або подання вже зафіксоване —
    /// стан тут <c>Submitted</c>, і правку відхилено тією самою відмовою, що й
    /// у <see cref="EnsureAccessAsync"/>. Проміжного варіанта більше немає.
    ///
    /// ⚠ Правки між собою НЕ серіалізуються — блокування спільне.
    ///
    /// ⛔ `C3b`: крім батчу, що СТВОРЮЄ рядки. Спільне блокування сумісне саме з
    /// собою, тож два такі батчі тримали б його одночасно, обидва пройшли б
    /// стелю <c>MaxDynamicRows</c> за прочитаним ДО транзакції числом рядків і
    /// обидва вставили б — стелю перевищено (<c>PatchCellsRowLimitRaceTests</c>).
    /// Тому батч із новими рядками в таблиці зі стелею
    /// (<see cref="CreatesRowsUnderCeiling"/>) спершу бере ВИНЯТКОВЕ блокування — те саме,
    /// що <c>CreateRowHandler</c> після `C3`, — і перераховує рядки вже під ним
    /// (<see cref="EnsureRowLimitUnderLockAsync"/>). Спільне нижче тим самим
    /// власником видається одразу й лише читає стан. Ціна: такий батч чекає на
    /// правки й подання ЦЬОГО аркуша за ЦЕЙ період, а вони — на нього; звичайні
    /// правки без нових рядків, як і раніше, між собою не чекають.
    /// </remarks>
    private async Task EnsureSheetStillEditableAsync(
        RequestContext context, CellChangeLists changes, CancellationToken ct, SheetEditEntry? entered = null)
    {
        if (entered is not null)
        {
            // ✎ D-603/D-118 (пакет): блокування вже взято пакетом (ISheetEditGate.EnterEditsAsync) — ті самі відмови в тому
            // самому порядку: структура, версія під нею, (дзеркала немає — нових рядків немає), аркуш, стан під ним.
            if (entered.StructureRefusal is { } structure)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(structure);
            }

            DocumentStructure.EnsureUnchanged(entered.Version, context.Instance.TemplateVersionId, context.Instance.DocumentId);
            await PrepareRowMirrorAsync(context, ct).ConfigureAwait(false);

            if (entered.SheetRefusal is { } sheet)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(sheet);
            }

            var lockedStatus = entered.Status
                               ?? throw new InvalidOperationException("Пакет блокувань: стан аркуша не прочитано.");
            if (context.InstancePeriodGoverns)
            {
                CheckSheetStatus(lockedStatus, changes, context.Profile);
            }

            NoteSubmitted(context, [new(context.PeriodKey.Value, lockedStatus)]);

            CheckLockedColumnPeriods(
                new Dictionary<int, DocumentStatus> { [context.PeriodKey.Value] = lockedStatus },
                context.ColumnPeriods, context.AnnualPeriods, changes, context.Profile, context.AnnualTextOnly, context.DependentInputWritten,
                context.Table.SheetDefId, context.ApprovedBeforeRows);
            return;
        }

        // ⛔ L6-02: структура документа — ПЕРШОЮ, до блокування аркуша. Перенос
        // версії тримає її винятково, тож запис або йде до переносу цілком, або
        // бачить нову версію і відмовляє, а не пише під старим `ColumnDefId`.
        DocumentStructure.EnsureUnchanged(
            context.Held is { } locks
                ? locks.StructureVersion
                : await sheetGate.EnterStructureForPeriodAsync(context.Instance.DocumentId, exclusive: false, context.Instance.PeriodKey, ct).ConfigureAwait(false),
            context.Instance.TemplateVersionId,
            context.Instance.DocumentId);

        // ✎ B134: екземпляри року для дзеркальних нових рядків — під блокуванням структури, до блокувань аркуша.
        await PrepareRowMirrorAsync(context, ct).ConfigureAwait(false);

        // ⛔ Q-17: ВСІ задіяні періоди (власний, місячні колонки інших місяців, річний агрегат) беруться
        // у ЗРОСТАЮЧОМУ порядку ключа. Власний-першим давав дедлок: PATCH з перегляду 3 у колонку місяця 5 тримав 3 і
        // чекав 5, а PATCH з перегляду 5 у колонку місяця 3 — навпаки. Виняткове блокування рядків (стеля) береться
        // на місці власного періоду в тому ж порядку.
        var lockedStatuses = new Dictionary<int, DocumentStatus>();

        // ✎ B79 (квіз 16.11): аркуші-ЧИТАЧІ стовпців із залежними — спільні замки за місяці року разом із замками аркуша
        // правки в каноничному порядку (аркуш ↑, копія ↑, період ↑); власні кроки — як були, у своєму місці порядку.
        var plan = LockPlanOf(context);
        var together = context.Held is { } held
            ? plan.ToDictionary(s => s, s => held.Statuses[new SheetPeriod(s.SheetDefId, s.CopyId, s.Period)])
            : new Dictionary<DependentReaderLocks.Step, DocumentStatus>();
        foreach (var (step, locked) in together.Where(s => !s.Key.Reader))
        {
            lockedStatuses[step.Period] = locked;
        }

        var readerStatuses = together.Count > 0
            ? together.Where(s => s.Key.Reader).ToDictionary(s => (s.Key.SheetDefId, s.Key.CopyId, s.Key.Period), s => s.Value)
            : await DependentReaderLocks
            .EnterAsync(
                sheetGate, context.Instance.DocumentId, plan,
                async lockedPeriod =>
                {
                    // ✎ B134: дзеркальне створення — виняткове блокування КОЖНОГО періоду екземплярів року, як у POST rows.
                    if (NeedsRowLock(context, lockedPeriod))
                    {
                        // ⛔ Y7-03: відмова «зайнято» — про рядки, а не про подання (див. `RowWriteLock`).
                        // ✎ B134 (F13 D1): саме ЦЕЙ період циклу — X на кожен місяць дзеркала, а не лише на свій.
                        await RowWriteLock
                            .EnterAsync(
                                sheetGate, context.Instance.DocumentId, context.Table.SheetDefId, new PeriodKey(lockedPeriod), ct,
                                context.Instance.SheetCopyId)
                            .ConfigureAwait(false);
                    }

                    // RS: копія аркуша — власне блокування й власний стан (у кожному періоді та сама копія).
                    lockedStatuses[lockedPeriod] = await sheetGate
                        .EnterEditOfAsync(
                            context.Instance.DocumentId, context.Table.SheetDefId, new PeriodKey(lockedPeriod),
                            context.Instance.SheetCopyId, ct)
                        .ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);

        var status = lockedStatuses[context.PeriodKey.Value];
        NoteSubmitted(context, lockedStatuses);
        EnsureNewRowsShown(context, status);

        // ✎ P2-A: стан аркуша ПЕРІОДУ ЕКЗЕМПЛЯРА керує записом, лише коли в батчі є його комірка; комірки місячних
        // колонок інших місяців підлягають станам своїх періодів (нижче). Блокування періоду екземпляра береться
        // завжди — порядок блокувань незмінний.
        if (context.InstancePeriodGoverns)
        {
            CheckSheetStatus(status, changes, context.Profile, RowsToCreate(context).Count > 0);
        }

        CheckLockedColumnPeriods(
            lockedStatuses, context.ColumnPeriods, context.AnnualPeriods, changes, context.Profile, context.AnnualTextOnly,
            context.DependentInputWritten, context.Table.SheetDefId, context.ApprovedBeforeRows);

        // ✎ B79 (квіз 16.11): місяць аркуша-читача, затверджений між рішенням і цим замком, відхиляє запис (з `sheets`).
        DependentReaderLocks.ThrowIfLocked(
            context.DependentReaderSheets, context.AnnualPeriods, readerStatuses,
            changes.Upserts.Count + changes.Deletes.Count, context.ApprovedBeforeRows);

        EnsureIntegrationMonthsUnchanged(context, lockedStatuses, readerStatuses);
    }

    /// <summary>
    /// fx-integration-approved-month: a month submitted or approved between the decision and the locks. The answer is a
    /// conflict, not a refusal: the integration plans the write again from the present states, leaves the cells of that month
    /// out and writes the rest.
    /// </summary>
    private static void EnsureIntegrationMonthsUnchanged(
        RequestContext context, Dictionary<int, DocumentStatus> lockedStatuses,
        Dictionary<(int SheetDefId, long? CopyId, int Period), DocumentStatus> readerStatuses)
    {
        if (context.IntegrationOwnerMonths.Any(p => SourceMonthRule.Keeps(lockedStatuses[p]))
            || context.IntegrationShared.Exists(shared =>
                context.IntegrationSharedMonths.Any(p => DependentMonthsRule.Blocks(lockedStatuses[p])
                                                         && shared.OlderApprovals?.Contains((context.Table.SheetDefId, p)) != true)
                || readerStatuses.Any(r => DependentMonthsRule.Blocks(r.Value)
                                           && shared.Readers.Contains(r.Key.SheetDefId)
                                           && shared.OlderApprovals?.Contains((r.Key.SheetDefId, r.Key.Period)) != true)))
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.CellConflict,
                "The state of a month the write belongs to was changed while it was being prepared.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-0409.batchStale",
                    ["rowCount"] = "0",
                });
        }
    }

    /// <summary>
    /// ✎ D-603/D-118: план блокувань екземпляра — рівно структура й аркуш власного періоду (див.
    /// <see cref="EnsureSheetStillEditableAsync"/>): без нових рядків (стеля, дзеркала), місячних колонок інших періодів,
    /// річного агрегату й аркушів-читачів. Такі екземпляри пакета беруть блокування одним пакетом.
    /// </summary>
    private static bool LocksOnlyOwnSheet(RequestContext context)
        => context.Creations.Count == 0
           && context.ColumnPeriods.Count == 0
           && context.AnnualPeriods.Count == 0
           && context.DependentReaderSheets.Count == 0
           && context.IntegrationOwnerMonths.Count == 0
           && context.IntegrationSharedMonths.Count == 0
           && context.Instance.PeriodKey == context.PeriodKey.Value;

    /// <summary>Q-17: власний період + періоди колонок + річні періоди — без повторів, за зростанням ключа.</summary>
    private static SortedSet<int> AllInvolvedPeriods(RequestContext context)
    {
        var all = new SortedSet<int>(context.ColumnPeriods);
        all.UnionWith(context.AnnualPeriods);
        all.UnionWith(context.IntegrationOwnerMonths);
        all.UnionWith(context.IntegrationSharedMonths);
        all.UnionWith(context.IntegrationNewRowMonths);
        all.Add(context.PeriodKey.Value);
        if (context.MirrorInstances is { } mirror)
        {
            all.UnionWith(mirror.Select(i => i.PeriodKey));
        }

        return all;
    }

    /// <summary>
    /// Q-17: перевірка станів аркуша періодів колонок (кожен окремо) і річного агрегату за вже ВЗЯТИМИ блокуваннями.
    /// </summary>
    private void CheckLockedColumnPeriods(
        Dictionary<int, DocumentStatus> lockedStatuses,
        IEnumerable<int> columnPeriods,
        SortedSet<int> annualPeriods,
        CellChangeLists changes,
        AccessProfile profile,
        bool annualTextOnly = false,
        bool dependentInputWritten = false,
        int sheetDefId = 0,
        IReadOnlySet<(int SheetDefId, int Period)>? approvedBeforeRow = null)
    {
        foreach (var columnPeriod in columnPeriods)
        {
            CheckSheetStatus(lockedStatuses[columnPeriod], changes, profile);
        }

        if (annualPeriods.Count > 0)
        {
            // ✎ B79: стовпець із залежними розрахунками — місяць, затверджений між рішенням і цим замком, відхиляє запис
            // (затвердження бере той самий замок винятково); поданий місяць не блокує.
            if (dependentInputWritten)
            {
                DependentMonthsRule.ThrowIfLocked(
                    annualPeriods, lockedStatuses, changes.Upserts.Count + changes.Deletes.Count, sheetDefId, approvedBeforeRow);
            }

            // Решта річних комірок батчу (без залежних, текст якоря, нові рядки) — за річним агрегатом, як і було.
            // ⚠ Окремого «пропустити агрегат, якщо в батчі лише стовпці з залежними» немає (мутаційний прохід 16.11,
            // №14 — еквівалентна): такий батч не пише ні числа, ні нового рядка, тож annualTextOnly = true; затверджений
            // місяць уже відхилено вище, а поданий агрегат пропускає виняток AN-142 нижче — результат той самий.
            var aggregate = AnnualPeriodRule.AggregateStatus(annualPeriods.Select(p => lockedStatuses[p]));

            // AN-142: текст якоря править і Submitted-аркуш; Approved (і Draft-чернетка без поблажок) - як було.
            if (annualTextOnly && aggregate == DocumentStatus.Submitted)
            {
                return;
            }

            CheckSheetStatus(aggregate, changes, profile);
        }
    }

    /// <summary>
    /// EA-B: передача зрізу повторно — під блокуванням аркуша, у транзакції запису.
    /// </summary>
    /// <remarks>
    /// ⛔ Рішення про права прийняте ПОЗА транзакцією, а передачу можуть відкликати,
    /// позначити «Заповнено» чи «Валідовано» між ним і комітом. Тому тут факти читаються
    /// знову, під спільними блокуваннями <c>REPEATABLEREAD</c> (переходи чекають цю транзакцію), і ті самі правила
    /// <see cref="EditAssignmentGuard"/> застосовуються до колонок, що пишуться. Відмова —
    /// та сама форма <c>ECR-ACCS-0403</c>, що й у <see cref="CheckSheetStatus"/>.
    ///
    /// ⚠ Дві умови відмови: з'явилася заборона передачі (Filled/Validated/Expired/LockedByOwner)
    /// АБО колонка була дозволена САМЕ передачею, а тепер передача не піднімає (відкликана,
    /// делегатор вимкнений). Без другої умови відкликання між рішенням і комітом пропускало б правку.
    /// </remarks>
    private async Task EnsureAssignmentsHoldAsync(
        RequestContext context, CellChangeLists changes, CancellationToken ct)
    {
        var deniedReason = await FindAssignmentDenialAsync(context, ct).ConfigureAwait(false);
        if (deniedReason is null)
        {
            return;
        }

        var denied = changes.Upserts.Count + changes.Deletes.Count;

        throw new AccessDeniedException(
            "ECR-ACCS-0403",
            $"Заборонених комірок у батчі: {denied}. Причина першої: {deniedReason}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.deniedCells",
                ["deniedCount"] = denied.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["reason"] = deniedReason.ToString(),
            });
    }

    /// <summary>Причина, з якої передача під блокуванням забороняє запис; <c>null</c> — запис дозволено.</summary>
    private async Task<EditDenyReason?> FindAssignmentDenialAsync(RequestContext context, CancellationToken ct)
    {
        var needed = context.AssignmentsPresent || context.LiftedColumns.Count > 0;
        var gate = await ReadAssignmentGateAsync(context.Profile, context.Instance.DocumentId, needed, ct)
            .ConfigureAwait(false);

        return gate is null ? null : AssignmentDenial(context, gate);
    }

    /// <summary>
    /// Факти передач документа під блокуванням; <c>null</c> — перевірка не потрібна
    /// (симуляція, системний шлях, немає сховища).
    /// </summary>
    private async Task<EditAssignmentGateFacts?> ReadAssignmentGateAsync(
        AccessProfile profile, long documentId, bool needed, CancellationToken ct)
    {
        if (!needed || profile.IsSimulation || profile.IsIntegrationWriter)
        {
            return null;
        }

        // ⛔ fail-closed: у документа є передачі (або правку дозволила саме передача), а сховища
        // для повторної перевірки немає — писати не можна. У проді сховище вприснуте завжди
        // (DependencyInjection); `null` можливий лише в тестових фабриках.
        if (assignments is null)
        {
            throw new InvalidOperationException(
                "Передачі зрізу діють, але сховища для повторної перевірки під блокуванням немає.");
        }

        return await assignments.ReadFactsForGateAsync(documentId, profile.UserId, ct).ConfigureAwait(false);
    }

    private EditDenyReason? AssignmentDenial(RequestContext context, EditAssignmentGateFacts gate)
    {
        var profile = context.Profile;

        if (gate.Facts.Count == 0 && context.LiftedColumns.Count == 0)
        {
            return null;
        }

        var sheetCode = context.Snapshot.Sheets.FirstOrDefault(s => s.Id == context.Table.SheetDefId)?.Code;
        var utcNow = clock.UtcNow;

        var codes = context.Updates.Concat(context.Creations)
            .SelectMany(r => r.Cells.Select(c => c.ColumnCode))
            .Distinct(StringComparer.Ordinal);

        foreach (var code in codes)
        {
            if (!context.ColumnDefs.TryGetValue(code, out var column))
            {
                continue;
            }

            var facts = EditAssignmentGuard.Evaluate(
                profile.UserId,
                gate.OwnerUserId,
                isIntegrationWriter: false,
                gate.Facts,
                new EditSliceFacts(
                    sheetCode, context.Table.Code, context.PeriodKey, column.IsMonthColumn, column.MonthNumber),
                utcNow, context.Instance.ProjectId is { } projectId && profile.PassesExclusiveAt(
                    new((projectId, context.Instance.DocumentId, gate.OwnerUserId), context.Table.SheetDefId, context.Table.Id, column.Id), sheetCode, context.PeriodKey, column.IsMonthColumn ? column.MonthNumber : null));

            if (facts.Lock != EditDenyReason.None)
            {
                return facts.Lock;
            }

            if (context.LiftedColumns.Contains(column.Id) && !facts.DelegatedWrite)
            {
                return EditDenyReason.InsufficientGrantLevel;
            }
        }

        return null;
    }

    /// <summary>
    /// ✎ B75: блокування рядків — повторно під уже взятим замком аркуша періоду екземпляра (див.
    /// <see cref="RowLocks.RowLockRecheck"/>).
    /// </summary>
    private async Task EnsureRowsNotLockedAsync(RequestContext context, CellChangeLists changes, CancellationToken ct)
    {
        var locked = await RowLocks.RowLockRecheck
            .LockedAsync(
                sheetGate, rowLocks, context.Profile, context.Instance.DocumentId, context.PeriodKey.Value, clock.UtcNow, ct)
            .ConfigureAwait(false);

        RowLocks.RowLockRecheck.ThrowIfLocked(
            locked, context.Instance.SheetCopyId, SheetCodeOf(context), context.Table.Code,
            context.Updates.Concat(context.Creations).Select(r => r.RowKey),
            changes.Upserts.Count + changes.Deletes.Count);
    }

    /// <summary>✎ B75: код аркуша таблиці контексту; <c>null</c> — невідомий (перевірка блокувань тоді fail-closed).</summary>
    private static string? SheetCodeOf(RequestContext context)
        => context.Snapshot.Sheets.FirstOrDefault(s => s.Id == context.Table.SheetDefId)?.Code;

    /// <summary>Remembers the submitted months of this attempt (a repeat of the transaction starts anew).</summary>
    private static void NoteSubmitted(RequestContext context, IEnumerable<KeyValuePair<int, DocumentStatus>> locked)
    {
        context.SubmittedPeriods.Clear();
        if (context.Profile.IsIntegrationWriter)
        {
            context.SubmittedPeriods.UnionWith(locked.Where(s => s.Value == DocumentStatus.Submitted).Select(s => s.Key));
        }
    }

    /// <summary>
    /// Аркуш, поданий чи затверджений під блокуванням, — відмова. A submitted one lets values of a source through
    /// (<see cref="SourceMonthRule"/>).
    /// </summary>
    private static void CheckSheetStatus(
        DocumentStatus status, CellChangeLists changes, AccessProfile profile, bool createsRows = false)
    {
        if (SourceMonthRule.LetsThrough(profile, status) && !(createsRows && SourceMonthRule.KeepsRows(status)))
        {
            return;
        }

        var reason = status switch
        {
            DocumentStatus.Submitted => (EditDenyReason?)EditDenyReason.DocumentSubmitted,
            DocumentStatus.Approved => EditDenyReason.DocumentApproved,
            _ => null,
        };

        if (reason is null)
        {
            return;
        }

        var denied = changes.Upserts.Count + changes.Deletes.Count;

        // ⚠ Той самий код, ключ і форма подробиць, що й у `EnsureAccessAsync`:
        // для людини це та сама відмова, хоч би на якому кроці її спіймали.
        throw new AccessDeniedException(
            "ECR-ACCS-0403",
            $"Заборонених комірок у батчі: {denied}. Причина першої: {reason}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.deniedCells",
                ["deniedCount"] = denied.ToString(System.Globalization.CultureInfo.InvariantCulture),
                // ⛔ B-06: `["detail"] = null` тут давав у `problem+json`
                // другий `detail: null`, який перекривав локалізований.
                ["reason"] = reason.ToString(),
            });
    }

    /// <summary>
    /// `C3b`: стеля <c>MaxDynamicRows</c> — повторно, за числом рядків,
    /// прочитаним ПІСЛЯ виняткового блокування аркуша.
    /// </summary>
    /// <remarks>
    /// ⚠ Кличеться лише після <see cref="EnsureSheetStillEditableAsync"/>: без
    /// виняткового блокування це знову «порахував — вставив» із вікном між ними.
    /// Під RCSI окремий запит бачить усе, що зафіксували попередні власники
    /// блокування, поки ми на нього чекали.
    /// </remarks>
    private async Task EnsureRowLimitUnderLockAsync(
        PatchCellsRequest request, RequestContext context, CancellationToken ct)
    {
        if (!CreatesRowsUnderCeiling(context))
        {
            return;
        }

        // ✎ B134 (D-457 п.3): у дзеркальному режимі стеля — за якорем (авторитетний склад року).
        if (context.MirrorAnchor is { } anchor)
        {
            var anchorRows = await rowStore
                .GetRowIdsAsync(anchor.TableInstanceId, new PeriodKey(anchor.PeriodKey), ct)
                .ConfigureAwait(false);
            CheckRowLimit(context, anchorRows.Count, RowsToCreate(context).Count(r => !anchorRows.ContainsKey(r.RowKey)));
            return;
        }

        var existing = await rowStore
            .GetRowIdsAsync(request.TableInstanceId, context.PeriodKey, ct)
            .ConfigureAwait(false);

        CheckRowLimit(context, existing.Count);
    }

    /// <summary>Стеля <c>MaxDynamicRows</c> за числом рядків, прочитаним під блокуванням.</summary>
    private static void CheckRowLimit(RequestContext context, int existing, int? adding = null)
    {
        var added = adding ?? RowsToCreate(context).Count;
        if (context.Table.MaxDynamicRows is { } maxRows && existing + added > maxRows)
        {
            throw DynamicRowLimitExceeded(context.Table, existing, added, maxRows);
        }
    }

    /// <summary>
    /// Чи батч створює рядки в таблиці зі стелею <c>MaxDynamicRows</c> — лише
    /// тоді потрібне виняткове блокування (`C3b`).
    /// </summary>
    /// <remarks>
    /// ⚠ Без стелі захищати нічого: дубль ключа ловить унікальний індекс
    /// (<c>ECR-ROW-0409</c> зі сховища), а <c>Ordinal</c> нові рядки PATCH і так
    /// отримують однаковий (<c>0</c>, <see cref="MaterializeNewRowsAsync"/>).
    /// Такий батч лишається під спільним блокуванням і не чекає на сусідів.
    /// </remarks>
    private static bool CreatesRowsUnderCeiling(RequestContext context)
        => RowsToCreate(context).Count > 0
           && context.Table.AllowsDynamicRows
           && context.Table.MaxDynamicRows is not null;

    /// <summary>
    /// Кореляція запиту для <c>aud.CellChange.CorrelationId</c> (L6-14); <c>null</c> —
    /// виклик поза запитом (фонова задача без автора), де <see cref="ICurrentUser.CorrelationId"/>
    /// за контрактом кидає.
    /// </summary>
    /// <remarks>
    /// ⛔ Доти колонка була <c>null</c> на КОЖНОМУ рядку: зв'язати правку в журналі з
    /// рядком логу сервера (і з відповіддю, яку бачив користувач) було нічим.
    /// </remarks>
    private string? AuditCorrelationId()
    {
        try
        {
            return string.IsNullOrWhiteSpace(currentUser.CorrelationId) ? null : currentUser.CorrelationId;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// ⚠ Постановка перерахунку. Момент задає планувальник
    /// (<see cref="IBackgroundJobScheduler.EnlistsInCallerTransaction"/>, MI-02 (в)):
    /// черга в базі — останнім оператором транзакції запису; Quartz у пам'яті —
    /// ПІСЛЯ коміту, інакше воркер почав би читати рядки, яких ще не видно.
    /// </summary>
    /// <remarks>
    /// ⛔ Задача — <c>IFormulaRecalculationJob</c>, а не <c>IRecalculationJob</c>.
    /// Раніше сюди ставилася задача МЕТОДОЛОГІЙ, тіла якої вона не розуміє:
    /// її запит має <c>ProjectId</c>/<c>DocumentId</c>, а тут надсилався
    /// <c>TableInstanceId</c>. Розбір давав нулі, і після кожної правки в
    /// чергу лягала задача, яка не могла зробити нічого (`A7-63`).
    ///
    /// ⛔ Змінені комірки передаються ЯВНО: саме вони — насіння каскаду. Без
    /// них перерахунок був би повним на кожну правку, і граф залежностей
    /// коштував би, не даючи нічого.
    ///
    /// ⛔ `BE-05`: результат більше НЕ відкидається — він їде клієнтові
    /// (<see cref="PatchCellsResponse.RecalculationJobId"/>), інакше статус-рядок
    /// сітки міг би лише вгадувати таймером, коли обчислені колонки оновилися.
    ///
    /// ⛔ <paramref name="editorUserId"/> передається в <c>createdByUserId</c>, і
    /// це не косметика: <c>GetJobStatusHandler</c> пускає до стану чужої задачі
    /// лише за правом <c>System.ViewHealth</c>, а автора ВЛАСНОЇ — завжди
    /// (Q-156). Без цього аргументу задача лишалася б системною (без автора), і
    /// редактор отримував би <c>403</c> на першому ж опитуванні
    /// ідентифікатора, який сервер щойно сам йому й віддав — рівно дефект
    /// <c>S-28</c>, лише для перерахунку замість експорту.
    /// <para>
    /// ⛔ O1 (I2 ФВ-9.8): злиття за документо-періодом і автором
    /// (<see cref="Ports.FormulaRecalculationTarget"/>) — масив <c>Cells</c> дописується
    /// в задачу, що ще чекає, замість окремої задачі на кожен PATCH.
    /// </para>
    /// </remarks>
    private async Task<string> EnqueueRecalculationAsync(
        PatchCellsRequest request,
        long documentId,
        IReadOnlyList<RecalculationSeed> seeds,
        int editorUserId,
        CancellationToken ct,
        long? tableInstanceId = null,
        int? periodKey = null)
    {
        var (target, payload) = RecalculationJobOf(request, documentId, seeds, editorUserId, tableInstanceId, periodKey);
        return await jobs.EnqueueCoalescedAsync<Ports.IFormulaRecalculationJob>(target, payload, ct, createdByUserId: editorUserId)
            .ConfigureAwait(false);
    }

    /// <summary>Ціль і payload задачі перерахунку формул — одні для поштучної й пакетної постановки.</summary>
    private (string TargetKey, object? Payload) RecalculationJobOf(
        PatchCellsRequest request,
        long documentId,
        IReadOnlyList<RecalculationSeed> seeds,
        int editorUserId,
        long? tableInstanceId,
        int? periodKey)
    {
        // ✎ Q-17: задача ФІЗИЧНОГО екземпляра (власника) — коли насіння з його адресами; без параметрів — екземпляр запиту.
        var instanceId = tableInstanceId ?? request.TableInstanceId;
        var period = periodKey ?? request.PeriodKey;
        return (
            Ports.FormulaRecalculationTarget.Of(documentId, period, editorUserId),
            new
            {
                DocumentId = documentId,
                TableInstanceId = instanceId,
                PeriodKey = period,
                Cells = ClosedPeriodEditSeeds.Cells(seeds, period, instanceId, uow), // P-1201-LIMITS
            });
    }

    /// <summary>Насіння каскаду: адреси всіх записаних і стертих комірок батчу.</summary>
    /// <remarks>
    /// ⚠ Виділено з <see cref="EnqueueRecalculationAsync"/> окремим методом
    /// (`DAT-05`), щоб поштучний запис і книга (<see cref="HandleWorkbookAsync"/>,
    /// одна задача на книгу в <c>ExcelImporter</c>) брали насіння з ОДНОГО місця.
    /// Два обчислення того самого переліку — це два переліки, які колись розійдуться.
    /// </remarks>
    /// <param name="changes">Застосовані зміни.</param>
    /// <param name="defaultColumns">
    /// ✎ B131 (D-491): колонки таблиці з придатним дефолтом (<see cref="Recalculation.ColumnDefaultValues.SeedColumns"/>).
    /// Новий рядок батчу (<see cref="CellChangeLists.NewRowIds"/>) дає насіння і в них, навіть незаписаних: дефолт
    /// входить в агрегати. Без дефолтів — лише записані/стерті комірки, як і доти.
    /// </param>
    private static List<RecalculationSeed> BuildRecalculationSeeds(
        CellChangeLists changes, IReadOnlyList<int>? defaultColumns = null)
        => changes.Upserts
            .Select(u => u.Address)
            .Concat(changes.Deletes)
            .Select(a => new RecalculationSeed(a.TableRowId, a.ColumnDefId))
            .Concat(NewRowDefaultSeeds(changes.NewRowIds, defaultColumns))
            .Distinct()
            .ToList();

    /// <summary>✎ B131: насіння «новий рядок × колонка з придатним дефолтом» (D-491); без нових рядків чи дефолтів — порожньо.</summary>
    private static IEnumerable<RecalculationSeed> NewRowDefaultSeeds(
        IReadOnlyList<long>? newRowIds, IReadOnlyList<int>? defaultColumns)
        => newRowIds is not { Count: > 0 } || defaultColumns is not { Count: > 0 }
            ? []
            : newRowIds.SelectMany(rowId => defaultColumns.Select(c => new RecalculationSeed(rowId, c)));

    /// <summary>Підсумкова відповідь: застосовані комірки, нові версії рядків, повідомлення валідації.</summary>
    /// <remarks>
    /// ⚠ `WR-04` п. 4: версії рядків більше НЕ перечитуються після коміту.
    /// Відповідь — це стан рядків, прочитаний на початку (<c>GetRowsAsync</c>),
    /// поверх якого лягають нові версії «торкнутих» рядків, що повернуло саме
    /// сховище (<c>OUTPUT inserted.RowVersion</c>): і захоплених, і нових, і
    /// рядків без заявленої версії. Форма та сама — усі живі рядки таблиці.
    ///
    /// ⚠ Різниця з перечитуванням одна, і її названо: рядок, якого батч НЕ
    /// торкався, а хтось інший змінив паралельно, у відповіді має версію на
    /// початок запиту, а не на кінець. Клієнт від цього нічого не втрачає: з
    /// такою версією його наступна правка того рядка отримає звичайний
    /// <c>ECR-CELL-0409</c>, як отримала б і без відповіді.
    ///
    /// ⚠ Читання лишається запасним шляхом рівно для записаного рядка, якого
    /// сховище не назвало (зник між записом і «дотиком»).
    /// </remarks>
    private async Task<PatchCellsResponse> BuildResponseAsync(
        PatchCellsRequest request,
        RequestContext context,
        CellChangeLists changes,
        List<Validation.ValidationMessage> messages,
        string? recalculationJobId,
        CancellationToken ct)
    {
        var newVersions = await TouchedRowVersionsAsync(request.TableInstanceId, context, changes, ct)
            .ConfigureAwait(false);

        var response = ToResponse(changes, messages, recalculationJobId, newVersions, OutOfWindowKeys(context, changes));
        return context.ClosedToNewRows is not { Count: > 0 } closed
            ? response
            : response with
            {
                LeftOut = await RowsLeftOut
                    .ToldAsync(
                        rowStore, access, periods, context.Profile, context.Instance, context.Table, closed,
                        [.. RowsToCreate(context).Select(row => row.RowKey)], currentUser.Language, ct)
                    .ConfigureAwait(false),
            };
    }

    /// <summary>
    /// AN-162: версії ЛИШЕ рядків, яких торкнувся запит (оновлені, нові) - не всієї таблиці (на HSE401 це 6 428 ключів,
    /// 148 КБ на одну правку). Клієнт зливає їх у свій кеш, не замінює мапу.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> TouchedRowVersionsAsync(
        long tableInstanceId, RequestContext context, CellChangeLists changes, CancellationToken ct)
    {
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        var unnamed = new List<string>();
        foreach (var id in changes.Touched)
        {
            if (!changes.RowKeyById.TryGetValue(id, out var rowKey))
            {
                continue;
            }

            if (changes.NewRowVersions?.GetValueOrDefault(id) is { } written)
            {
                versions[rowKey] = written;
            }
            else
            {
                unnamed.Add(rowKey);
            }
        }

        if (unnamed.Count > 0)
        {
            // The safe path for a written row without a version. The store names every row it claims or touches, so no write of the product comes here.
            var all = await rowStore.GetRowVersionsAsync(tableInstanceId, context.PeriodKey, ct).ConfigureAwait(false);
            foreach (var rowKey in unnamed)
            {
                if (all.TryGetValue(rowKey, out var version))
                {
                    versions[rowKey] = version;
                }
            }
        }

        return versions;
    }

    /// <summary>Відповідь на батч одного екземпляра.</summary>
    private static PatchCellsResponse ToResponse(
        CellChangeLists changes,
        List<Validation.ValidationMessage> messages,
        string? recalculationJobId,
        IReadOnlyDictionary<string, string> newVersions,
        IReadOnlyList<string>? outOfWindow = null)
    {
        return new PatchCellsResponse(
            AppliedCells: changes.Upserts.Count + changes.Deletes.Count,
            RowVersions: newVersions,
            // Повідомлення, які запис НЕ блокують, повертаються клієнтові:
            // інакше про них ніхто б не дізнався, і сенс рівнів зник би.
            Validation: messages
                .Select(m => new ValidationMessageDto(
                    m.Severity.ToString(), m.RuleCode, m.Message, m.RowKey, m.ColumnCode, m.Methodologies))
                .ToList(),

            // ⚠ `BE-05`: передається ЯК Є, без перетворення порожнього рядка на
            // `null` і навпаки. Джерело значення одне — гілка постановки вище.
            RecalculationJobId: recalculationJobId,
            OutOfWindow: outOfWindow);
    }

    /// <summary>
    /// <c>rowKey:columnCode</c> записаних комірок, позначених <c>Warn</c> поза
    /// вікном (<c>ФВ-2.16</c>, <c>D-239</c>); порядок стабільний.
    /// </summary>
    private static List<string> OutOfWindowKeys(RequestContext context, CellChangeLists changes)
    {
        if (context.OutOfWindow.Count == 0)
        {
            return [];
        }

        var codeById = context.Columns.ToDictionary(c => c.Value, c => c.Key);
        var written = changes.Upserts.Select(u => u.Address).Concat(changes.Deletes).ToHashSet();

        return [.. context.OutOfWindow
            .Where(a => written.Contains(a)
                        && changes.RowKeyById.ContainsKey(a.TableRowId)
                        && codeById.ContainsKey(a.ColumnDefId))
            .Select(a => $"{changes.RowKeyById[a.TableRowId]}:{codeById[a.ColumnDefId]}")
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>Валідує змінені комірки і правила рівня рядка.</summary>
    /// <remarks>
    /// <c>registryFields</c> — знімок полів довідника для <c>REGFIELD</c> (D16-04). Будується з
    /// Lookup-комірок самого батчу (<c>upserts</c>), а не зі зрізу бази: правило
    /// комірки бачить лише своє значення, правило рядка —
    /// <see cref="PatchRowValidationContext"/>, тобто лише надіслане. Ключ —
    /// id ЗАПИСУ довідника, тож тимчасові від'ємні id нових рядків (`DAT-04`)
    /// на знімок не впливають.
    /// </remarks>
    private List<Validation.ValidationMessage> Validate(
        Domain.Entities.Configuration.TemplateVersionSnapshot snapshot,
        int tableDefId,
        PatchCellsRequest request,
        List<CellRecord> upserts,
        IReadOnlyDictionary<long, string> byRowId,
        IReadOnlyDictionary<string, Ecr.Expressions.Evaluation.ExpressionValue> headerValues,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, Ecr.Expressions.Evaluation.ExpressionValue>>? registryFields,
        Func<CellAddress, bool>? manualOverride = null)
    {
        var table = snapshot.Sheets
            .SelectMany(s => s.Tables)
            .FirstOrDefault(t => t.Id == tableDefId);

        IReadOnlyList<Domain.Entities.Configuration.ValidationRule> rules =
            table?.ValidationRules ?? [];

        // ⚠ Мапа — з `CellChangeLists.RowKeyById`, а не з прочитаних до запису
        // `RowIds`: там є і нові рядки батчу (під тимчасовими адресами,
        // `DAT-04` п. 1), тож відмова тепер називає рядок, а не лише колонку.
        var messages = new List<Validation.ValidationMessage>();

        foreach (var record in upserts)
        {
            if (!snapshot.ColumnsById.TryGetValue(record.Address.ColumnDefId, out var column))
            {
                continue;
            }

            var rowKey = byRowId.GetValueOrDefault(record.Address.TableRowId);
            // ✎ D-461: ручне значення в комірці формули — структурна перевірка без «обчислювана не приймає запису».
            foreach (var message in validation.ValidateCell(
                         column, record.Value, rules, headerValues, currentUser.Language, registryFields,
                         manualOverride?.Invoke(record.Address) == true))
            {
                messages.Add(message with { RowKey = rowKey });
            }
        }

        // Правила рівня рядка виконуються після коміркових і запис НЕ блокують:
        // рядок може бути незавершеним посеред заповнення, і це нормальний стан.
        foreach (var row in request.Rows)
        {
            // ⛔ A1-07: значення — ТИПІЗОВАНІ тим самим розбором, що й запис
            // (`CellValueReader.Read` у `Distribute`, культура користувача), а не
            // сирі з запиту: клієнт шле Decimal РЯДКОМ, і як Text `[A] > 0` давало
            // `#VALUE` → Warning `ECR-VAL-RULE` на коректних даних.
            var typed = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in upserts)
            {
                if (byRowId.GetValueOrDefault(record.Address.TableRowId) == row.RowKey
                    && snapshot.ColumnsById.TryGetValue(record.Address.ColumnDefId, out var rowColumn))
                {
                    typed[rowColumn.Code] = Ecr.Expressions.Evaluation.CellValueMapping.ToRuleValue(record.Value);
                }
            }

            messages.AddRange(validation
                .ValidateScope(
                    scope: 1, rules, new PatchRowValidationContext(
                        row.RowKey, typed,
                        row.Cells.Select(c => c.ColumnCode).ToHashSet(StringComparer.OrdinalIgnoreCase)),
                    headerValues,
                    currentUser.Language, registryFields, partialContext: true)
                .Select(m => m with { RowKey = row.RowKey }));
        }

        return messages;
    }

    /// <summary>The refusal of a save by the checks of its cells: one answer that names every refused cell.</summary>
    private static BusinessRuleException ValidationBlocked(
        List<Validation.ValidationMessage> blocking, Func<Validation.ValidationMessage, bool> visible)
        => new(
            "ECR-CELL-0422",
            $"Валідація відхилила запис: комірок із помилкою — {blocking.Count}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CELL-0422.validationBlocked",
                ["cellCount"] = blocking.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["cells"] = blocking
                    .Where(visible)
                    .Select(m => new { m.RowKey, m.ColumnCode, m.RuleCode, m.Message })
                    .ToList(),
            });

    /// <summary>
    /// fx-clear-required-cell: a stored value of a required column may be replaced, not removed, whatever empty is sent as: an
    /// explicit empty is refused by the check of the column itself, a deletion and a blank text are refused here.
    /// </summary>
    /// <remarks>
    /// A cell that has no value yet may stay without one: a row may be unfinished while it is being filled in, and submitting
    /// the sheet checks it. A manual value over a formula may be removed, the formula takes its place. An integration keeps its
    /// behaviour: a source that has no value any more removes the cell.
    /// </remarks>
    private async Task EnsureRequiredValuesKeptAsync(
        RequestContext context, PatchCellsRequest request, CellChangeLists changes,
        IReadOnlyDictionary<CellAddress, CellValueData> previous, CancellationToken ct)
    {
        if (context.Profile.IsIntegrationWriter)
        {
            return;
        }

        var blocking = new List<Validation.ValidationMessage>();
        foreach (var address in changes.Deletes.Concat(changes.Upserts.Where(u => IsBlankText(u.Value)).Select(u => u.Address)))
        {
            if (!context.Snapshot.ColumnsById.TryGetValue(address.ColumnDefId, out var column)
                || !column.IsRequired || column.IsComputed
                || !previous.TryGetValue(address, out var stored) || stored.IsEmpty || IsBlankText(stored))
            {
                continue;
            }

            var rowKey = changes.RowKeyById.GetValueOrDefault(address.TableRowId);
            blocking.AddRange(validation
                .ValidateCell(
                    column, CellValueData.Empty, [], new Dictionary<string, Ecr.Expressions.Evaluation.ExpressionValue>(),
                    currentUser.Language, null, false)
                .Where(m => m.BlocksSave)
                .Select(m => m with { RowKey = rowKey }));
        }

        if (blocking.Count > 0)
        {
            throw ValidationBlocked(
                blocking, await VisibleMessagesFilterAsync(context, request, blocking, ct).ConfigureAwait(false));
        }
    }

    private static bool IsBlankText(CellValueData value)
        => value.ValueString is { } text && string.IsNullOrWhiteSpace(text);

    /// <summary>Значення рядка з самого запиту — без звернення до сховища.</summary>
    /// <remarks>
    /// ⚠ Правило рівня рядка бачить те, що клієнт ЩОЙНО надіслав, а не те, що
    /// лежить у базі: перевіряти треба намір користувача, інакше повідомлення
    /// стосувалося б стану, який зараз перезаписується. Значення вже розібрані
    /// за типом колонки (див. <see cref="Validate"/>); стерта комірка — відсутня.
    /// </remarks>
    private sealed class PatchRowValidationContext(
        string rowKey, IReadOnlyDictionary<string, object?> values, IReadOnlySet<string> sentColumns)
        : Validation.IPartialValidationContext
    {
        // D-10/L-6: «надіслано» ≠ «має значення»: стерта комірка надіслана (відома,
        // порожня), ненадіслана — невідома, її правила рядка не оцінюють.
        public bool IsKnown(string? otherRowKey, string columnCode)
            => (otherRowKey is null || string.Equals(otherRowKey, rowKey, StringComparison.Ordinal))
               && (sentColumns.Contains(columnCode) || values.ContainsKey(columnCode));

        public object? GetCell(string columnCode) => values.GetValueOrDefault(columnCode);

        public object? GetCell(string otherRowKey, string columnCode)
            => string.Equals(otherRowKey, rowKey, StringComparison.Ordinal) ? GetCell(columnCode) : null;
    }

    /// <summary>
    /// Читає значення нових рядків ДО того, як рядки з'являться в базі.
    /// </summary>
    /// <remarks>
    /// ✎ `DAT-04` п. 1: рядки тепер створюються всередині транзакції запису
    /// (<see cref="MaterializeNewRowsAsync"/>), тож сирота від відмови вже не
    /// лишається за будь-якого порядку перевірок. Ранній розбір лишається —
    /// він задає ПОРЯДОК відмов (значення нових рядків — першими), на який
    /// спираються тести. Абзац нижче — історія, чому він з'явився.
    ///
    /// ⛔ <c>rowStore.CreateRowsAsync</c> пише рядок одразу й поза транзакцією
    /// <see cref="PersistChangesAsync"/>, а значення комірок розбирає лише
    /// <see cref="Distribute"/> — ПІСЛЯ вставки. Тож будь-яка відмова значення
    /// в батчі, що створює рядок (<c>abc</c> у числовій колонці, зайві знаки,
    /// переповнення цілої частини, невідома колонка), давала клієнтові
    /// <c>422</c>, а в <c>doc.TableRow</c> лишався порожній рядок-сирота:
    /// повтор того самого запиту падав уже на <c>ECR-ROW-0409</c> «рядок із
    /// таким ключем існує». Це порушує правило батчу «часткове застосування
    /// заборонене» (<c>PatchCellsRequest</c>, B04 §2.3). Розбір тут —
    /// той самий <see cref="ColumnOf"/> + <see cref="CellValueReader.Read"/>,
    /// що й у <see cref="Distribute"/>, тож відмова однакова, лише раніше.
    /// </remarks>
    private static void EnsureCreationValuesReadable(
        IReadOnlyList<PatchRow> creations, IReadOnlyDictionary<string, ColumnDef> columnDefs, System.Globalization.CultureInfo culture,
        HashSet<(string RowKey, int ColumnDefId)>? overrideCells = null)
    {
        foreach (var row in creations)
        {
            foreach (var cell in row.Cells)
            {
                var column = ColumnOf(columnDefs, cell.ColumnCode);

                if (!cell.IsEmpty)
                {
                    _ = overrideCells is { Count: > 0 } && overrideCells.Contains((row.RowKey, column.Id))
                        ? CellValueReader.ReadManualOverride(cell.Value, column, culture)
                        : CellValueReader.Read(cell.Value, column, culture);
                }
            }
        }
    }

    private static void Distribute(
        PatchRow row,
        long rowId,
        PeriodKey periodKey,
        IReadOnlyDictionary<string, ColumnDef> columnDefs,
        int tableDefId,
        List<CellRecord> upserts,
        List<CellAddress> deletes,
        System.Globalization.CultureInfo culture,
        HashSet<(string RowKey, int ColumnDefId)>? overrideCells = null)
    {
        foreach (var cell in row.Cells)
        {
            var column = ColumnOf(columnDefs, cell.ColumnCode);
            var address = new CellAddress(periodKey, rowId, column.Id);

            if (cell.IsEmpty)
            {
                upserts.Add(new CellRecord(address, TableDefId: tableDefId, CellValueData.Empty));
                continue;
            }

            // ⚠ Три різні операції (R-B4). `null` — стерти, і саме тому
            // читач повертає null, а не порожнє значення: «стерти» і «явна
            // порожнеча» — різні наміри, і зводити їх в один означає втратити
            // відмінність, яку користувач висловив свідомо.
            // ✎ D-461: ручне значення замість формули може бути текстом (текстова формула, напр. REGFIELD).
            var data = overrideCells is { Count: > 0 } && overrideCells.Contains((row.RowKey, column.Id))
                ? CellValueReader.ReadManualOverride(cell.Value, column, culture)
                : CellValueReader.Read(cell.Value, column, culture);

            if (data is null)
            {
                deletes.Add(address);
            }
            else
            {
                upserts.Add(new CellRecord(address, TableDefId: tableDefId, data));
            }
        }
    }

    /// <summary>Опис колонки за кодом; невідомий код — відмова, а не пропуск.</summary>
    private static ColumnDef ColumnOf(IReadOnlyDictionary<string, ColumnDef> columnDefs, string code)
        => columnDefs.TryGetValue(code, out var column)
            ? column
            : throw new BusinessRuleException(
                "ECR-CELL-0422",
                $"Колонки «{code}» немає в цій версії шаблону.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-0422.unknownColumn",
                    ["columnCode"] = code,
                });

    /// <summary>
    /// Записи журналу рядків (<c>aud.RowChange</c>) для нових рядків батчу: по одному на створений рядок, з тим самим
    /// походженням, що й значення цих рядків у <c>aud.CellChange</c>.
    /// </summary>
    internal static List<RowChangeRecord> RowAddedRecords(
        PatchCellsRequest request, TableInstanceRef instance, PeriodKey periodKey, IReadOnlyList<PatchRow> creations,
        IReadOnlyList<long> newIds, int userId, DateTime now, string? correlationId)
    {
        var records = new List<RowChangeRecord>(creations.Count);
        for (var i = 0; i < creations.Count; i++)
        {
            records.Add(new RowChangeRecord(
                now, instance.DocumentId, periodKey.Value, instance.TableInstanceId, instance.TableDefId, newIds[i],
                creations[i].RowKey, RowChangeAction.Added, userId, request.Origin, correlationId));
        }

        return records;
    }

    /// <summary>Записує журнал рядків; без сховища (прямі конструктори тестів) — нічого.</summary>
    private Task WriteRowAuditAsync(List<RowChangeRecord> records, CancellationToken ct)
        => rowAudit is null || records.Count == 0 ? Task.CompletedTask : rowAudit.WriteRowChangesAsync(records, ct);

    /// <summary>Записи аудиту для застосованого батчу.</summary>
    /// <remarks>
    /// ⛔ Три поля тут стояли константами і робили журнал непридатним рівно
    /// для того, заради чого його ведуть (директива №09 `W8`, пп. 4 і 6):
    /// <list type="bullet">
    /// <item><c>RowKey</c> — <c>string.Empty</c>: колонка, заведена «щоб
    /// журнал читався без join», не давала адреси взагалі;</item>
    /// <item><c>OldValue</c> — <c>null</c>: запис «стало 7» без «було 5» не
    /// відповідає на єдине питання, заради якого в журнал дивляться;</item>
    /// <item><c>IsLateEdit</c> — <c>false</c>: пізніх правок не бувало ніколи,
    /// хоч саме вони цікавлять того, хто звіряє звітність.</item>
    /// </list>
    /// Сховище (<c>AuditWriter</c>) при цьому писало всі три чесно — дефект
    /// був вище, у тому, що йому передавали.
    /// <para>
    /// ✎ D-447: <c>internal</c> — щоб позначки журналу (походження + перезапис) перевірялися тестом напряму,
    /// без сценарію книги з десятком підмін сховища.
    /// </para>
    /// </remarks>
    internal static List<CellChangeRecord> BuildAuditRecords(
        PatchCellsRequest request, List<CellRecord> upserts,
        List<CellAddress> deletes, int userId, DateTime now, long documentId,
        IReadOnlyDictionary<long, string> rowKeyById,
        IReadOnlyDictionary<CellAddress, CellValueData> previous,
        bool isLateEdit,
        string? correlationId,
        HashSet<CellAddress>? outOfWindow = null,
        IReadOnlySet<string>? overwrittenRowKeys = null,
        IReadOnlyDictionary<CellAddress, string>? overrideReasons = null,
        IReadOnlySet<CellAddress>? restored = null,
        IReadOnlySet<CellAddress>? sourced = null)
    {
        var records = new List<CellChangeRecord>(upserts.Count + deletes.Count);

        // ✎ AN-114 (D-338): свідомий перезапис чужої правки (рядок змінено після
        // експорту книги, людина позначила «перезаписати») — власним походженням
        // у журналі, щоб «хто затер чуже число і чи знав про це» читалося з
        // `aud.CellChange.Origin` без міграції (nvarchar(32) його вміщує).
        // ✎ D-447: факт перезапису чужої правки несе ще й ОКРЕМИЙ прапорець `aud.CellChange.IsOverwrite`.
        string OriginOf(string rowKey) =>
            IsOverwriteOf(rowKey) ? CellChangeOrigins.ImportOverwrite : request.Origin;

        // ✎ D-447: «перезаписав чужу правку» — на КОЖНОМУ перезаписаному рядку.
        bool IsOverwriteOf(string rowKey) =>
            overwrittenRowKeys is not null && overwrittenRowKeys.Contains(rowKey);

        // The code of the source that brought the value (origin Integration only: a person has no source here).
        string? SourceOf(CellAddress address) => request.Sources?.GetValueOrDefault(
            (rowKeyById.GetValueOrDefault(address.TableRowId, string.Empty), address.ColumnDefId));

        foreach (var u in upserts)
        {
            // ⛔ `U-22`: правка, що НІЧОГО не змінила, рядка в журналі не дає.
            // Доти запис того самого значення давав рядок зміни — і з
            // різними `OldValue`/`NewValue`: старе приходить зі сховища в
            // його масштабі (`931.9250000000000000`), нове — як ввів
            // користувач (`931.925`), тож журнал показував «зміну» там, де
            // число не змінилося. На живому стенді гірше: введене
            // `931.9250000000000000123` сховище мовчки обрізало до старого
            // значення, а журнал записав хвіст (це закрито в `U-23`
            // відмовою; тут закрито «зміну без зміни» в будь-якій формі).
            //
            // ⚠ Порівняння — за значенням (<see cref="CellValueData"/> —
            // record, <c>decimal ==</c> не зважає на нулі в хвості), і воно
            // включає <c>IsEmpty</c> та <c>IsCalculated</c>: явна порожнеча
            // замість відсутньої комірки і ручне значення поверх обчисленого —
            // це зміни, навіть коли число те саме.
            //
            // ⚠ Сама комірка при цьому записується, як і доти (версія рядка,
            // перерахунок — без змін): журнал змін фіксує ЗМІНИ ЗНАЧЕНЬ, а не
            // факт натиску Enter.
            // ✎ D-603: повернення до PI — запис журналу і тоді, коли число PI збіглося з ручним: знято позначку.
            var sourceRestore = restored?.Contains(u.Address) == true;

            // ✎ D-461: ручне значення замість формули — власне походження й причина (перемагає Import).
            // ✎ D-603: замість PI — SourceOverride; повернення до PI (значення PI в комірку) — SourceRestored.
            // The same number with a reason is a line too: the mark and its reason are new, and the version of the row is raised (WithoutNoOpRows).
            var overrideReason = overrideReasons?.GetValueOrDefault(u.Address);
            if (!sourceRestore && overrideReason is null && previous.TryGetValue(u.Address, out var was) && was == u.Value)
            {
                continue;
            }

            var bySource = sourced?.Contains(u.Address) == true;
            records.Add(new CellChangeRecord(
                now, u.Address, DocumentId: documentId,
                RowKey: rowKeyById.GetValueOrDefault(u.Address.TableRowId, string.Empty),
                OldValue: Was(previous, u.Address), NewValue: Describe(u.Value),
                userId,
                sourceRestore
                    ? CellChangeOrigins.SourceRestored
                    : overrideReason is null
                        ? OriginOf(rowKeyById.GetValueOrDefault(u.Address.TableRowId, string.Empty))
                        : bySource ? CellChangeOrigins.SourceOverride : CellChangeOrigins.FormulaOverride,
                isLateEdit,
                CorrelationId: correlationId,
                IsOutOfWindow: outOfWindow?.Contains(u.Address) == true,
                IsOverwrite: IsOverwriteOf(rowKeyById.GetValueOrDefault(u.Address.TableRowId, string.Empty)),
                Reason: overrideReason ?? SourceOf(u.Address)));
        }

        foreach (var d in deletes)
        {
            // ⛔ RC16-2: повторне очищення вже порожньої комірки (її немає в сховищі — перше очищення її
            // видалило) нічого не змінює; без цього журнал мав `UserEdit NULL → NULL`. Явна порожнеча
            // (`IsEmpty`) — комірка Є, тож її очищення лишається записом.
            if (!previous.ContainsKey(d))
            {
                continue;
            }

            records.Add(new CellChangeRecord(
                now, d, DocumentId: documentId,
                RowKey: rowKeyById.GetValueOrDefault(d.TableRowId, string.Empty),
                OldValue: Was(previous, d), NewValue: null,
                userId,
                restored?.Contains(d) == true
                    ? sourced?.Contains(d) == true ? CellChangeOrigins.SourceRestored : CellChangeOrigins.FormulaRestored
                    : OriginOf(rowKeyById.GetValueOrDefault(d.TableRowId, string.Empty)),
                isLateEdit,
                CorrelationId: correlationId,
                IsOutOfWindow: outOfWindow?.Contains(d) == true,
                IsOverwrite: IsOverwriteOf(rowKeyById.GetValueOrDefault(d.TableRowId, string.Empty)),
                Reason: SourceOf(d)));
        }

        return records;
    }

    /// <summary>Значення комірки ДО запису; <c>null</c> — комірки не було.</summary>
    /// <remarks>
    /// ⚠ «Комірки не було» і «комірка була порожня» — різні стани (R-B4), і
    /// перший чесно лишається <c>null</c>: незаповнена комірка не
    /// матеріалізується взагалі (`ФВ-3.8`), тож приписати їй порожній рядок
    /// означало б вигадати запис, якого не існувало.
    /// </remarks>
    private static string? Was(
        IReadOnlyDictionary<CellAddress, CellValueData> previous, CellAddress address)
        => previous.TryGetValue(address, out var value) ? Describe(value) : null;

    private static string? Describe(CellValueData v)
        => v.IsEmpty ? string.Empty
         : v.ValueNumeric?.ToString(System.Globalization.CultureInfo.InvariantCulture)
           ?? v.ValueString
           ?? v.ValueBool?.ToString()
           ?? v.ValueDate?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
           ?? v.ValueRegistryEntryId?.ToString(System.Globalization.CultureInfo.InvariantCulture)
           ?? v.ValueUnitId?.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Код колонки → <c>ColumnDefId</c> за знімком структури.
    /// </summary>
    /// <remarks>
    /// Резолвиться зі знімка, а не вигадується: <c>ColumnDefId</c> — частина
    /// первинного ключа комірки, і будь-яке «приблизне» значення записало б
    /// дані в неіснуючу колонку.
    /// </remarks>
    private static int ColumnDefIdOf(Dictionary<string, int> map, string columnCode)
        => map.TryGetValue(columnCode, out var id)
            ? id
            : throw new BusinessRuleException(
                "ECR-CELL-0422",
                $"Колонки з кодом '{columnCode}' немає в структурі версії.",
                // ⚠ Той самий ключ, що й у <see cref="ColumnOf"/>: для
                // користувача це одна відмова («такої колонки тут немає»), і
                // те, що шляхів резолву коду колонки два, — наша внутрішня
                // справа, а не два різні тексти для нього.
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-0422.unknownColumn",
                    ["columnCode"] = columnCode,
                });
}

/// <summary>Змінена комірка — насіння каскадного перерахунку формул.</summary>
/// <param name="RowId">Рядок документа (<c>doc.TableRow.Id</c>).</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <remarks>
/// ⚠ Іменований тип замість анонімного (`DAT-05`): перелік насіння тепер
/// перетинає межу обробника — його забирає <c>ExcelImporter</c>, щоб поставити
/// ОДНУ задачу на книгу після коміту. Форма серіалізації не змінилася
/// (<c>{ rowId, columnDefId }</c>), тож <c>DirtyCell</c> у
/// <c>FormulaRecalculationJob</c> читає її так само, як читав анонімний тип.
/// </remarks>
/// <param name="PeriodKey">L2: період комірки (задача формул одна на документ); <c>null</c> — період тіла задачі.</param>
/// <param name="TableInstanceId">L2: екземпляр таблиці комірки; <c>null</c> — екземпляр тіла задачі.</param>
public sealed record RecalculationSeed(
    long RowId,
    int ColumnDefId,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? PeriodKey = null,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    long? TableInstanceId = null)
{
    /// <summary>
    /// L2: задача формул одна на ДОКУМЕНТ (<see cref="Ports.FormulaRecalculationTarget.Of"/>), а злиття дописує масив
    /// <c>cells</c> із різних періодів в одну задачу, тож період і екземпляр несе кожна комірка, а не лише тіло задачі.
    /// </summary>
    public static List<RecalculationSeed> Stamp(
        IEnumerable<RecalculationSeed> seeds, int periodKey, long tableInstanceId)
    {
        ArgumentNullException.ThrowIfNull(seeds);

        return [.. seeds.Select(s => s with
        {
            PeriodKey = s.PeriodKey ?? periodKey,
            TableInstanceId = s.TableInstanceId ?? (tableInstanceId == 0 ? null : tableInstanceId),
        })];
    }
}





/// <summary>Наслідок батча одного екземпляра в пакеті (<see cref="PatchCellsHandler.HandleManyAsync"/>).</summary>
/// <param name="TableInstanceId">Екземпляр.</param>
/// <param name="AppliedCells">Скільки комірок записано й стерто (як <see cref="PatchCellsResponse.AppliedCells"/>).</param>
/// <param name="Refusal">
/// Відмова екземпляра — той самий виняток, що кинув би поштучний <see cref="PatchCellsHandler.HandleAsync"/>; <c>null</c> —
/// записано.
/// </param>
public sealed record PatchCellsOutcome(long TableInstanceId, int AppliedCells, Exception? Refusal);
