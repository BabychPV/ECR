using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>Повна валідація документа перед поданням (ФВ-5.1).</summary>
public sealed class ValidateDocumentHandler(
    ICellStore cellStore,
    IRowStore rowStore,
    IMetadataCache metadata,
    IValidationResultStore results,
    ValidationEngine engine,
    IDocumentHeaderStore headers,
    Domain.Abstractions.IClock clock,
    IUnitOfWork uow,
    Security.IAccessDecisionService access,
    Common.ICurrentUser currentUser,

    // ⛔ D16-04: знімок полів довідника для `REGFIELD` у правилах.
    IRegistryStore registries,

    // D-230: знахідки зв'язків виду Check (`RelationCheckRunner`).
    ITemplateVersionStore templateVersions,

    // ✎ Rule (h4), human 08.11: existing «permit does not cover the months with data» violations in Issues.
    // `null` (direct constructor in tests) — the check is off.
    IPermitRegistryIndex? permitTargets = null,
    IPeriodStore? periods = null,
    IPermitDataMonthsReader? dataMonths = null,

    // ✎ Feature (j) P2: permit history of rows (history-aware rule, PERMIT-SPLIT). `null` (tests) — no history.
    IPermitHistoryStore? permitHistory = null,

    // ✎ C-1 (D-475): збережений стан помилок формул — «Перевірити» показує те, що заблокує подання. `null` (тести) — вимкнено.
    IFormulaErrorStore? formulaErrors = null,

    // ✎ D-577 (L6, Q6): порожні обов'язкові входи методологій — у знахідках «Перевірити» (Block — помилка, як блокує подання).
    // `null` (тести) — вимкнено.
    RequiredInputs.RequiredInputsScanner? requiredInputs = null,

    // ✎ validate-submit-parity (P-1201-VALIDATE-ISSUES, AC-3): «Перевірити» показує те, на чому зупинить ПОДАННЯ, — ті самі
    // перевірки (`SubmitBlockChecks`, `SourceMonthApprovalCheck.FindAsync`, `SourceCascadePendingCheck.FindAsync`), а не
    // друга копія умов. `null` (тестові фабрики) — відповідна перевірка вимкнена, як у `SubmitSheetHandler`.
    IMethodologyStore? methodologies = null,
    IScriptRuntimeStore? scriptRuntime = null,
    ISourceMonthApprovalGate? sourceMonthGate = null,
    ISourceCascadePendingGate? cascadeGate = null,
    IColumnPathMapper? columnMapper = null,    // ✎ B2 (L5, дефект 3): сегменти історії дозволу (чинна версія) → версія періоду.
    IMonthColumnRouter? monthRouter = null,    // Q-17: owner month of a column; `null` - tests.

    // What the check says about the source document, for the document list. `null` (tests) — nothing: the list shows «N+».
    ISourceIssueReader? sourceIssues = null,

    // Follow-up of opening a month nobody opened (SheetNameRecalculation.OpenMonthAsync); `null` - tests.
    IBackgroundJobScheduler? jobs = null,

    // When the sheets were submitted (`OldNumbersRead`); `null` - tests.
    IWorkflowStore? workflow = null,

    // F82: the numbers a unit can carry. `null` - tests, not checked.
    IUnitCatalog? units = null,

    // F82: the cells a source fills in, for the text of a finding. `null` - tests.
    ICellSourceCatalog? cellSources = null,

    // The texts of the refusals of a submission: the page shows this answer as it is. `null` - tests, the text in the code.
    IUiStringCatalog? uiStrings = null,

    // The sheets of the document, for the months a finding names; `null` - tests.
    IDocumentStore? documents = null,

    // F200: the numbers of methodologies, only where parts of them are stored. `null` - tests.
    Calculations.ShownResults? shownResults = null)
{
    /// <summary>✎ Огляд H4: стеля знахідок порожніх входів методологій у результаті «Перевірити» (як перелік при відкритті).</summary>
    public const int MaxRequiredInputMessages = 5000;

    /// <summary>✎ C-5: дефолти колонок версії для незаповнених комірок (02b §6.3).</summary>
    private readonly Recalculation.ColumnDefaultValues columnDefaults = new(metadata, registries);

    /// <summary>Виконує валідацію всіх аркушів документа за період.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Повідомлення трьох рівнів; наявність <c>Error</c> блокує <c>Submit</c>.</returns>
    public async Task<IReadOnlyList<ValidationMessage>> HandleAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        // ⛔ Право перевіряється ТУТ (`A7-53`). Валідація читає ВЕСЬ документ
        // і повертає повідомлення з підписами рядків і колонок — тобто його
        // зміст. До цього її міг запустити будь-хто, хто увійшов.
        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, "Document.View", ct)
            .ConfigureAwait(false);

        // ⛔ B-08: невидимий документ — 404, як і `GET /documents/{id}`, а не 403
        // «NoGrant»: різниця відповідей сама розкривала б, що документ існує.
        // ФВ-6.14: і право — у проєкті документа.
        // ⛔ S-3 (аудит 17.12): і в ПЕРІОДІ перевірки — роль, звужена місяцями, поза своїми місяцями не запускає перевірки
        // (ні знахідок, ні запису `wf.ValidationResult`): 404, як картка. Решта профілів — без змін.
        await DocumentVisibility
            .RequireVisibleInPeriodAsync(access, profile, documentId, periodKey.Value, "Document.View", ct)
            .ConfigureAwait(false);

        var (messages, instances, awaited) = await ComputeAndSaveAsync(documentId, periodKey, profile, ct).ConfigureAwait(false);
        if (awaited && jobs is not null)
        {
            // F96: made while a recalculation runs; the quiet check after it gives the list the exact number.
            await jobs.EnqueueCoalescedAsync<IRevalidateDocumentJob>(
                    RevalidateDocumentTarget.Of(documentId, periodKey.Value),
                    new RevalidateDocumentRequest(documentId, periodKey.Value, clock.UtcNow),
                    ct,
                    createdByUserId: null)
                .ConfigureAwait(false);
        }

        // ⛔ S6 (ФВ-6.6): ЗБЕРІГАЄТЬСЯ підсумок цілком — подання питає його про
        // помилки на весь документ, а не на те, що бачить запускач. ВІДДАЮТЬСЯ ж
        // лише повідомлення про таблиці й колонки, які запускач бачить: адреса
        // (`RowKey`, `ColumnCode`) і текст правила — теж зміст прихованого.
        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = messages.Count == 0
            ? null
            : await MonthOwnerReadScope.InPeriodAsync(monthRouter, metadata, documentId, periodKey, scope, ct).ConfigureAwait(false);

        // ⛔ Приховані помилки не зникають мовчки (`HiddenValidationIssues`):
        // інакше запускач, чиї зауваження всі під забороною, бачить «зауважень
        // немає», а «Подати» відмовляє.
        // ✎ integ-issues-stale-consistency AC-3: знахідка рівня аркуша (`sheetTableIds`) — на першу видиму таблицю аркуша.
        var shown = HiddenValidationIssues.ForViewer(messages, m => HiddenValidationIssues.CanSee(readable!, m));

        if (shown.Count == 0)
        {
            return shown;
        }

        // The page shows these texts until it reads the stored check, so both say the same: with the period, in the language of the reader.
        // The catalogue lives in memory.
        var language = currentUser.Language;
        var catalog = uiStrings is not null && shown.Exists(m => m.MessageKey is not null)
            ? await uiStrings.GetAsync(language, ct).ConfigureAwait(false)
            : null;
        if (instances.Count == 0)
        {
            return catalog is null ? shown : shown.ConvertAll(m => ValidationMessageTemplates.Localize(m, language, catalog));
        }

        // ✎ D-584: заголовок колонки мовою читача (лише у відповіді; збережений підсумок — без нього).
        var shownSnapshot = await metadata.GetAsync(instances[0].TemplateVersionId, ct).ConfigureAwait(false);
        if (catalog is not null)
        {
            var columnName = ValidationColumnHeaders.Reader(shownSnapshot, language);
            shown = shown.ConvertAll(m => ValidationMessageTemplates.Localize(m, language, catalog, columnName(m)));
        }

        return ValidationColumnHeaders.With(shown, shownSnapshot, language);
    }

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (C2): тиха повторна перевірка місяця після перерахунку — під системним актором, без права
    /// читача (задача, не запит людини), лише ЗБЕРІГАЄ новий підсумок (<c>wf.ValidationResult</c>); даних не змінює.
    /// </summary>
    /// <remarks>
    /// ⚠ Видимість — адміністратора всього: збережений підсумок і так цілий (його читає подання), а читачеві його фільтрує
    /// читання. Право й видимість тут не перевіряються свідомо: викликає лише <c>RecalculationRevalidation</c> після успішного
    /// прогону, і лише для місяця, що ВЖЕ має збережену перевірку (кеш, нічого не вигадується).
    /// </remarks>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Місяць.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task RevalidateAsSystemAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        var system = new Security.AccessProfile
        {
            CacheKey = "system:revalidation",
            UserId = 0,
            SecurityStamp = string.Empty,
            Permissions = new HashSet<string>(StringComparer.Ordinal)
            {
                "Document.View", Security.AccessProfile.AdministerAllPermission,
            },
            Grants = new Dictionary<string, GrantLevel>(),
            Denies = new HashSet<string>(StringComparer.Ordinal),
            RoleIds = new HashSet<int>(),
            OwnerScopedProjectIds = new HashSet<int>(),
        };
        _ = await ComputeAndSaveAsync(documentId, periodKey, system, ct).ConfigureAwait(false);
    }

    /// <summary>Повна перевірка документа за місяць і збереження підсумку; без фільтра читача.</summary>
    private async Task<(List<ValidationMessage> Messages, List<TableInstanceRef> Instances, bool Awaited)> ComputeAndSaveAsync(
        long documentId, PeriodKey periodKey, Security.AccessProfile profile, CancellationToken ct)
    {
        await SheetNameRecalculation
            .OpenMonthAsync(rowStore, metadata, jobs, documentId, periodKey, currentUser.UserId, ct).ConfigureAwait(false);

        // ⚠ Екземпляри таблиць беруться ОДНИМ запитом, а не по аркушах:
        // бюджет — 3 с p95 на весь документ, і похід у базу на кожну з
        // сотні таблиць у нього не вкладається.
        // ⛔ RS: «Перевірити» документ — по ОРИГІНАЛАХ. Копія аркуша перевіряється на своєму поданні
        // (`SubmissionPayloadSource.ForSheetCopy`): повідомлення цього результату адресують таблицю і рядок за кодами,
        // без копії, а зв'язки Check складали б рядки копій разом з оригіналом.
        var instances = (await rowStore
                .GetTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false))
            .Where(i => i.SheetCopyId is null)
            .ToList();

        // ⛔ Q-165 (аудит фази 2, продуктивність): які таблиці мають правила
        // з'ясовується з кешу метаданих (без походу в базу) ДО читання
        // комірок і рядків — так у пакетні запити нижче йдуть лише таблиці,
        // які реально валідуються, а не всі ~90 таблиць документа.
        var known = new List<(TableInstanceRef Instance, TableDef Table, TemplateVersionSnapshot Snapshot)>();
        foreach (var instance in instances)
        {
            var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
            var table = snapshot.Sheets
                .SelectMany(s => s.Tables)
                .FirstOrDefault(t => t.Id == instance.TableDefId);

            if (table is not null)
            {
                known.Add((instance, table, snapshot));
            }
        }

        // ⛔ L6-09: і таблиця без правил, але з обов'язковою колонкою — подання
        // блокує саме її незаповнені комірки, тож «Перевірити» мусить їх показати.
        // F82: and a table without any rule whose numbers have a unit with limits.
        var unitLimits = await UnitLimitIssues.ForAsync(units, cellSources, known.Select(k => k.Table), ct).ConfigureAwait(false);
        var toValidate = known.FindAll(k =>
            k.Table.ValidationRules.Count > 0 || k.Table.Columns.Any(c => !c.IsDeleted && c.IsRequired) || unitLimits.Applies(k.Table));

        var instanceIds = toValidate.Select(t => t.Instance.TableInstanceId).ToList();

        // ⚠ Обидва зрізи беруться ОДНИМ запитом на весь документ, а не по
        // аркушах: бюджет — 3 с p95 на весь документ, і похід у базу на
        // кожну таблицю у нього не вкладається (той самий принцип, що вже
        // застосований вище до `GetTableInstancesAsync`).
        var cellsByInstance = await cellStore.ReadSlicesAsync(instanceIds, periodKey, ct).ConfigureAwait(false);

        // ⛔ Рядки екземпляра читаються ЯВНО: правило рівня рядка має назвати
        // `RowKey`, а зі самих комірок його не взяти — рядок без жодного
        // значення в зрізі не з'являється взагалі (`ФВ-3.8`), і саме він
        // найчастіше і порушує «поле обов'язкове».
        var rowIdsByInstance = await rowStore
            .GetRowIdsBatchAsync(instanceIds, periodKey, ct).ConfigureAwait(false);

        // R4: an approved month is not checked for the rows added after its approval, nor asked for the columns added after it.
        var month = await Security.LateRows
            .ContentAsync(rowStore, Security.LateRowsOf.Month, periodKey, rowIdsByInstance, cellsByInstance, ct).ConfigureAwait(false);
        (rowIdsByInstance, cellsByInstance) = (month.RowIds, month.Cells);

        // ⛔ Шапка документа читається РЕАЛЬНО (раніше HDR.X у правилах
        // валідації завжди давав Null). Один запит на весь документ: шапка
        // та сама для кожної з до ~90 таблиць, повторювати запит у циклі
        // нижче означало б піти в базу настільки ж зайвий раз.
        var headerValues = await headers.GetExpressionValuesAsync(documentId, ct).ConfigureAwait(false);

        // ⚠ B-11: `Message` тут — мовою того, хто ЗАПУСТИВ перевірку, і це лише
        // запасний текст. T2-07 / T3-03 / T4-06: повідомлення двигуна (Check,
        // структурні, зламане правило) несуть `MessageKey` + `Params`, а
        // `GetValidationResultHandler` збирає текст мовою КОЖНОГО читача; тексти
        // правил він бере з `MessageL10n`. Старі збережені результати без ключа
        // лишаються текстом автора запуску.
        var messages = new List<ValidationMessage>();

        // F335: a rule over a methodology's result gets the number the grid shows. Read only if there is such a rule.
        var resultsInRules = await ResultsInRules
            .ReadAsync(shownResults, engine, documentId, periodKey, toValidate, rowIdsByInstance, cellsByInstance, ct).ConfigureAwait(false);

        foreach (var (instance, table, snapshot) in toValidate)
        {
            var rowIds = rowIdsByInstance.TryGetValue(instance.TableInstanceId, out var foundRows)
                ? foundRows
                : new Dictionary<string, long>(StringComparer.Ordinal);

            // ✎ C-5 (рішення PO 11.11, 02b §6.3): правила рядка/таблиці й «обов'язкове заповнено» бачать дефолт
            // незаповненої комірки — той самий, що формули. Явна порожнеча лишається порожньою.
            var defaults = await columnDefaults.ForVersionAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
            var cells = defaults
                .Complete(
                    cellsByInstance.TryGetValue(instance.TableInstanceId, out var found) ? found : [],
                    table.Id, rowIds, periodKey);

            // F334: in a year document each month answers for its own cells only, as its submission does.
            var scope = await UnitLimitScope.ForAsync(monthRouter, documentId, periodKey, table, ct).ConfigureAwait(false);

            if (table.ValidationRules.Count > 0)
            {
                var ruleCells = resultsInRules.TryGetValue(instance.TableInstanceId, out var shown)
                    ? defaults.Complete(shown, table.Id, rowIds, periodKey)
                    : cells;
                messages.AddRange(await TableValidation
                    .RunAsync(engine, registries, snapshot, table, ruleCells, rowIds, headerValues, currentUser.Language, ct, scope)
                    .ConfigureAwait(false));
            }

            var late = month.LateColumnsOf(instance.TableInstanceId);
            messages.AddRange(TableValidation.MissingRequiredColumnMessages(
                table, [.. table.Columns.Where(c => !c.IsDeleted && c.IsRequired && !late.Contains(c.Id))], cells, rowIds, currentUser.Language,
                (column, rowKey) => scope.Includes(snapshot, column, rowKey)));

            if (unitLimits.Applies(table))
            {
                messages.AddRange(await unitLimits.FindAsync(
                    snapshot, table, cellsByInstance.GetValueOrDefault(instance.TableInstanceId) ?? [], rowIds, scope,
                    currentUser.Language, ct).ConfigureAwait(false));
            }
        }

        if (known.Count > 0 && unitLimits.More(known[0].Snapshot, currentUser.Language) is { } moreUnitLimits)
        {
            messages.Add(moreUnitLimits);
        }

        // ✎ D-577 (L6, Q6; BUG-9): обов'язкові входи методологій по всіх рядках (з введеним значенням чи наперед заданих) —
        // те саме, що заблокує подання (Block) і що сітка показує при відкритті. Зрізи таблиць поза `toValidate` — одним
        // пакетним запитом; таблиці без методологій з вимогами — без читання.
        if (requiredInputs is not null)
        {
            // ✎ Огляд M1: план — пакетом на версію шаблону (прив'язки одним зверненням, читання методологій спільні).
            var planned = new List<(TableInstanceRef Instance, TableDef Table, TemplateVersionSnapshot Snapshot, RequiredInputs.RequiredInputPlan Plan)>();
            foreach (var byVersion in instances.GroupBy(i => i.TemplateVersionId))
            {
                var snapshot = await metadata.GetAsync(byVersion.Key, ct).ConfigureAwait(false);
                var tablesById = snapshot.Sheets.SelectMany(s => s.Tables).GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
                var versionTables = byVersion
                    .Where(i => tablesById.ContainsKey(i.TableDefId))
                    .Select(i => (tablesById[i.TableDefId], i.SheetCopyId))
                    .ToList();
                var plans = await requiredInputs
                    .PlanManyAsync(documentId, periodKey.Value, byVersion.Key, versionTables, ct, snapshot)
                    .ConfigureAwait(false);
                foreach (var instance in byVersion)
                {
                    if (plans.TryGetValue((instance.TableDefId, instance.SheetCopyId), out var plan))
                    {
                        planned.Add((instance, tablesById[instance.TableDefId], snapshot, plan));
                    }
                }
            }

            var unread = planned.Select(p => p.Instance.TableInstanceId).Where(id => !cellsByInstance.ContainsKey(id)).ToList();
            IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> extraCells = unread.Count == 0
                ? new Dictionary<long, IReadOnlyList<CellRecord>>()
                : await cellStore.ReadSlicesAsync(unread, periodKey, ct).ConfigureAwait(false);
            IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> extraRows = unread.Count == 0
                ? new Dictionary<long, IReadOnlyDictionary<string, long>>()
                : await rowStore.GetRowIdsBatchAsync(unread, periodKey, ct).ConfigureAwait(false);
            var extra = await Security.LateRows
                .ContentAsync(rowStore, Security.LateRowsOf.Month, periodKey, extraRows, extraCells, ct).ConfigureAwait(false);
            (extraRows, extraCells) = (extra.RowIds, extra.Cells);

            // ✎ Огляд H4: не більше MaxRequiredInputMessages знахідок входів у результаті; решта — одним зауваженням з числом.
            var listed = 0;
            var total = 0;
            foreach (var (instance, table, snapshot, plan) in planned)
            {
                var id = instance.TableInstanceId;
                var cells = cellsByInstance.TryGetValue(id, out var c) ? c : extraCells.GetValueOrDefault(id) ?? [];
                var rowIds = rowIdsByInstance.TryGetValue(id, out var r)
                    ? r
                    : extraRows.GetValueOrDefault(id) ?? new Dictionary<string, long>(StringComparer.Ordinal);
                var answers = (await UnitLimitScope
                    .ForAsync(instance.SheetCopyId is null ? monthRouter : null, documentId, periodKey, table, ct).ConfigureAwait(false)).Answers(snapshot, table);
                var found = RequiredInputs.RequiredInputsScanner.Scan(
                    plan, table, snapshot.ColumnsById, cells, rowIds, currentUser.Language,
                    Math.Max(0, MaxRequiredInputMessages - listed), m => m.Severity != Domain.Enums.ValidationSeverity.Info && answers(m), out var tableTotal,
                    (cellsByInstance.ContainsKey(id) ? month : extra).LateColumnsOf(id));
                messages.AddRange(found);
                listed += found.Count;
                total += tableTotal;
            }

            if (total > listed)
            {
                var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["count"] = (total - listed).ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
                messages.Add(new ValidationMessage(
                    Domain.Enums.ValidationSeverity.Warning, "ECR-CALC-0437",
                    ValidationMessageTemplates.Render(ValidationMessageTemplates.RequiredInputMore, currentUser.Language, parameters),
                    planned[0].Table.Id, RowKey: null, ColumnCode: null, BlocksSave: false,
                    MessageKey: ValidationMessageTemplates.RequiredInputMore, Params: parameters));
            }
        }

        // ⛔ D-PS / R-B3: «Перевірити» рахує те саме, що подання, — порожнє обов'язкове поле шапки.
        // Версія — з екземплярів таблиць (документ без жодного екземпляра ще не відкривали). Значення
        // читаються лише коли в шаблоні є обов'язкове поле. Лише коди полів, без значень.
        if (instances.Count > 0)
        {
            var headerSnapshot = await metadata.GetAsync(instances[0].TemplateVersionId, ct).ConfigureAwait(false);
            var requiredHeader = RequiredHeaderCheck.RequiredFields(headerSnapshot.HeaderFields);
            if (requiredHeader.Count > 0)
            {
                // ✎ B2 L2 (знахідка 15): значення шапки — у Id полів версії ПЕРІОДУ (як `headerSnapshot`).
                var rawHeader = await headers.GetValuesForVersionAsync(documentId, instances[0].TemplateVersionId, ct)
                    .ConfigureAwait(false);
                var emptyHeader = RequiredHeaderCheck.EmptyFields(requiredHeader, rawHeader);
                if (emptyHeader.Count > 0)
                {
                    messages.Add(RequiredHeaderCheck.ToMessage(emptyHeader));
                }
            }
        }

        // D-230: зв'язки Check (ПРИПУЩЕННЯ схеми, `RelationSpec.cs`). Читаються після таблиць із
        // правилами, бо мають власну вибірку таблиць (джерело й приймач зв'язку).
        messages.AddRange(await RelationCheckRunner
            .RunAsync(templateVersions, cellStore, rowStore, metadata, instances, periodKey, currentUser.Language, ct, columnDefaults, monthRouter,
                shownResults)
            .ConfigureAwait(false));

        // ✎ Rule (h4): rows (and the header) whose permit does not cover the months with data.
        if (permitTargets is not null && periods is not null && instances.Count > 0)
        {
            var permitSnapshot = await metadata.GetAsync(instances[0].TemplateVersionId, ct).ConfigureAwait(false);
            messages.AddRange(await PermitCoverageIssues
                .RunAsync(permitTargets, registries, cellStore, rowStore, periods, headers, dataMonths,
                    permitSnapshot, documentId, instances, periodKey, currentUser.Language, ct, permitHistory, columnMapper, shownResults,
                    monthRouter)
                .ConfigureAwait(false));
        }

        // ✎ C-1 (D-475): «Перевірити» показує те, що заблокує подання, — збережений стан помилок формул. Читання — лише
        // коли хоч один екземпляр його має (прапорець із того самого запиту екземплярів). Оригінали — `sheetCopyId: null`.
        if (formulaErrors is not null && instances.Any(i => i.HasFormulaErrors))
        {
            var errorSnapshot = await metadata.GetAsync(instances[0].TemplateVersionId, ct).ConfigureAwait(false);
            var errorRows = await formulaErrors.ListAsync(documentId, periodKey.Value, sheetCopyId: null, ct).ConfigureAwait(false);
            messages.AddRange(FormulaErrorIssues.Messages(
                [.. errorRows.Select(v => new Recalculation.FormulaErrorCell(
                    v.Row.TableDefId, v.Row.SheetCopyId, v.Row.RowKey, v.Row.ColumnDefId, v.Row.Kind, v.Row.ErrorCode,
                    v.Row.SourcePeriodKey, v.Row.SourceTableDefId, v.Row.SourceRowKey, v.Row.SourceColumnDefId))],
                errorSnapshot.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id),
                currentUser.Language));
        }

        // ✎ validate-submit-parity (AC-3): те, що зупинить «Подати» і чого немає в правилах таблиць, — ті самі перевірки, що в
        // `SubmitSheetHandler` (один код на обидва шляхи): місяць джерела не затверджено, каскад іде, осиротілі рядки,
        // застарілі результати методологій. Знахідка = відмова подання (код, ключ каталогу, параметри), рівень Error.
        await AddSubmitBlocksAsync(messages, profile, documentId, periodKey, instances, ct).ConfigureAwait(false);

        // The stored counts (document list row and summary) leave out only the short-lived gates (a recalculation is running): Issues
        // recounts them live (`SheetMonthState.Reconcile`), and nothing would recount the stored number after the job. The long-lived
        // gates (source month not approved, no source document) are counted like findings. All gates stay in `MessagesJson`.
        // Submit and approve never read these counts.
        var findings = messages.Where(m => !Issues.SheetMonthState.IsShortLivedGate(m)).ToList();
        var sheetOfTable = new Dictionary<int, int>();
        foreach (var versionId in instances.Select(i => i.TemplateVersionId).Distinct())
        {
            foreach (var sheet in (await metadata.GetAsync(versionId, ct).ConfigureAwait(false)).Sheets)
            {
                foreach (var table in sheet.Tables)
                {
                    sheetOfTable[table.Id] = sheet.Id;
                }
            }
        }

        var source = sourceIssues is null
            ? null
            : await sourceIssues.CheckNoteAsync(documentId, periodKey.Value, ct).ConfigureAwait(false);
        var summary = new ValidationSummary(
            documentId,
            periodKey.Value,
            clock.UtcNow,
            findings.Count(m => m.Severity == ValidationSeverity.Error),
            findings.Count(m => m.Severity == ValidationSeverity.Warning),
            findings.Count(m => m.Severity == ValidationSeverity.Info),
            JsonSerializer.Serialize(messages))
        {
            // For the document list: it counts by sheet and does not read the findings.
            IssueCounts = Issues.CheckIssueCounts.Of(messages, sheetOfTable, source),
        };

        // The summary is stored for the document list row and the list summary (counts without transient gates).
        // Submit and approve do NOT read it: they validate fresh and check the cascade gate live
        // (SubmitSheetHandler / ApproveSheetHandler -> SourceCascadePendingCheck.EnsureNotPendingAsync).
        await results.SaveAsync(summary, ct).ConfigureAwait(false);
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        return (messages, instances, summary.IssueCounts?.Source?.RunId == Issues.CheckSourceNote.Awaited);
    }

    /// <summary>
    /// ✎ validate-submit-parity: додає до знахідок відмови, на яких зупинило б подання (див. <c>SubmitBlockChecks</c>).
    /// Рівень документа (джерело, каскад, сироти) — <c>TableDefId = 0</c>; застарілі методології — на першу таблицю аркуша.
    /// </summary>
    private async Task AddSubmitBlocksAsync(
        List<ValidationMessage> messages,
        Security.AccessProfile profile,
        long documentId,
        PeriodKey periodKey,
        List<TableInstanceRef> instances,
        CancellationToken ct)
    {
        // ✎ P-1204-ISSUES-ONE-SOURCE (live b39 A): тимчасові ворота — та сама функція, що перераховує їх при читанні Issues.
        var names = new Workflow.PeriodNames(periods, documentId);
        messages.AddRange(await Issues.SheetMonthState
            .LiveGatesAsync(
                sourceMonthGate, cascadeGate, documentId, periodKey.Value, ct,
                token => RecalculateDocumentHandler.MayRecalculateWholeAsync(access, profile, documentId, periodKey, token),
                SourceDocumentNames.For(access, profile), NamedMonths.For(access, profile, documents), names)
            .ConfigureAwait(false) ?? []);

        var orphans = await Workflow.SubmitBlockChecks
            .FindOrphanedRowsAsync(rowStore, access, profile, documentId, periodKey, ct).ConfigureAwait(false);
        if (orphans is not null)
        {
            // Усі сироти поза видимістю читача — знеособлене зауваження (як у відмові подання), а не адреси.
            messages.Add(orphans.Details?.GetValueOrDefault("messageKey") as string == HiddenValidationIssues.MessageKey
                ? HiddenValidationIssues.Placeholder
                : HiddenValidationIssues.FromSubmitRefusal(orphans));
        }

        if (methodologies is null || instances.Count == 0)
        {
            return;
        }

        // ✎ P-1204-ISSUES-ONE-SOURCE: «застаріло» по аркушах — та сама функція, що читає збережену перевірку (SheetMonthState).
        // Збережений підсумок — не для читача: зауваження на першій таблиці аркуша; читачеві його перекріплює читання.
        var snapshot = await metadata.GetAsync(instances[0].TemplateVersionId, ct).ConfigureAwait(false);
        messages.AddRange(await Issues.SheetMonthState.LiveStaleMessagesAsync(
                new Issues.StaleCheckDependencies(
                    methodologies, templateVersions, scriptRuntime, access, profile, periods, monthRouter, workflow, names, documents),
                snapshot, instances[0].TemplateVersionId, instances.Select(i => i.TableDefId).ToHashSet(),
                documentId, periodKey.Value, ct)
            .ConfigureAwait(false));
        Issues.SheetMonthState.DropCoveredOverdueWarning(messages);
        ResultsInRules.LeaveOldNumbers(messages, snapshot, engine);
    }
}
