// src/Ecr.Application/Workflow/GetSubmissionTargetHandler.cs
using Ecr.Application.Documents;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow;

/// <summary>Відкритий (<c>Open</c>/<c>Grace</c>) період у виборі подання.</summary>
/// <param name="PeriodKey">Ключ періоду.</param>
/// <param name="State">Ефективний стан періоду.</param>
/// <param name="SheetStatus">Стан аркуша за цей період.</param>
/// <param name="Submittable">Аркуш за цей період можна подати зараз (неподаний, проєкт не архівний).</param>
/// <param name="UnapprovedSourcePeriodKey">✎ D-6: місяць документа-джерела HSE400, ще не затверджений, через який сервер відхилить подання (аркуш неподаний) чи затвердження (аркуш поданий) цього періоду (sourceMonthNotApproved); null — перешкоди немає.</param>
/// <param name="NeverCalculated">The sheet has calculated results and was never calculated for this month: the submission is refused (neverCalculated) until somebody recalculates it.</param>
/// <param name="OutOfDate">
/// What the submission is refused with because a number of the sheet is older than what it is made of: the same finding as "Check" gives.
/// Asked for the month the button submits and the month on screen; <c>null</c> - nothing, or another month (the submission says it).
/// </param>
/// <param name="UnapprovedSourcePeriodKind">Name of the <c>PeriodKind</c> of the project of the source (J17); <c>null</c> - no obstacle, or not known.</param>
public sealed record SubmissionPeriodDto(
    int PeriodKey, PeriodState State, DocumentStatus SheetStatus, bool Submittable, int? UnapprovedSourcePeriodKey = null,
    bool NeverCalculated = false, Validation.ValidationMessage? OutOfDate = null, string? UnapprovedSourcePeriodKind = null);

/// <summary>Статус місячної колонки (D-441): стан аркуша за період місяця колонки.</summary>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="MonthNumber">Місяць колонки 1..12.</param>
/// <param name="PeriodKey">Період, якому відповідає колонка.</param>
/// <param name="SheetStatus">Стан аркуша за цей період.</param>
/// <param name="CanDecide">✎ D-6: поточний користувач може затвердити чи відхилити аркуш за цей місяць (те саме правило, що POST approve).</param>
/// <param name="CanRecall">✎ D-6: поточний користувач може відкликати подання аркуша за цей місяць (те саме правило, що POST recall).</param>
/// <param name="CanReturn">✎ D-6: поточний користувач може повернути ЗАТВЕРДЖЕНИЙ аркуш за цей місяць у роботу (те саме правило, що POST reopen).</param>
/// <param name="UnapprovedSourcePeriodKey">✎ D-6: поданий місяць — місяць документа-джерела HSE400, ще не затверджений, через який сервер відхилить затвердження цього місяця (sourceMonthNotApproved); null — перешкоди немає.</param>
/// <param name="UnapprovedSourcePeriodKind">Name of the <c>PeriodKind</c> of the project of the source (J17); <c>null</c> - no obstacle, or not known.</param>
public sealed record MonthColumnStatusDto(
    int TableDefId,
    string ColumnCode,
    byte MonthNumber,
    int PeriodKey,
    DocumentStatus SheetStatus,
    bool CanDecide = false,
    bool CanRecall = false,
    bool CanReturn = false,
    int? UnapprovedSourcePeriodKey = null,
    string? UnapprovedSourcePeriodKind = null);

/// <summary>Цільовий період подання аркуша і статуси місячних колонок (D-441).</summary>
/// <param name="TargetPeriodKey">Період, який подасть «Подати»: найраніший неподаний <c>Open</c>/<c>Grace</c>; <c>null</c> — подавати нічого.</param>
/// <param name="NextPeriodKey">Наступний неподаний після цільового — для попередження «наступний — …».</param>
/// <param name="Periods">Відкриті періоди проєкту за зростанням (вибір іншого періоду — серед <c>Submittable</c>).</param>
/// <param name="MonthColumns">Місячні колонки таблиць <c>MonthsInColumns</c> аркуша зі станом свого періоду.</param>
/// <param name="AnchorUnapprovedSourcePeriodKey">✎ D-6: аркуш за період запиту поданий (у будь-якому стані періоду, зокрема закритому) — місяць документа-джерела HSE400, ще не затверджений, через який сервер відхилить його затвердження; null — перешкоди немає.</param>
/// <param name="MonthColumnCodes">✎ W15z M4: місяць кожної місячної колонки аркуша (<c>IsMonthColumn</c>/<c>MonthNumber</c>) — факт шаблону, незалежно від календаря й розкладки таблиці (річний проєкт HSE400 статусів <c>MonthColumns</c> не має): куди вести посилання на місяць річного документа. Схованих таблиць немає; <c>null</c> — аркуша немає у версії.</param>
/// <param name="AnchorUnapprovedSourcePeriodKind">Name of the <c>PeriodKind</c> of the project of that source (J17); <c>null</c> - no obstacle, or not known.</param>
public sealed record SubmissionTargetDto(
    int? TargetPeriodKey,
    int? NextPeriodKey,
    IReadOnlyList<SubmissionPeriodDto> Periods,
    IReadOnlyList<MonthColumnStatusDto> MonthColumns,
    int? AnchorUnapprovedSourcePeriodKey = null,
    IReadOnlyList<MonthColumnRefDto>? MonthColumnCodes = null,
    string? AnchorUnapprovedSourcePeriodKind = null);

/// <summary>✎ perf-live-doc96: аркуш пакетного запиту цілей подання.</summary>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="SheetCopyId">Копія аркуша (RS); <c>null</c> — оригінал.</param>
public sealed record SubmissionSheetRef(int SheetDefId, long? SheetCopyId);

/// <summary>✎ perf-live-doc96: ціль подання одного аркуша в пакетній відповіді.</summary>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
/// <param name="Target">Те саме, що відповідь <c>GET …/submission-target</c>; <c>null</c> — одиночний запит дав би відмову (запитай окремо).</param>
public sealed record SubmissionTargetItemDto(int SheetDefId, long? SheetCopyId, SubmissionTargetDto? Target);

/// <summary>✎ W15z M4: місячна колонка таблиці аркуша — код і місяць (без стану).</summary>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="MonthNumber">Місяць колонки 1..12.</param>
public sealed record MonthColumnRefDto(int TableDefId, string ColumnCode, byte MonthNumber);

/// <summary>
/// Що подасть кнопка «Подати» на аркуші (D-441). Право <c>Document.View</c>.
/// </summary>
/// <remarks>
/// ⛔ Рішення ЯКИЙ період подавати — на сервері, а не в клієнті: стан періоду для подання — ЕФЕКТИВНИЙ
/// (за датами, F-08), і клієнт, який брав би збережений стан із календаря, пропонував би період, що
/// <c>EditRules.CanSubmit</c> відхилить. Саме подання (<c>POST …/submit</c>) лишається з явним
/// <c>periodKey</c>: користувач може вибрати інший відкритий період.
///
/// ⚠ Видимість — та сама, що в подання: документ (<c>404</c>), склад і схований аркуш
/// (<c>404 sheetNotInDocument</c>). Статуси місячних колонок схованої таблиці не віддаються.
/// </remarks>
public sealed class GetSubmissionTargetHandler(
    IWorkflowStore workflow,
    IDocumentStore documents,
    IMetadataCache metadata,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IClock clock,
    // ✎ D-6: місяць джерела HSE400 не затверджено — подання періоду сервер відхилить; `null` — тестові фабрики.
    ISourceIssueReader? sourceIssues = null,
    // ✎ B2 L2: шкала версій — версії поданих місяців без запиту на місяць (D-6); `null` — тестові фабрики.
    IProjectVersionTimeline? timeline = null,
    // H01: whether the numbers are older than what they are made of, by the rule of the submission; `null` - test factories.
    IMethodologyStore? methodologies = null,
    ITemplateVersionStore? templateVersions = null,
    IScriptRuntimeStore? scriptRuntime = null,
    IRowStore? rowStore = null,
    IPeriodStore? periodStates = null,
    IMonthColumnRouter? monthRouter = null,
    IUiStringCatalog? uiStrings = null,
    // F337: a sheet whose only months are those of its source events; `null` - test factories.
    IMonthlyEventTables? eventTables = null)
{
    /// <summary>Право — читання документа (<c>Document.View</c>).</summary>
    public const string Permission = ListDocumentsHandler.Permission;

    /// <summary>Цільовий період подання аркуша.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період, відкритий на екрані: його рік задає місяці колонок.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetCopyId">Копія аркуша (RS): стани періодів — її власні; <c>null</c> — оригінал.</param>
    public async Task<SubmissionTargetDto> HandleAsync(
        long documentId, int sheetDefId, int periodKey, CancellationToken ct, long? sheetCopyId = null)
    {
        var key = PeriodKey.Parse(periodKey);
        var userId = EditAssignmentAccess.RequireUser(currentUser);

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        // ⛔ S-3 (аудит 17.12): документ видимий у ПЕРІОДІ запиту (роль, звужена місяцями) — інакше 404, як картка.
        await DocumentVisibility.RequireVisibleInPeriodAsync(access, profile, documentId, periodKey, Permission, ct).ConfigureAwait(false);

        return await ForSheetAsync(profile, userId, documentId, sheetDefId, key, sheetCopyId, new SharedReads(), ct).ConfigureAwait(false);
    }

    /// <summary>Найбільше аркушів в одному пакетному запиті (<see cref="HandleManyAsync"/>).</summary>
    public const int MaxSheetsPerBatch = 200;

    /// <summary>
    /// ✎ perf-live-doc96: ціль подання КІЛЬКОХ аркушів документа за один запит — те саме, що <see cref="HandleAsync"/> для
    /// кожного (ті самі права, видимість і відповідь), але профіль, видимість документа, версія періоду, знімок метаданих і
    /// межі читання — один раз на пакет.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період, відкритий на екрані.</param>
    /// <param name="sheets">Аркуші (<c>SheetCopyId</c> — копія; <c>null</c> — оригінал).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Елемент на кожен запитаний аркуш у тому самому порядку. Аркуш, для якого одиночний запит дав би <c>404</c>/<c>403</c>
    /// (немає в складі, схований, документ не знайдено, немає права), — елемент без <c>Target</c>: клієнт питає його окремо й дістає
    /// ту саму відмову, що й раніше.
    /// </returns>
    /// <remarks>
    /// ⚠ Причина: річний документ на 20 аркушів на відкритті слав 20 окремих <c>GET …/submission-target</c> через фонову
    /// чергу (≤ 2 одночасно): на live це ~2,8 с хвоста мережі після показу сітки (тестер b59c, doc 96).
    /// ⛔ Документ невидимий — <c>404</c> на весь пакет, як і одиночний запит.
    /// </remarks>
    public async Task<IReadOnlyList<SubmissionTargetItemDto>> HandleManyAsync(
        long documentId, int periodKey, IReadOnlyList<SubmissionSheetRef> sheets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheets);

        var key = PeriodKey.Parse(periodKey);
        var userId = EditAssignmentAccess.RequireUser(currentUser);

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        // ⛔ S-3 (аудит 17.12): документ видимий у ПЕРІОДІ запиту (роль, звужена місяцями) — інакше 404 на весь пакет.
        await DocumentVisibility.RequireVisibleInPeriodAsync(access, profile, documentId, periodKey, Permission, ct).ConfigureAwait(false);

        // ✎ perf-doc93: склад документа і проблеми джерела — раз на пакет, не на аркуш (doc 96, 20 аркушів: ~0,8–1,1 с на
        // ~150 звернень; склад і проблеми джерела від аркуша не залежать).
        var shared = new SharedReads
        {
            IncludedSheets = sheets.Count > 1
                ? [.. await documents.GetIncludedSheetIdsAsync(documentId, ct).ConfigureAwait(false)]
                : null,
            SourceIssues = sourceIssues is null ? null : new PeriodMemoSourceIssueReader(sourceIssues, key.Year),
        };
        var items = new List<SubmissionTargetItemDto>(sheets.Count);

        // Пакет лише читає: однакове для всіх аркушів (токен стану документа-джерела) — один раз на пакет.
        using var memo = Ports.ReadBatchMemo.Begin();
        foreach (var sheet in sheets)
        {
            // Понад межу пакета — без цілі: клієнт питає такі аркуші окремо (як для 404), без нового коду помилки.
            if (items.Count >= MaxSheetsPerBatch)
            {
                items.Add(new SubmissionTargetItemDto(sheet.SheetDefId, sheet.SheetCopyId, null));
                continue;
            }

            try
            {
                var target = await ForSheetAsync(profile, userId, documentId, sheet.SheetDefId, key, sheet.SheetCopyId, shared, ct)
                    .ConfigureAwait(false);
                items.Add(new SubmissionTargetItemDto(sheet.SheetDefId, sheet.SheetCopyId, target));
            }
            catch (Exception ex) when (ex is Errors.NotFoundException or Errors.AccessDeniedException)
            {
                // Відмова одного аркуша не валить пакет: клієнт спитає його окремо й покаже ту саму відмову.
                items.Add(new SubmissionTargetItemDto(sheet.SheetDefId, sheet.SheetCopyId, null));
            }
        }

        return items;
    }

    /// <summary>Спільні для всіх аркушів пакета читання (версія періоду, знімок, межі читання).</summary>
    private sealed class SharedReads
    {
        public Ecr.Domain.Entities.Configuration.TemplateVersionSnapshot? Snapshot { get; set; }

        public Func<int, bool>? CanReadTable { get; set; }

        /// <summary>What this reader may read of the document; <c>null</c> - nothing below the project is closed to them.</summary>
        public DocumentReadScope? ReadScope { get; set; }

        /// <summary>Tables of source events that have their own rows in every month, once for the batch.</summary>
        public MonthlyEventTables? EventTables { get; set; }

        /// <summary>Склад документа (<c>GetIncludedSheetIdsAsync</c>); <c>null</c> — питати аркуш окремо.</summary>
        public HashSet<int>? IncludedSheets { get; init; }

        /// <summary>Проблеми джерела з пам'яттю на пакет; <c>null</c> — без пам'яті (одиночний запит).</summary>
        public ISourceIssueReader? SourceIssues { get; init; }

        /// <summary>Чи вже прочитано <see cref="CanReadSheet"/>.</summary>
        public bool SheetFilterRead { get; set; }

        /// <summary>Видимість аркуша (<c>DocumentVisibility.SheetReadFilterAsync</c>); <c>null</c> — видно всі.</summary>
        public Func<int, bool>? CanReadSheet { get; set; }

        /// <summary>Months asked for all sheets of the batch: what the submission of each would be refused with.</summary>
        public Dictionary<(int PeriodKey, long? SheetCopyId), IReadOnlyList<Validation.ValidationMessage>> OutOfDate { get; } = [];
    }

    /// <summary>
    /// H01: the month the button submits and the month on screen say before the click that the submission will be refused because of an
    /// old number. Only these two: every month asked costs at least one command, a batch asks each of them once.
    /// </summary>
    private async Task<IReadOnlyList<SubmissionPeriodDto>> WithOutOfDateAsync(
        IReadOnlyList<SubmissionPeriodDto> periods, SheetDef? sheet, AccessProfile profile, long documentId, int? target, int onScreen,
        long? sheetCopyId, SharedReads shared, SubmissionCalendar calendar, CancellationToken ct)
    {
        if (methodologies is null || templateVersions is null || rowStore is null || sheet is null)
        {
            return periods;
        }

        var result = new List<SubmissionPeriodDto>(periods.Count);
        foreach (var period in periods)
        {
            if (!period.Submittable || period.NeverCalculated || (period.PeriodKey != target && period.PeriodKey != onScreen))
            {
                result.Add(period);
                continue;
            }

            // J09: the month to submit may stand on another version than the month on screen, and there the sheet has other tables.
            var sheetOfMonth = period.PeriodKey == onScreen
                ? sheet
                : await SheetOfMonthAsync(sheet, shared.Snapshot, calendar, period.PeriodKey, ct).ConfigureAwait(false);
            if (sheetOfMonth is null)
            {
                result.Add(period);
                continue;
            }

            var tables = sheetOfMonth.Tables.Where(t => !t.IsDeleted).Select(t => t.Id).ToHashSet();
            if (!shared.OutOfDate.TryGetValue((period.PeriodKey, sheetCopyId), out var found))
            {
                found = await Documents.Issues.SheetMonthState.LiveStaleMessagesOfMonthAsync(
                    new(methodologies, templateVersions, scriptRuntime, access, profile, periodStates, monthRouter, workflow),
                    metadata, rowStore, shared.IncludedSheets is null || sheetCopyId is not null ? tables : null, documentId, PeriodKey.Parse(period.PeriodKey), ct,
                    sheetCopyId is { } copyId ? (sheetOfMonth.Id, copyId) : null)
                    .ConfigureAwait(false);
                shared.OutOfDate[(period.PeriodKey, sheetCopyId)] = found;
            }

            // The mark stands on the first table this reader may see; when all are closed, it says only that something is in the way.
            var readable = shared.ReadScope?.InPeriod(PeriodKey.Parse(period.PeriodKey));
            var said = Validation.HiddenValidationIssues.ForViewer(
                    found.Where(m => tables.Contains(m.TableDefId)),
                    m => readable is null || Validation.HiddenValidationIssues.CanSee(readable, m))
                .FirstOrDefault();

            // The page shows this text as it is, so it is in the language of the reader. The catalogue lives in memory: no command per month.
            if (said is not null && uiStrings is not null)
            {
                var language = currentUser.Language;
                said = Validation.ValidationMessageTemplates.Localize(
                    said, language, await uiStrings.GetAsync(language, ct).ConfigureAwait(false));
            }

            result.Add(period with { OutOfDate = said });
        }

        return result;
    }

    /// <summary>
    /// The same sheet, by its code, in the version of another month; <c>null</c> - that version has no such sheet. The timeline and the
    /// structure of a version live in memory: no command per month.
    /// </summary>
    private async Task<SheetDef?> SheetOfMonthAsync(
        SheetDef sheet, TemplateVersionSnapshot? onScreen, SubmissionCalendar calendar, int periodKey, CancellationToken ct)
    {
        if (timeline is null || calendar.ProjectId is not { } projectId)
        {
            return sheet;
        }

        var versionId = await timeline.VersionOfAsync(projectId, calendar.TemplateId, periodKey, ct).ConfigureAwait(false);
        if (versionId == 0 || versionId == onScreen?.TemplateVersionId)
        {
            return sheet;
        }

        var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
        return snapshot.Sheets.FirstOrDefault(s => string.Equals(s.Code, sheet.Code, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether the reader sees a table of the sheet in a month of the year. The state of the sheet in a month is told by the limits of that
    /// month, not by those of the month on screen; a month on another version of the template goes by the table of that version as well.
    /// Without limits nothing is read.
    /// </summary>
    private async Task<Func<int, int, bool>> TablesByMonthAsync(
        SheetDef sheet, TemplateVersionSnapshot onScreen, SubmissionCalendar calendar, int year, SharedReads shared,
        Func<int, bool> canReadOnScreen, CancellationToken ct)
    {
        if (shared.ReadScope is not { } scope)
        {
            return (table, _) => canReadOnScreen(table);
        }

        var ownTables = new Dictionary<(int TableDefId, int PeriodKey), int>();
        foreach (var month in calendar.Periods.Select(p => p.PeriodKey).Where(p => p / 100 == year))
        {
            var sheetOfMonth = await SheetOfMonthAsync(sheet, onScreen, calendar, month, ct).ConfigureAwait(false);
            if (sheetOfMonth is null || ReferenceEquals(sheetOfMonth, sheet))
            {
                continue;
            }

            foreach (var table in sheet.Tables)
            {
                if (sheetOfMonth.Tables.FirstOrDefault(t => !t.IsDeleted && string.Equals(t.Code, table.Code, StringComparison.OrdinalIgnoreCase)) is { } own)
                {
                    ownTables[(table.Id, month)] = own.Id;
                }
            }
        }

        return (table, month) => canReadOnScreen(table)
                                 && scope.InPeriod(new PeriodKey(month)) is var limits
                                 && limits.CanReadTable(table)
                                 && (!ownTables.TryGetValue((table, month), out var own) || limits.CanReadTable(own));
    }

    private async Task<SubmissionTargetDto> ForSheetAsync(
        AccessProfile profile, int userId, long documentId, int sheetDefId, PeriodKey key, long? sheetCopyId,
        SharedReads shared, CancellationToken ct)
    {
        // Аркуш у складі за id — те саме «так», що дав би HasSheetAsync; інакше (збіг за кодом після переносу версії) — він.
        if (shared.IncludedSheets?.Contains(sheetDefId) != true
            && !await documents.HasSheetAsync(documentId, sheetDefId, ct).ConfigureAwait(false))
        {
            throw DocumentVisibility.SheetNotInDocument(documentId, sheetDefId);
        }

        if (shared.IncludedSheets is null)
        {
            await DocumentVisibility
                .RequireSheetVisibleAsync(documents, access, profile, documentId, sheetDefId, key, ct)
                .ConfigureAwait(false);
        }
        else
        {
            // ✎ perf-doc93: пакет — те саме правило, межі читання раз на пакет (склад перевірено вище).
            if (!shared.SheetFilterRead)
            {
                shared.CanReadSheet = await DocumentVisibility
                    .SheetReadFilterAsync(access, profile, documentId, key, ct).ConfigureAwait(false);
                shared.SheetFilterRead = true;
            }

            if (shared.CanReadSheet is { } canReadSheet && !canReadSheet(sheetDefId))
            {
                throw DocumentVisibility.SheetNotInDocument(documentId, sheetDefId);
            }
        }

        var calendar = await workflow
                           .GetSubmissionCalendarAsync(documentId, sheetDefId, clock.UtcNow, ct, sheetCopyId)
                           .ConfigureAwait(false)
                       ?? throw DocumentVisibility.DocumentNotFound(documentId);

        var choice = SubmissionPeriodSelector.Choose(calendar, includeClosed: profile.AdministersAll);

        if (shared.Snapshot is null)
        {
            // The same timeline that gives the versions of the submitted months: the calendar has named the project and the template.
            var templateVersionId = timeline is not null && calendar.ProjectId is { } projectId
                ? await timeline.VersionOfAsync(projectId, calendar.TemplateId, key.Value, ct).ConfigureAwait(false)
                : 0;
            if (templateVersionId == 0)
            {
                templateVersionId = await Documents.DocumentPeriodVersion.GetAsync(documents, documentId, key.Value, ct).ConfigureAwait(false);
            }

            shared.Snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        }

        var snapshot = shared.Snapshot;
        var sheet = snapshot.Sheets.FirstOrDefault(s => s.Id == sheetDefId);

        IReadOnlyList<MonthColumnStatusDto> months = [];
        IReadOnlyList<MonthColumnRefDto>? codes = null;
        if (sheet is not null)
        {
            // S6: межі читання — лише для читача з обмеженнями нижче проєкту (решта не платить запитом).
            if (shared.CanReadTable is null)
            {
                shared.CanReadTable = _ => true;
                if (DocumentSheetVisibility.HasRestrictions(profile))
                {
                    shared.ReadScope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
                    shared.CanReadTable = shared.ReadScope.InPeriod(key).CanReadTable;
                }
            }

            var canReadTable = shared.CanReadTable;

            var canReadIn = await TablesByMonthAsync(sheet, snapshot, calendar, key.Year, shared, canReadTable, ct).ConfigureAwait(false);
            months = SubmissionPeriodSelector.MonthColumns(calendar, sheet, key.Year, canReadIn);
            codes = SubmissionPeriodSelector.MonthColumnCodes(sheet, canReadTable);

            // F337: a sheet without month columns still has months when source events are written into it, each into its own month: the strip
            // of months, and the actions of a month, are the same as for month columns. A sheet with month columns already has them.
            if (months.Count == 0 && sheetCopyId is null && eventTables is not null && calendar.PeriodKind == PeriodKind.Monthly)
            {
                var events = shared.EventTables ??= await eventTables.ReadAsync(documentId, snapshot, key.Year, ct).ConfigureAwait(false);
                months = SubmissionPeriodSelector.EventTableMonths(
                    calendar, sheet, key.Year, events.TableDefIds,
                    (table, month) => canReadIn(table, month)
                                      && (shared.ReadScope is not { } scope
                                          || events.Months.Where(m => m.TableDefId == table && m.PeriodKey == month)
                                              .All(m => scope.InPeriod(new PeriodKey(month)).CanReadTable(m.InstanceTableDefId))));
            }

            // ✎ D-6: що САМЕ ЦЯ людина може зробити з кожним місяцем (затвердити/відхилити, відкликати, повернути) —
            // право в річному аркуші своє на кожен місяць (крок маршруту, автор подання), тож клієнт не вгадує його.
            months = await MonthDecisionRights
                .ApplyAsync(months, calendar, access, workflow, documents, profile, userId, documentId, sheetDefId, sheetCopyId, ct, timeline)
                .ConfigureAwait(false);
        }

        // ⛔ L2: звичайний документ — ціль «Approve» це період сторінки, і його аркуш може бути поданий у ЗАКРИТОМУ періоді
        // (у `periods[]` його немає): той самий пакет читає і його.
        var anchorSubmitted = calendar.Periods.Any(p => p.PeriodKey == key.Value && p.SheetStatus == DocumentStatus.Submitted)
            ? key.Value
            : (int?)null;
        var gated = await SubmissionSourceGate
            .ApplyAsync(shared.SourceIssues ?? sourceIssues, documentId, choice.Periods, months, anchorSubmitted, ct)
            .ConfigureAwait(false);

        gated = gated with
        {
            Periods = await WithOutOfDateAsync(
                gated.Periods, sheet, profile, documentId, choice.TargetPeriodKey, key.Value, sheetCopyId, shared, calendar, ct).ConfigureAwait(false),
        };

        // ⛔ S-3 (аудит 17.12): періоди й місячні колонки поза областю ролі, звуженої місяцями, не віддаються (стан аркуша,
        // ціль подання) — роль бачить лише свої місяці. Профіль без такої ролі — без жодного звернення (усе видно).
        int?[] candidates = [choice.TargetPeriodKey, choice.NextPeriodKey];
        IReadOnlyList<int> keys =
        [
            .. gated.Periods.Select(p => p.PeriodKey).Concat(gated.Months.Select(m => m.PeriodKey))
                .Concat(candidates.OfType<int>()).Distinct(),
        ];
        var visible = await DocumentVisibility.VisiblePeriodsAsync(
            access, profile, documents, documentId, keys, ct, (shared.ReadScope, shared.IncludedSheets)).ConfigureAwait(false);
        if (visible.Count == keys.Count)
        {
            return new SubmissionTargetDto(
                choice.TargetPeriodKey, choice.NextPeriodKey, gated.Periods, gated.Months, gated.AnchorUnapprovedSourcePeriodKey, codes,
                gated.AnchorUnapprovedSourcePeriodKind);
        }

        var seen = visible.ToHashSet();
        return new SubmissionTargetDto(
            choice.TargetPeriodKey is { } target && seen.Contains(target) ? target : null,
            choice.NextPeriodKey is { } next && seen.Contains(next) ? next : null,
            [.. gated.Periods.Where(p => seen.Contains(p.PeriodKey))],
            [.. gated.Months.Where(m => seen.Contains(m.PeriodKey))],
            gated.AnchorUnapprovedSourcePeriodKey,
            codes,
            gated.AnchorUnapprovedSourcePeriodKind);
    }
}

/// <summary>
/// ✎ D-6: місяць документа-джерела HSE400 не затверджено — подання й затвердження (на будь-якому кроці) аркуша-споживача
/// за цей період сервер відхилить (<see cref="SourceMonthApprovalCheck"/>, <c>sourceMonthNotApproved</c>; відхилення —
/// ні). Відповідь несе цей місяць для КОЖНОГО періоду, який можна подати, і для КОЖНОГО поданого періоду / місяця річного
/// аркуша, щоб «Submit» і «Approve» були недоступні саме тоді, коли відмовить сервер, — для їхньої цілі, а не лише для
/// відкритого на екрані періоду.
/// </summary>
/// <remarks>
/// ⚠ Читання — <see cref="ISourceIssueReader"/> (ті самі правила, що ворота; ОДИН пакет на всі такі періоди — відкриті
/// періоди проєкту й ≤ 12 місяців року, за <c>Any</c> — один дрібний запит). Ворота відмовляють, коли місяць джерела ЗАРАЗ
/// не затверджено, незалежно від виду рядка: тож ознака — рядок без <see cref="SourceIssueRow.SourceApprovedAt"/>.
/// Формульні помилки сюди не входять: подання рахує заново.
/// </remarks>
public static class SubmissionSourceGate
{
    /// <summary>Періоди й місячні колонки з місяцем джерела, через який подання / затвердження буде відхилено.</summary>
    /// <param name="reader">Читач проблем джерела; <c>null</c> — перевірки немає.</param>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periods">Відкриті періоди відповіді.</param>
    /// <param name="months">Місячні колонки відповіді.</param>
    /// <param name="anchorSubmittedKey">Період запиту, якщо його аркуш поданий (будь-який стан періоду); <c>null</c> — ні.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<SourceGateResult> ApplyAsync(
        ISourceIssueReader? reader,
        long documentId,
        IReadOnlyList<SubmissionPeriodDto> periods,
        IReadOnlyList<MonthColumnStatusDto> months,
        int? anchorSubmittedKey,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periods);
        ArgumentNullException.ThrowIfNull(months);

        // Ворота діють на подання (неподаний відкритий період) і на затвердження (поданий: відкритий період, місяць
        // річного аркуша, період сторінки); затвердженого не стосуються.
        var keys = periods.Where(p => p.Submittable || p.SheetStatus == DocumentStatus.Submitted).Select(p => p.PeriodKey)
            .Concat(months.Where(m => m.SheetStatus == DocumentStatus.Submitted).Select(m => m.PeriodKey))
            .Concat(anchorSubmittedKey is { } anchor ? new[] { anchor } : Array.Empty<int>())
            .Distinct()
            .Order()
            .ToList();
        if (reader is null || keys.Count == 0)
        {
            return new SourceGateResult(periods, months, null);
        }

        var rows = await reader.ListSourceIssuesAsync(documentId, keys, ct).ConfigureAwait(false);
        // ✎ F5-R (D-570): рядок Any («дані джерела змінено після затвердження», SourceChangedAt) воріт не стосується —
        // за Any подання від затвердження джерела не залежить.
        var blocked = rows
            // ✎ hse400-direct-ref P1 (AC-4): «у проєкті немає HSE400» — не «місяць джерела не затверджено»: подання відмовляє
            // сервер власним ключем (sourceProjectMissing), причина — у панелі проблем; чужим місяцем тут не підміняємо.
            // A changed source of an approved sheet (DataChanged) does not concern the sheet of the same month that is still open.
            .Where(r => r.SourceApprovedAt is null && r.SourceChangedAt is null && !r.DataChanged && r.Kind != ISourceIssueReader.SourceProjectMissing)
            .GroupBy(r => r.PeriodKey)
            .ToDictionary(g => g.Key, g => g.Select(r => (Key: r.SourceOwnerPeriodKey, Kind: r.SourcePeriodKind?.ToString())).MinBy(s => s.Key));
        if (blocked.Count == 0)
        {
            return new SourceGateResult(periods, months, null);
        }

        var ofAnchor = anchorSubmittedKey is { } submitted && blocked.TryGetValue(submitted, out var anchorSource)
            ? anchorSource
            : ((int Key, string? Kind)?)null;
        return new SourceGateResult(
            [
                .. periods.Select(p => (p.Submittable || p.SheetStatus == DocumentStatus.Submitted)
                                       && blocked.TryGetValue(p.PeriodKey, out var source)
                    ? p with { UnapprovedSourcePeriodKey = source.Key, UnapprovedSourcePeriodKind = source.Kind }
                    : p),
            ],
            [
                .. months.Select(m => m.SheetStatus == DocumentStatus.Submitted && blocked.TryGetValue(m.PeriodKey, out var source)
                    ? m with { UnapprovedSourcePeriodKey = source.Key, UnapprovedSourcePeriodKind = source.Kind }
                    : m),
            ],
            ofAnchor?.Key)
        {
            AnchorUnapprovedSourcePeriodKind = ofAnchor?.Kind,
        };
    }
}

/// <summary>✎ D-6: результат <see cref="SubmissionSourceGate.ApplyAsync"/>.</summary>
/// <param name="Periods">Відкриті періоди з місяцем джерела для подання / затвердження.</param>
/// <param name="Months">Місячні колонки з місяцем джерела для затвердження поданого місяця.</param>
/// <param name="AnchorUnapprovedSourcePeriodKey">Місяць джерела для затвердження поданого аркуша за період запиту.</param>
public sealed record SourceGateResult(
    IReadOnlyList<SubmissionPeriodDto> Periods,
    IReadOnlyList<MonthColumnStatusDto> Months,
    int? AnchorUnapprovedSourcePeriodKey)
{
    /// <summary>Name of the <c>PeriodKind</c> of the project of that source; <c>null</c> - no obstacle, or not known.</summary>
    public string? AnchorUnapprovedSourcePeriodKind { get; init; }
}

/// <summary>
/// ✎ perf-doc93: проблеми джерела з пам'яттю на один пакет цілей подання. Рядки — за періодом документа-споживача, від
/// аркуша не залежать; перше звернення бере одразу всі місяці року сторінки (і запитані періоди), наступні — з пам'яті,
/// бракує періоду — дочитує лише його.
/// </summary>
/// <remarks>Лише читання в межах одного запиту; не потокобезпечний (пакет іде послідовно).</remarks>
internal sealed class PeriodMemoSourceIssueReader(ISourceIssueReader inner, int year) : ISourceIssueReader
{
    private readonly Dictionary<long, Dictionary<int, List<SourceIssueRow>>> byDocument = [];

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceIssueRow>> ListSourceIssuesAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (!byDocument.TryGetValue(documentId, out var known))
        {
            byDocument[documentId] = known = [];
        }

        var missing = periodKeys.Where(k => !known.ContainsKey(k)).ToHashSet();
        if (missing.Count > 0)
        {
            if (known.Count == 0)
            {
                for (var month = 1; month <= 12; month++)
                {
                    missing.Add((year * 100) + month);
                }
            }

            foreach (var k in missing)
            {
                known[k] = [];
            }

            var rows = await inner.ListSourceIssuesAsync(documentId, [.. missing.Order()], ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                if (known.TryGetValue(row.PeriodKey, out var list))
                {
                    list.Add(row);
                }
            }
        }

        return [.. periodKeys.Distinct().Order().SelectMany(k => known.TryGetValue(k, out var list) ? list : [])];
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, IReadOnlyList<SourceChangedPeriod>>> ListSourceChangedPeriodsAsync(
        IReadOnlyDictionary<long, IReadOnlyList<int>> approved, CancellationToken ct)
        => inner.ListSourceChangedPeriodsAsync(approved, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<SourceEmptyMonthRow>> ListEmptyMonthsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => inner.ListEmptyMonthsAsync(documentId, periodKeys, ct);
}
