// src/Ecr.Application/Documents/GetCalculationIssuesHandler.cs
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// Поточні проблеми розрахунку документа за період і копію аркуша: рядки без правила методології (AN-69).
/// </summary>
/// <remarks>
/// ⚠ Право — <c>Document.View</c> (аркуш показує проблему поряд з даними), невидимий документ — той самий 404, що й
/// в інших читань документа. Рядки схованих таблиць (власна чи аркуша заборона) у відповіді ВІДСУТНІ: ключ рядка
/// схованої таблиці не повинен витікати.
///
/// ✎ UAT 08.11 b3: разом із проблемами — що приймають правила таблиці (<see cref="CalculationIssueHints"/>) і поточні
/// значення рядка в тих колонках. Без джерела підказки (конструктор у старих тестах) — лише перелік, як доти.
/// </remarks>
public sealed class GetCalculationIssuesHandler(
    ICalculationIssueStore issues,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IRowStore? rowStore = null,
    ICellStore? cellStore = null,
    IMetadataCache? metadata = null,
    IPeriodStore? periods = null,
    IMethodologyStore? methodologies = null,
    IColumnPathMapper? columnMapper = null,
    IFormulaEngine? formulaEngine = null,
    ICalculationResultStore? results = null,

    // ✎ C-1 (D-475): група «Помилки формул»; `null` (старі тести) — групи немає.
    IFormulaErrorStore? formulaErrors = null,
    IMonthColumnRouter? monthRouter = null,

    // ✎ B80 N4: проблеми документа-джерела (зв'язка ApprovedOnly); `null` (старі тести) — поля немає.
    ISourceIssueReader? sourceIssues = null,

    // ✎ D-565: факт прогону «чиї кроки записано» для StepError; `null` (старі тести) — поля немає.
    ICalculationTraceReader? traces = null,

    // Values of sources that wait for an approved period; `null` - factories of tests.
    Waiting.WaitingIssues? waiting = null,
    // months-by-data: names of the months for the messages; `null` (old tests) - no months by the name in a column code.
    IUiStringCatalog? texts = null,

    // Names of the wrong gas compositions; `null` - factories of tests.
    IGasCompositionStore? compositions = null,

    // Registries of the searches that found nothing; `null` - factories of tests.
    IRegistryStore? registries = null,

    // The sheets of the document, for the months of a year; `null` - factories of tests.
    IDocumentStore? documents = null)
{
    // The handler lives as long as one request: the months of a year share what is read.
    private readonly Registries.RegistryMissTexts misses = new(registries);

    private readonly CalculationIssueHints? hints =
        rowStore is null || cellStore is null || metadata is null || periods is null || methodologies is null
            ? null
            : new CalculationIssueHints(rowStore, cellStore, metadata, periods, methodologies, columnMapper, monthRouter);

    // ✎ 10.11 (doc 95): причина відхилення правилом категорії — правило й колонки, що їх треба заповнити.
    private readonly CalculationRejectionReasons? reasons =
        rowStore is null || cellStore is null || metadata is null || periods is null || methodologies is null
        || formulaEngine is null
            ? null
            : new CalculationRejectionReasons(
                rowStore, cellStore, metadata, periods, methodologies, formulaEngine, columnMapper, results, monthRouter, texts);

    /// <summary>
    /// Reference path for the parity test: read the row keys of whole periods (as before the row-key fix) instead of only the keys of the
    /// rule issues. The answer must be the same either way.
    /// </summary>
    internal bool ReadWholePeriodRows { get; init; }

    /// <summary>Право на перегляд документа (`02-contracts.md` §9).</summary>
    public const string Permission = "Document.View";

    /// <summary>Віддає поточні проблеми.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="year">
    /// ✎ LAND-YEAR L6: для документа річної розкладки — проблеми ВСІХ місяців року періоду (прогін методології — по
    /// місяцях, а річний аркуш один), кожна з <see cref="CalculationIssueDto.MonthNumber"/>; межі читання — свого місяця
    /// (D-214). Інша розкладка — як без прапора.
    /// </param>
    public async Task<CalculationIssuesDto> HandleAsync(
        long documentId, int periodKey, long? sheetCopyId, CancellationToken ct, bool year = false)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ B-08: невидимий документ — 404, а не 403. ✎ b30 (огляд R3 HIGH-1): роль, звужена місяцями, поза своїм місяцем — 404.
        var view = new PeriodKey(periodKey);
        if (view.IsValid)
        {
            await DocumentVisibility.RequireVisibleInPeriodAsync(access, profile, documentId, periodKey, Permission, ct).ConfigureAwait(false);
        }
        else
        {
            await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);
        }

        // ✎ b30 (огляд R3 HIGH-1): рік — лише місяці, у яких читач бачить документ (і проблеми рядків, і проблеми джерела).
        var months = year
            && await YearDocumentPeriods.ResolveAsync(monthRouter, documentId, view, ct).ConfigureAwait(false) is { } all
            ? await DocumentVisibility.VisiblePeriodsAsync(access, profile, documents, documentId, all, ct).ConfigureAwait(false)
            : null;
        if (months is null)
        {
            var monthNumber = view.IsValid
                              && await YearDocumentPeriods.IsYearLayoutAsync(monthRouter, documentId, view, ct).ConfigureAwait(false)
                ? view.Sequence
                : (int?)null;
            var single = await PeriodAsync(profile, documentId, periodKey, sheetCopyId, monthNumber, ct).ConfigureAwait(false);
            return single with
            {
                SourceIssues = view.IsValid
                    ? await SourceIssuesAsync(profile, documentId, [periodKey], ct).ConfigureAwait(false)
                    : null,
                WaitingValues = view.IsValid && waiting is not null
                    ? await waiting.ListAsync(profile, documentId, [periodKey], sheetCopyId, ct).ConfigureAwait(false)
                    : null,
                Compositions = await CompositionIssues.NamedAsync(compositions, profile, single.Compositions, ct).ConfigureAwait(false),
            };
        }

        // Рік: проблеми кожного місяця — тим самим шляхом, що й один період (межі читання СВОГО місяця), потім разом.
        // ⚡ b27: читання рядків/комірок періодів-власників і правил версій — спільні для місяців однієї відповіді.
        var shared = new CalculationReasonsReadCache { PrefetchPeriodRows = true };

        // ⚡ b31 issues-sql: проблеми й помилки формул УСІХ місяців — по одному запиту (раніше по запиту на місяць).
        var issueRows = await issues.ListForPeriodsAsync(documentId, months, sheetCopyId, ct).ConfigureAwait(false);
        var errorRows = formulaErrors is null
            ? null
            : await formulaErrors.ListForPeriodsAsync(documentId, months, sheetCopyId, ct).ConfigureAwait(false);
        var prefetched = new YearRows(issueRows, errorRows) { Arguments = reasons?.NewArguments() };
        await PrimeYearAsync(profile, shared, documentId, sheetCopyId, months, prefetched, ct).ConfigureAwait(false);
        prefetched.Names = await LookupNamesAsync([.. (errorRows?.Values ?? []).SelectMany(v => v)], ct).ConfigureAwait(false);
        prefetched.Hints = await HintsOfYearAsync(profile, shared, documentId, sheetCopyId, months, prefetched, ct).ConfigureAwait(false);

        var parts = new List<CalculationIssuesDto>(months.Count);
        foreach (var month in months)
        {
            parts.Add(await PeriodAsync(profile, documentId, month, sheetCopyId, month % 100, ct, shared, prefetched).ConfigureAwait(false));
        }

        var errors = parts.Where(p => p.FormulaErrors is not null).SelectMany(p => p.FormulaErrors!).ToList();
        var tables = parts.Where(p => p.Tables is not null).SelectMany(p => p.Tables!)
            .DistinctBy(t => (t.TableCode, t.SheetCopyId))
            .ToList();
        var notes = parts.SelectMany(p => p.Notes ?? []).ToList();
        var wrongCompositions = parts.SelectMany(p => p.Compositions ?? []).ToList();
        return new CalculationIssuesDto(
            [.. parts.SelectMany(p => p.Items)],
            tables.Count == 0 ? null : tables,
            errors.Count == 0 ? null : [.. errors.Take(CalculationIssuesDto.MaxFormulaErrors)],
            errors.Count == 0 ? null : parts.Sum(p => p.FormulaErrorTotal ?? 0),
            await SourceIssuesAsync(profile, documentId, months, ct).ConfigureAwait(false),
            waiting is null ? null : await waiting.ListAsync(profile, documentId, months, sheetCopyId, ct).ConfigureAwait(false),
            wrongCompositions.Count == 0
                ? null
                : await CompositionIssues.NamedAsync(compositions, profile, wrongCompositions, ct).ConfigureAwait(false),
            notes.Count == 0 ? null : notes);
    }

    /// <summary>
    /// ✎ B80 N4 (R3.2): проблеми документа-джерела для періодів документа. Документ-джерело, якого читач не може відкрити
    /// (та сама видимість, що й <see cref="DocumentVisibility.RequireVisibleAsync(IAccessDecisionService, AccessProfile, long, CancellationToken)"/>),
    /// не називається: id, код проєкту, ключ і момент затвердження джерела — <c>null</c>, вид і місяці лишаються (D-6, R4.5).
    /// </summary>
    /// <remarks>Копія аркуша на результат не впливає: затвердження місяця — за оригіналами аркушів.</remarks>
    private async Task<IReadOnlyList<SourceIssueDto>?> SourceIssuesAsync(
        AccessProfile profile, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        if (sourceIssues is null)
        {
            return null;
        }

        // Nothing is written here: the source tables, the chosen document and the tokens of its state are read once for all the parts below.
        using var once = ReadBatchMemo.Begin();
        IReadOnlyList<SourceIssueRow> rows =
        [
            .. await sourceIssues.ListSourceIssuesAsync(documentId, periodKeys, ct).ConfigureAwait(false),
            .. await sourceIssues.ListOutdatedMonthsAsync(documentId, periodKeys, ct).ConfigureAwait(false),
        ];
        var seen = await OfSeenMonthsAsync(profile, documentId, rows, ct).ConfigureAwait(false);
        var empty = await VisibleEmptyMonthsAsync(profile, documentId, periodKeys, ct).ConfigureAwait(false);
        if (seen.Count == 0 && empty.Count == 0)
        {
            return null;
        }

        var visible = await SourceDocumentNames.OfAsync(
                access, profile, [.. seen.SelectMany(s => s).Select(r => r.SourceDocumentId).Concat(empty.Select(r => r.SourceDocumentId)).Distinct()], ct)
            .ConfigureAwait(false);

        return
        [
            .. seen.SelectMany(s => RowsOf(s, visible)).Select(r =>
            {
                var named = visible.Contains(r.SourceDocumentId);
                return new SourceIssueDto(
                    r.Kind,
                    r.MonthNumber,
                    r.SourceOwnerPeriodKey,
                    named ? r.SourceDocumentId : null,
                    named ? r.SourceProjectCode : null,
                    named ? r.SourceDocumentKey : null,
                    named ? r.SourceApprovedAt : null,
                    r.ApprovedAt,
                    r.SourceChangedAt,
                    ApprovedSheets: r.ApprovedSheets is null ? null : [.. r.ApprovedSheets.Select(s => s.NameL10n)],
                    SourcePeriodKind: r.SourcePeriodKind?.ToString());
            }),
            .. empty.Select(r =>
            {
                var named = visible.Contains(r.SourceDocumentId);
                return new SourceIssueDto(
                    r.Kind,
                    r.MonthNumber,
                    r.SourceOwnerPeriodKey,
                    named ? r.SourceDocumentId : null,
                    named ? r.SourceProjectCode : null,
                    named ? r.SourceDocumentKey : null,
                    SourceApprovedAt: null,
                    ApprovedAt: null,
                    Streams: named ? [.. r.Rows.SelectMany(x => x.Streams).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)] : null,
                    Rows: [.. r.Rows.Select(x => new SourceIssueRowDto(x.TableCode, x.SheetCopyId, x.RowKey))],
                    SourcePeriodKind: r.SourcePeriodKind?.ToString());
            }),
        ];
    }

    /// <summary>
    /// The rows of the sources of one month and kind. A change after an approval: one for each source the reader may open, and one for all
    /// the others together, so that they do not hide what he may see. Another kind is one row, because the document list counts its
    /// months; it is about a source he may open, if there is one.
    /// </summary>
    private static List<SourceIssueRow> RowsOf(IReadOnlyList<SourceIssueRow> sources, IReadOnlySet<long> visible)
    {
        var open = sources.Where(s => visible.Contains(s.SourceDocumentId)).ToList();
        var others = sources.Where(s => !visible.Contains(s.SourceDocumentId)).ToList();
        if (sources[0].Kind != ISourceIssueReader.SourceChangedAfterApproval)
        {
            return [SourceIssueRow.Join([.. open, .. others])];
        }

        return others.Count == 0 ? open : [.. open, SourceIssueRow.Join(others)];
    }

    /// <summary>
    /// The sources of each row. Only months in which the reader sees at least one table of the document: other months are not named here.
    /// The same for sheets: a source of approved sheets names those the reader sees, and is left out when there is none.
    /// </summary>
    private async Task<IReadOnlyList<IReadOnlyList<SourceIssueRow>>> OfSeenMonthsAsync(
        AccessProfile profile, long documentId, IReadOnlyList<SourceIssueRow> rows, CancellationToken ct)
    {
        var months = rows.Select(SourcesOf).ToList();
        if (months.Count == 0 || !DocumentSheetVisibility.HasRestrictions(profile))
        {
            return months;
        }

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        return
        [
            .. months
                .Select(sources => sources
                    .Where(s => DocumentSheetVisibility.SeesIssueOfMonth(scope, s.PeriodKey, s.ApprovedSheets?.Select(x => x.SheetDefId)))
                    .Select(OfSeenSheets)
                    .ToList())
                .Where(sources => sources.Count > 0),
        ];

        // The kind is that of the joined row: whether the month is closed is asked after the sources are joined.
        static IReadOnlyList<SourceIssueRow> SourcesOf(SourceIssueRow row)
            => row.PerSource is { } sources ? [.. sources.Select(s => s with { Kind = row.Kind })] : [row];

        // The moment is the earliest approval of all the sheets of the row, so it is told only to who sees each of them whole, as in the
        // history of the workflow.
        SourceIssueRow OfSeenSheets(SourceIssueRow row)
        {
            var month = scope.InPeriod(new PeriodKey(row.PeriodKey));
            var whole = row.ApprovedSheets is { } sheets
                ? sheets.All(s => month.SeesWholeSheet(s.SheetDefId))
                : !DocumentSheetVisibility.IsProjectNarrowed(month);
            return row with
            {
                ApprovedAt = whole ? row.ApprovedAt : null,
                ApprovedSheets = row.ApprovedSheets is null ? null : [.. row.ApprovedSheets.Where(s => month.CanReadSheet(s.SheetDefId))],
            };
        }
    }

    /// <summary>
    /// ✎ land-gas-silent-zero: місяці без складу, що мають хоч один рядок ВИДИМОЇ читачеві таблиці (межі читання періоду, як у
    /// проблем рядків): ключ рядка схованої таблиці не витікає, а місяць лише зі схованими рядками не називається.
    /// </summary>
    private async Task<IReadOnlyList<SourceEmptyMonthRow>> VisibleEmptyMonthsAsync(
        AccessProfile profile, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var rows = await sourceIssues!.ListEmptyMonthsAsync(documentId, periodKeys, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        return
        [
            .. rows
                .Select(r =>
                {
                    var readable = scope.InPeriod(new PeriodKey(r.PeriodKey));
                    return r with { Rows = [.. r.Rows.Where(x => readable.CanReadTable(x.TableDefId))] };
                })
                .Where(r => r.Rows.Count > 0),
        ];
    }

    /// <summary>⚡ b31: проблеми й помилки формул усіх місяців відповіді «за рік», прочитані наперед одним запитом.</summary>
    private sealed record YearRows(
        IReadOnlyDictionary<int, IReadOnlyList<CalculationIssueRow>> Issues,
        IReadOnlyDictionary<int, IReadOnlyList<FormulaErrorView>>? Errors)
    {
        /// <summary>Read limits by period: a month is walked twice (collecting, then the answer), and its inputs name other months.</summary>
        public Dictionary<int, DocumentReadScope> Readable { get; } = [];

        /// <summary>Arguments of the category rules: the months mostly have the same methodology versions.</summary>
        public RuleArguments? Arguments { get; init; }

        /// <summary>Names of the registry entries in the formula errors of all months.</summary>
        public IReadOnlyDictionary<(int ColumnDefId, long EntryId), LocalizedText>? Names { get; set; }

        /// <summary>Hints by month; <c>null</c> - each month asks for its own.</summary>
        public IReadOnlyDictionary<int, CalculationIssueHintSet>? Hints { get; set; }
    }

    /// <summary>The hints for the rows without a rule of all months together; <c>null</c> - no such rows, or each month asks for its own.</summary>
    private async Task<IReadOnlyDictionary<int, CalculationIssueHintSet>?> HintsOfYearAsync(
        AccessProfile profile, CalculationReasonsReadCache shared, long documentId, long? sheetCopyId, IReadOnlyList<int> months,
        YearRows prefetched, CancellationToken ct)
    {
        if (hints is null)
        {
            return null;
        }

        var asked = new List<CalculationIssueHintMonth>();
        foreach (var month in months)
        {
            var key = new PeriodKey(month);
            if (!key.IsValid || !prefetched.Issues.TryGetValue(month, out var rows) || !rows.Any(HasNoRule))
            {
                continue;
            }

            var anyPeriod = shared.ReadScope ??= await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
            var readable = await ReadableAsync(documentId, month, anyPeriod, prefetched.Readable, ct).ConfigureAwait(false);
            var unmatched = VisibleOf(rows, readable).Where(HasNoRule).ToList();
            if (unmatched.Count > 0)
            {
                asked.Add(new CalculationIssueHintMonth(key, unmatched, readable.CanReadColumn));
            }
        }

        return asked.Count == 0
            ? null
            : await hints.BuildYearAsync(documentId, sheetCopyId, asked, shared, ct).ConfigureAwait(false);
    }

    /// <summary>The limits of the slice in a period: a column whose owner month is closed to the reader is closed here too.</summary>
    private async Task<DocumentReadScope> ReadableAsync(
        long documentId, int periodKey, DocumentReadScope anyPeriod, Dictionary<int, DocumentReadScope> known, CancellationToken ct)
    {
        if (!known.TryGetValue(periodKey, out var readable))
        {
            var key = new PeriodKey(periodKey);
            readable = key.IsValid
                ? await MonthOwnerReadScope.InPeriodAsync(monthRouter, metadata, documentId, key, anyPeriod, ct).ConfigureAwait(false)
                : anyPeriod;
            known.Add(periodKey, readable);
        }

        return readable;
    }

    /// <summary>
    /// ⚡ b31 issues-sql: наперед (по одному запиту на ВСІ місяці) — межі періодів, профілі прогонів, екземпляри й рядки, профілі
    /// прогонів кроків проблем; перший прохід за місяцями збирає адреси комірок і правила, а їх читання — разом. Другий прохід
    /// (<see cref="PeriodAsync"/>) бере все з пам'яті. Відповідь та сама: збір лише прибирає зайві звернення.
    /// </summary>
    private async Task PrimeYearAsync(
        AccessProfile profile, CalculationReasonsReadCache shared, long documentId, long? sheetCopyId, IReadOnlyList<int> months,
        YearRows prefetched, CancellationToken ct)
    {
        var withRows = months
            .Where(m => (prefetched.Issues.TryGetValue(m, out var i) && i.Count > 0)
                        || (prefetched.Errors is not null && prefetched.Errors.TryGetValue(m, out var e) && e.Count > 0))
            .ToList();
        if (withRows.Count == 0)
        {
            return;
        }

        // The limits of each month ask for the version of that month: one query for all of them.
        if (monthRouter is not null)
        {
            await monthRouter.PrimeDocumentsAsync(documentId, months, ct).ConfigureAwait(false);
        }

        // Профілі прогонів кроків проблем StepError — один запит на всі місяці (TraceFactsAsync бере з пам'яті).
        var runIds = prefetched.Issues.Values
            .SelectMany(v => v)
            .Where(r => r.Kind == ICalculationIssueStore.StepError && r.CalculationRunId is not null)
            .Select(r => r.CalculationRunId!.Value)
            .Distinct()
            .ToList();
        if (traces is not null && runIds.Count > 0)
        {
            shared.TraceProfiles = await traces.ReadRunProfilesAsync(runIds, ct).ConfigureAwait(false);
        }

        if (reasons is null || rowStore is null || periods is null)
        {
            return;
        }

        // Only the row keys of rule issues are ever looked up (reason and owner-period values): read just those keys. Every month must
        // have its issues prefetched, else a month read later could ask for a key that was not read - then the whole period is read.
        IReadOnlyDictionary<int, IReadOnlySet<string>>? wantedKeys = !ReadWholePeriodRows && months.All(prefetched.Issues.ContainsKey)
            ? prefetched.Issues.Values
                .SelectMany(v => v)
                .Where(r => HasRuleReason(r.Kind))
                .GroupBy(r => r.TableDefId)
                .ToDictionary(g => g.Key, g => (IReadOnlySet<string>)g.Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal))
            : null;
        await shared.PrimeYearAsync(rowStore, periods, results, documentId, months, ct, wantedKeys).ConfigureAwait(false);

        // Опубліковані версії методологій усіх місяців — одним читанням (лише кеш: що саме побачить читач, не змінюється).
        var methodologyIds = prefetched.Issues.Values
            .SelectMany(v => v)
            .Where(r => HasRuleReason(r.Kind))
            .Select(r => r.MethodologyId)
            .OfType<int>()
            .Distinct()
            .ToList();
        if (methodologies is not null && methodologyIds.Count > 0)
        {
            _ = await shared.PublishedVersionsOfAsync(methodologies, methodologyIds, ct).ConfigureAwait(false);
        }

        // Перший прохід: лише збір адрес комірок (нічого не читає з бази й нічого не віддає).
        shared.CollectOnly = true;
        try
        {
            foreach (var month in withRows)
            {
                await PeriodAsync(profile, documentId, month, sheetCopyId, month % 100, ct, shared, prefetched).ConfigureAwait(false);
            }
        }
        finally
        {
            shared.CollectOnly = false;
        }

        await reasons.FlushCollectedAsync(shared, ct).ConfigureAwait(false);
    }

    /// <summary>Проблеми одного періоду (межі читання цього періоду); <paramref name="monthNumber"/> — позначка рядків.</summary>
    private async Task<CalculationIssuesDto> PeriodAsync(
        AccessProfile profile, long documentId, int periodKey, long? sheetCopyId, int? monthNumber, CancellationToken ct,
        CalculationReasonsReadCache? shared = null, YearRows? prefetched = null)
    {
        var rows = prefetched is not null && prefetched.Issues.TryGetValue(periodKey, out var preRows)
            ? preRows
            : await issues.ListAsync(documentId, periodKey, sheetCopyId, ct).ConfigureAwait(false);
        IReadOnlyList<FormulaErrorView> errorRows = formulaErrors is null
            ? []
            : prefetched?.Errors is not null && prefetched.Errors.TryGetValue(periodKey, out var preErrors)
                ? preErrors
                : await formulaErrors.ListAsync(documentId, periodKey, sheetCopyId, ct).ConfigureAwait(false);
        if (rows.Count == 0 && errorRows.Count == 0)
        {
            return new CalculationIssuesDto([]);
        }

        var key = new PeriodKey(periodKey);
        var anyPeriod = shared?.ReadScope ?? await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        if (shared is not null)
        {
            shared.ReadScope = anyPeriod;
        }

        var known = prefetched?.Readable ?? [];
        var readable = await ReadableAsync(documentId, periodKey, anyPeriod, known, ct).ConfigureAwait(false);

        // Q-17 (G5): межа D-214 періоду-власника колонки — одна область на власника (їх ≤ 13), як OwnerScopeMask.
        var ownerScopes = new Dictionary<PeriodKey, DocumentReadScope>();
        bool CanReadInOwner(PeriodKey owner, int columnId)
        {
            if (!ownerScopes.TryGetValue(owner, out var scope))
            {
                ownerScopes[owner] = scope = anyPeriod.InPeriod(owner);
            }

            return scope.CanReadColumn(columnId);
        }

        // The notes about hidden owners are no problems: they go apart, and nothing counts them.
        var all = VisibleOf(rows, readable).ToList();
        var seen = all.Where(r => r.Kind != ICalculationIssueStore.RegistryNote).ToList();
        var visible = seen.Where(r => r.Kind != ICalculationIssueStore.CompositionSum).ToList();

        // ⚡ b31: перший прохід «за рік» — лише збір (адреси комірок, правила); відповіді не будує.
        if (shared is { CollectOnly: true })
        {
            var toCollect = visible.Where(r => HasRuleReason(r.Kind)).ToList();
            if (reasons is not null && toCollect.Count > 0 && key.IsValid)
            {
                _ = await reasons.BuildAsync(documentId, key, sheetCopyId, toCollect, readable.CanReadColumn, CanReadInOwner, ct, shared, prefetched?.Arguments)
                    .ConfigureAwait(false);
            }

            return new CalculationIssuesDto([]);
        }

        var names = prefetched?.Names ?? await LookupNamesAsync(errorRows, ct).ConfigureAwait(false);
        var (formulaErrorItems, visibleErrorCount) = await FormulaErrorsOfAsync(
                errorRows, readable, period => ReadableAsync(documentId, period, anyPeriod, known, ct), names, currentUser.Language, monthNumber, profile, anyPeriod.ProjectId, ct)
            .ConfigureAwait(false);

        // Підказка «що приймають правила» — лише рядкам без правила: відхиленому рядку (і рядку без входів, AN-164)
        // правило вже підійшло.
        // B66: лише справді «без правила» — StepError і RowInactive правило вже закрило (чи відсіяв фільтр активності).
        var unmatched = visible.Where(HasNoRule).ToList();
        var built = hints is null || unmatched.Count == 0 || !key.IsValid
            ? CalculationIssueHintSet.Empty
            : prefetched?.Hints?.GetValueOrDefault(periodKey)
              ?? await hints.BuildAsync(documentId, key, sheetCopyId, unmatched, readable.CanReadColumn, ct).ConfigureAwait(false);

        var traceFacts = await TraceFactsAsync(visible, shared, ct).ConfigureAwait(false);

        var rejected = visible.Where(r => HasRuleReason(r.Kind)).ToList();
        var why = reasons is null || rejected.Count == 0 || !key.IsValid
            ? new Dictionary<(int, string, int?), CalculationRejectionReason>()
            : await reasons.BuildAsync(documentId, key, sheetCopyId, rejected, readable.CanReadColumn, CanReadInOwner, ct, shared, prefetched?.Arguments)
                .ConfigureAwait(false);

        return new CalculationIssuesDto(
            [
                .. visible.Select(r =>
                {
                    var reason = HasRuleReason(r.Kind)
                        ? why.GetValueOrDefault((r.TableDefId, r.RowKey, r.MethodologyId))
                        : null;

                    return new CalculationIssueDto(
                        r.TableCode,
                        r.SheetCopyId,
                        r.RowNumber,
                        r.RowKey,
                        reason is { ByMonth: true } ? ICalculationIssueStore.InputsByMonth : r.Kind,
                        r.MethodologyCode,
                        r.DetectedAt,
                        reason is null && r.Kind == ICalculationIssueStore.NoMatchingRule
                            ? built.CurrentValues.GetValueOrDefault((r.TableDefId, r.RowKey))
                            : null,
                        reason?.RuleCode,
                        r.HeldColumn is { } heldColumn
                            ? [new CalculationIssueColumnDto(heldColumn.Code, heldColumn.Name)]
                            : reason is null || reason.Columns.Count == 0
                            ? null
                            : [.. reason.Columns.Select(c => new CalculationIssueColumnDto(c.Code, c.Name))],
                        monthNumber,
                        r.StepCode,
                        r.ErrorCode,
                        r.AffectedCount,
                        r.MethodologyId,
                        TraceStateOf(r, traceFacts),
                        r.RowKeys);
                }),
            ],
            built.Tables.Count == 0 ? null : built.Tables,
            formulaErrorItems,
            formulaErrorItems is null ? null : visibleErrorCount,
            Compositions: CompositionIssues.OfMonth(seen.Where(r => r.Kind == ICalculationIssueStore.CompositionSum), periodKey),
            Notes: HiddenOwnerNote.OfMonth(all.Where(r => r.Kind == ICalculationIssueStore.RegistryNote), periodKey));
    }

    /// <summary>
    /// ✎ C-1 (D-475): група «Помилки формул» — лише видимі комірки; закриті входи, формула з закритим входом і закрите
    /// джерело не віддаються (S6).
    /// </summary>
    private async Task<(IReadOnlyList<FormulaErrorIssueDto>? Items, int Total)> FormulaErrorsOfAsync(
        IReadOnlyList<FormulaErrorView> rows, DocumentReadScope readable, Func<int, Task<DocumentReadScope>> readableIn,
        IReadOnlyDictionary<(int ColumnDefId, long EntryId), LocalizedText> names, string language, int? monthNumber,
        AccessProfile profile, int projectId, CancellationToken ct)
    {
        // ✎ B78: значення довідникової колонки — назвою запису мовою користувача («Diesel», а не «37»).
        string? ValueOf(Recalculation.FormulaErrorInputRecord input)
            => input.Value is { } raw
               && long.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
               && names.TryGetValue((input.ColumnDefId, id), out var name)
               && (name.Get(language) ?? name.Get("en")) is { Length: > 0 } text
                ? text
                : input.Value;

        var visible = rows
            .Where(v => readable.CanReadTable(v.Row.TableDefId) && readable.CanReadColumn(v.Row.ColumnDefId))
            .ToList();
        if (visible.Count == 0)
        {
            return (null, 0);
        }

        // An input or a cause of another period is judged by the limits of THAT period.
        var limits = new Dictionary<int, DocumentReadScope>();
        bool CanSee(int periodKey, int tableDefId, int columnDefId)
            => limits[periodKey].CanReadTable(tableDefId) && limits[periodKey].CanReadColumn(columnDefId);

        // ✎ C-1 (координатор 12.11, зручність): ОДИН запис на корінь помилки з кількістю залежних — «не оновлено» може
        // бути в кожному рядку великої таблиці, і перелік по комірці був би непридатним; залежні позначає сітка.
        // Корінь — власна помилка (Error); ключ кореня — (період, таблиця, рядок, колонка), той самий, що в джерелі
        // Blocked. Залежні, чий корінь у переліку не показаний (закритий, інший період чи копія), — один запис на джерело.
        static (int, int, string, int) RootKey(FormulaErrorRow row)
            => (row.PeriodKey, row.TableDefId, row.RowKey, row.ColumnDefId);

        static (int, int, string, int) SourceKey(FormulaErrorRow row)
            => (row.SourcePeriodKey ?? row.PeriodKey, row.SourceTableDefId ?? 0, row.SourceRowKey ?? string.Empty,
                row.SourceColumnDefId ?? 0);

        var roots = visible.Where(v => v.Row.Kind == Domain.Entities.Calculations.FormulaError.ErrorKind).ToList();
        var rootKeys = roots.Select(r => RootKey(r.Row)).ToHashSet();
        var dependents = visible
            .Where(v => v.Row.Kind != Domain.Entities.Calculations.FormulaError.ErrorKind
                        && !Domain.Entities.Calculations.FormulaError.IsMark(v.Row.ErrorCode))
            .GroupBy(v => SourceKey(v.Row))
            .ToDictionary(g => g.Key, g => g.ToList());

        var entries = new List<(FormulaErrorView View, int Dependents)>();
        entries.AddRange(roots.Select(r => (r, dependents.TryGetValue(RootKey(r.Row), out var list) ? list.Count : 0)));
        entries.AddRange(dependents
            .Where(pair => !rootKeys.Contains(pair.Key))
            .Select(pair => (pair.Value[0], pair.Value.Count)));

        // fx-approved-month-mark: each marked number is an entry of its own (the person has to find it); after the errors, so the limit drops marks first.
        entries.AddRange(visible
            .Where(v => Domain.Entities.Calculations.FormulaError.IsMark(v.Row.ErrorCode))
            .Select(v => (v, 0)));

        // ⚠ Payload: стеля записів (коренів мало; записів «невидимих джерел» — не більше джерел).
        var shown = entries.Take(CalculationIssuesDto.MaxFormulaErrors)
            .Select(e => (e.View, e.Dependents, Inputs: Recalculation.FormulaErrorInputs.Parse(e.View.Row.InputsJson)))
            .ToList();
        foreach (var period in shown
                     .SelectMany(e => e.Inputs.Select(i => e.View.Row.PeriodKey + i.PeriodOffset)
                         .Append(e.View.Row.SourcePeriodKey ?? e.View.Row.PeriodKey))
                     .Distinct())
        {
            limits[period] = await readableIn(period).ConfigureAwait(false);
        }

        await misses
            .LoadAsync(shown.Select(e => Recalculation.FormulaErrorInputs.Search(e.View.Row.InputsJson)?.Registry).OfType<string>(), ct)
            .ConfigureAwait(false);

        Dto.RegistryMissDto? MissOf(FormulaErrorRow row, IReadOnlyList<Recalculation.FormulaErrorInputRecord> inputs)
        {
            if (misses.Of(Recalculation.FormulaErrorInputs.Search(row.InputsJson), profile, projectId, language) is not { } miss)
            {
                return null;
            }

            return inputs.FirstOrDefault(i => i.Value == miss.Value) is { } input ? miss with { Value = ValueOf(input) ?? miss.Value } : miss;
        }

        return ([.. shown.Select(entry =>
        {
            var (v, dependentCount, inputs) = entry;
            var hidden = inputs.Any(i => !CanSee(v.Row.PeriodKey + i.PeriodOffset, i.TableDefId, i.ColumnDefId));
            var source = v.Row.SourceTableDefId is { } st && v.Row.SourceColumnDefId is { } sc
                         && CanSee(v.Row.SourcePeriodKey ?? v.Row.PeriodKey, st, sc)
                         && v.SourceTableCode is { } stc && v.SourceColumnCode is { } scc
                ? new Dto.FormulaErrorSourceDto(
                    stc, v.Row.SourceRowKey ?? string.Empty, scc,
                    v.Row.SourcePeriodKey == v.Row.PeriodKey ? null : v.Row.SourcePeriodKey)
                : null;
            var isError = v.Row.Kind == Domain.Entities.Calculations.FormulaError.ErrorKind;
            return new FormulaErrorIssueDto(
                v.TableCode, v.Row.SheetCopyId, v.Row.RowKey, v.RowOrdinal, v.RowLabelL10n, v.ColumnCode, v.ColumnHeaderL10n,
                v.Row.Kind, v.Row.ErrorCode,
                hidden ? null : v.Formula,
                isError
                    ? [.. inputs.Where(i => CanSee(v.Row.PeriodKey + i.PeriodOffset, i.TableDefId, i.ColumnDefId))
                        .Select(i => new FormulaErrorInputDto(
                            i.TableCode ?? string.Empty, i.RowKey, i.ColumnCode ?? string.Empty, i.PeriodOffset, ValueOf(i)))]
                    : null,
                source, v.Row.Since, dependentCount, monthNumber, hidden ? null : v.SourceTemplateCode,
                hidden ? null : MissOf(v.Row, inputs));
        })], visible.Count);
    }

    /// <summary>
    /// ✎ B78: назви записів довідника для цілочисельних входів власних помилок — один запит на відповідь; без сховища
    /// чи без таких входів — без запиту.
    /// </summary>
    private async Task<IReadOnlyDictionary<(int ColumnDefId, long EntryId), LocalizedText>> LookupNamesAsync(
        IReadOnlyList<FormulaErrorView> rows, CancellationToken ct)
    {
        var refs = new HashSet<(int ColumnDefId, long EntryId)>();
        foreach (var row in rows.Where(r => r.Row.Kind == Domain.Entities.Calculations.FormulaError.ErrorKind))
        {
            foreach (var input in Recalculation.FormulaErrorInputs.Parse(row.Row.InputsJson))
            {
                if (input.Value is { } raw
                    && long.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
                {
                    refs.Add((input.ColumnDefId, id));
                }
            }
        }

        return formulaErrors is null || refs.Count == 0
            ? new Dictionary<(int ColumnDefId, long EntryId), LocalizedText>()
            : await formulaErrors.LookupNamesAsync(refs, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ D-565: факт «чиї кроки записано» прогонів, що дали проблеми <c>StepError</c>, — одним запитом.
    /// </summary>
    private async Task<IReadOnlyDictionary<long, TraceStepsFact?>> TraceFactsAsync(
        IReadOnlyList<CalculationIssueRow> rows, CalculationReasonsReadCache? shared, CancellationToken ct)
    {
        var runIds = rows
            .Where(r => r.Kind == ICalculationIssueStore.StepError && r.CalculationRunId is not null)
            .Select(r => r.CalculationRunId!.Value)
            .Distinct()
            .ToList();
        if (traces is null || runIds.Count == 0)
        {
            return new Dictionary<long, TraceStepsFact?>();
        }

        // ⚡ b31: у відповіді «за рік» профілі прочитано наперед усім місяцям разом — беруться ті, що потрібні цьому місяцю.
        IReadOnlyDictionary<long, string?> profiles = shared?.TraceProfiles is { } preloaded
            ? runIds.Where(preloaded.ContainsKey).ToDictionary(id => id, id => preloaded[id])
            : await traces.ReadRunProfilesAsync(runIds, ct).ConfigureAwait(false);
        return profiles.ToDictionary(p => p.Key, p => ModuleProfile.ReadTraceSteps(p.Value));
    }

    /// <summary>
    /// ✎ D-565: чи записав прогін проблеми кроки її методології. Прогін до D-565 (факту немає) писав кроки за
    /// <c>TraceLevel</c> версії — «записано»; прогону вже немає чи методологія невідома — <c>null</c> (не вгадуємо).
    /// </summary>
    private static string? TraceStateOf(CalculationIssueRow row, IReadOnlyDictionary<long, TraceStepsFact?> facts)
    {
        if (row.Kind != ICalculationIssueStore.StepError
            || row.CalculationRunId is not { } runId
            || row.MethodologyId is not { } methodologyId
            || !facts.TryGetValue(runId, out var fact))
        {
            return null;
        }

        return fact is null || fact.StepsRecorded(methodologyId)
            ? CalculationIssueDto.TraceStepsRecorded
            : CalculationIssueDto.TraceStepsNotRecorded;
    }

    /// <summary>
    /// Чи підійшло рядку правило методології — тоді причина йде правилом і колонками, які треба заповнити
    /// (<see cref="CalculationRejectionReasons"/>), а не підказкою «що приймають правила».
    /// </summary>
    private static bool HasRuleReason(string kind)
        => kind is ICalculationIssueStore.CategoryRuleRejected or ICalculationIssueStore.MissingInputs;

    /// <summary>Only a row that no rule matched: a failed step and a row left out as inactive had their rule.</summary>
    private static bool HasNoRule(CalculationIssueRow row) => row.Kind == ICalculationIssueStore.NoMatchingRule;

    /// <summary>
    /// The rows a reader may see. An entry about a column is only for a reader of the column; a column that no longer exists holds nothing.
    /// </summary>
    private static List<CalculationIssueRow> VisibleOf(IReadOnlyList<CalculationIssueRow> rows, DocumentReadScope readable)
        => rows
            .Where(r => readable.CanReadTable(r.TableDefId)
                        && (r.Kind is not (ICalculationIssueStore.YearResultHeld or ICalculationIssueStore.YearResultMissing or ICalculationIssueStore.YearResultOutdated) || (r.HeldColumn is { } held && readable.CanReadColumn(held.ColumnDefId))))
            .ToList();
}
