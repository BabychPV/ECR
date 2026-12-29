// src/Ecr.Application/Workflow/SubmitBlockChecks.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow;

/// <summary>
/// ✎ validate-submit-parity (P-1201-VALIDATE-ISSUES, AC-3): перевірки, на яких зупиняє ПОДАННЯ, — ОДИН код для
/// <see cref="SubmitSheetHandler"/> (кидає) і «Перевірити» (<c>ValidateDocumentHandler</c>, показує): осиротілі рядки і
/// застарілі результати методологій. Гейти джерела — <see cref="SourceMonthApprovalCheck"/> і
/// <see cref="SourceCascadePendingCheck"/> (їхні <c>Find…</c>). Кожен <c>Find…</c> повертає ту саму відмову, що кидало
/// подання, або <c>null</c>; другої копії умов немає.
/// </summary>
public static class SubmitBlockChecks
{
    /// <summary>Ключ каталогу відмови «рядки з втраченим посиланням на реєстр».</summary>
    public const string OrphanedRowsMessageKey = "err.ECR-SUB-4221.orphanedRows";

    /// <summary>Ключ каталогу відмови «результати методологій застаріли».</summary>
    public const string StaleMethodologyMessageKey = "err.ECR-SUB-4221.staleMethodologyResults";

    /// <summary>Refusal "the month was never calculated"; the person may recalculate the sheet.</summary>
    public const string NeverCalculatedMessageKey = "err.ECR-SUB-4221.neverCalculated";

    /// <summary>The same for a person who may not recalculate: the text says whom to ask.</summary>
    public const string NeverCalculatedNoRightMessageKey = "err.ECR-SUB-4221.neverCalculatedNoRight";

    /// <summary>
    /// Refusal "the sheet reads results of a sheet that is behind", with the name of that one. A calculation goes on to the readers, never
    /// to the sources, so "recalculate" on the sheet itself would end in the same refusal.
    /// </summary>
    public const string StaleSourceSheetMessageKey = "err.ECR-SUB-4221.staleSourceSheet";

    /// <summary>The same when no single visible sheet helps: the whole document has to be calculated.</summary>
    public const string StaleSourcesMessageKey = "err.ECR-SUB-4221.staleSources";

    /// <summary>The same for a person who may not calculate the whole document: the text says whom to ask.</summary>
    public const string StaleSourcesNoRightMessageKey = "err.ECR-SUB-4221.staleSourcesNoRight";

    /// <summary>The sheet reads numbers of other months that are out of date: those months, named in the text, have to be calculated.</summary>
    public const string StaleMonthsMessageKey = "err.ECR-SUB-4221.staleSourceMonths";

    /// <summary>The same for a person who may not calculate the whole document: the text says whom to ask.</summary>
    public const string StaleMonthsNoRightMessageKey = "err.ECR-SUB-4221.staleSourceMonthsNoRight";

    /// <summary>The same when the person may not see one of those months: none is named, a colleague who sees them all has to look.</summary>
    public const string StaleMonthsHiddenMessageKey = "err.ECR-SUB-4221.staleSourceMonthsHidden";

    /// <summary>
    /// Whether the message says that the numbers of a sheet don't hold its inputs (out of date, or never calculated). A recalculation
    /// clears both, so a stored one is always replaced by what is true now.
    /// </summary>
    /// <param name="messageKey">Key of the message.</param>
    public static bool IsAboutFreshness(string? messageKey)
        => messageKey is StaleMethodologyMessageKey or NeverCalculatedMessageKey or NeverCalculatedNoRightMessageKey
            or StaleSourceSheetMessageKey or StaleSourcesMessageKey or StaleSourcesNoRightMessageKey || IsAboutOtherMonths(messageKey);

    /// <summary>Whether the message says that the sheet reads old numbers of other months: this month alone may look up to date then.</summary>
    /// <param name="messageKey">Key of the message.</param>
    public static bool IsAboutOtherMonths(string? messageKey)
        => messageKey is StaleMonthsMessageKey or StaleMonthsNoRightMessageKey or StaleMonthsHiddenMessageKey;

    /// <summary>Осиротілі рядки (ФВ-8.13), відмова подання; <c>null</c> — немає.</summary>
    /// <remarks>
    /// ⛔ S6 (ФВ-6.6): блокують УСІ сироти документа, але відмова називає лише рядки таблиць, які читач бачить; коли видимих
    /// немає — одне знеособлене зауваження без числа й адреси.
    /// </remarks>
    public static async Task<BusinessRuleException?> FindOrphanedRowsAsync(
        IRowStore rowStore,
        IAccessDecisionService access,
        AccessProfile profile,
        long documentId,
        PeriodKey key,
        CancellationToken ct)
    {
        // ⚠ Саме GetOrphanedRowIdsAsync, а не GetOrphanFlagsAsync: у другого перший аргумент — TableInstanceId.
        var orphaned = await rowStore.GetOrphanedRowIdsAsync(documentId, key, ct).ConfigureAwait(false);
        if (orphaned.Count == 0)
        {
            return null;
        }

        var visibleOrphans = await VisibleOrphansAsync(rowStore, access, profile, documentId, key, orphaned, ct)
            .ConfigureAwait(false);
        if (visibleOrphans.Count == 0)
        {
            return new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                "Подання неможливе: є зауваження поза вашою видимістю.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = Validation.HiddenValidationIssues.MessageKey,
                });
        }

        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked,
            $"Подання неможливе: рядків із втраченим посиланням на реєстр — {visibleOrphans.Count}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = OrphanedRowsMessageKey,
                ["rowCount"] = visibleOrphans.Count.ToString(CultureInfo.InvariantCulture),
                ["rowIds"] = visibleOrphans,
            });
    }

    /// <summary>Осиротілі рядки, які читач має право бачити (S6). Документ без прихованих таблиць — список як є.</summary>
    private static async Task<IReadOnlyList<long>> VisibleOrphansAsync(
        IRowStore rowStore,
        IAccessDecisionService access,
        AccessProfile profile,
        long documentId,
        PeriodKey key,
        IReadOnlyList<long> orphaned,
        CancellationToken ct)
    {
        var readable = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        if (readable.HiddenTableIds().Count == 0)
        {
            return orphaned;
        }

        var tableOfRow = await rowStore.GetTableDefIdsOfRowsAsync(orphaned, key, ct).ConfigureAwait(false);
        return
        [
            .. orphaned.Where(rowId => tableOfRow.TryGetValue(rowId, out var tableDefId)
                                       && readable.CanReadTable(tableDefId)),
        ];
    }

    /// <summary>
    /// Застарілі результати методологій аркуша (F-02/F-05), відмова подання; <c>null</c> — свіжі або аркуш без прив'язки.
    /// </summary>
    /// <remarks>
    /// <c>boundMethodologyIds</c> — методології, прив'язані до таблиць аркуша (порожньо — перевірки немає); <c>sheetTableIds</c> —
    /// живі таблиці аркуша. <c>year</c> - the caller asks several months in one request; <c>null</c> - only this one.
    /// <c>names</c> - names of the periods; <c>null</c> - they are written as months.
    /// </remarks>
    public static async Task<BusinessRuleException?> FindStaleMethodologyResultsAsync(
        IMethodologyStore methodologies,
        ITemplateVersionStore versions,
        IScriptRuntimeStore? scriptRuntime,
        IAccessDecisionService access,
        AccessProfile profile,
        TemplateVersionSnapshot snapshot,
        int templateVersionId,
        IReadOnlyCollection<int> sheetTableIds,
        IReadOnlyList<int> boundMethodologyIds,
        long documentId,
        int periodKey,
        CancellationToken ct,
        OldNumbersRead? oldNumbers = null,
        Documents.Issues.SheetsOfYear? year = null,
        PeriodNames? names = null, IDocumentStore? documents = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(boundMethodologyIds);

        // The formulas of the sheet are calculated by its own submission, those of the sheets it reads are not.
        oldNumbers ??= new OldNumbersRead(methodologies, versions, snapshot, templateVersionId, documentId, periodKey);
        if (snapshot.Sheets.FirstOrDefault(s => s.Tables.Any(t => sheetTableIds.Contains(t.Id))) is { } reader
            && await oldNumbers.MonthsBehindAsync(reader.Id, ct).ConfigureAwait(false) is { Count: > 0 } months)
        {
            return months.All(m => m == periodKey)
                ? await StaleSourcesAsync(access, profile, source: null, documentId, new(periodKey), ct, year, names).ConfigureAwait(false)
                : await StaleMonthsAsync(access, profile, documents, months, documentId, ct, year, names).ConfigureAwait(false);
        }

        // At most two sources: from the second on only the whole document helps.
        var found = await FreshnessOfSheetAsync(
            methodologies, versions, scriptRuntime, snapshot, templateVersionId, sheetTableIds, boundMethodologyIds, documentId, periodKey,
            mostSources: 2, ct, year).ConfigureAwait(false);
        if (found is null)
        {
            return null;
        }

        var (freshness, behind, freshnessTables) = found;
        if (behind.Count > 0)
        {
            // Calculating the source calculates the one methodology that reads it. Another one of this sheet may read something else.
            var oneIsEnough = behind.Count == 1
                              && (freshness is { IsStale: false, NeverCalculated: false } || boundMethodologyIds.Count == 1);
            return await StaleSourcesAsync(access, profile, oneIsEnough ? behind[0].Sheet : null, documentId, new(periodKey), ct, year, names)
                .ConfigureAwait(false);
        }

        if (!freshness.IsStale)
        {
            return freshness.NeverCalculated
                ? await NeverCalculatedAsync(access, profile, documentId, periodKey, ct, year, names).ConfigureAwait(false)
                : await RuleMonthsBehindAsync(
                        methodologies, versions, scriptRuntime, snapshot, templateVersionId, sheetTableIds, boundMethodologyIds, found,
                        oldNumbers, documentId, periodKey, year, ct).ConfigureAwait(false) is { Count: > 0 } ofRules
                    ? await StaleMonthsAsync(access, profile, documents, ofRules, documentId, ct, year, names).ConfigureAwait(false)
                    : null;
        }

        // ⛔ S6 (ФВ-6.6): `inputsChangedAt` — час правки, яка могла лежати в прихованій таблиці замикання. Читач, що не бачить
        // бодай однієї таблиці замикання, отримує те саме блокування без цього часу (`null`).
        var readable = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var seesAllInputs = freshnessTables is null
            ? readable.HiddenTableIds().Count == 0
            : freshnessTables.All(readable.CanReadTable);
        var monthText = await PeriodNames.TextAsync(names, [periodKey], ct).ConfigureAwait(false);

        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked,
            "Подання неможливе: результати методологій застаріли — "
            + "входи документа змінилися після прогону розрахунку.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = StaleMethodologyMessageKey,
                ["month"] = monthText,
                ["calculatedAt"] = freshness.CalculatedAt,
                ["inputsChangedAt"] = seesAllInputs ? freshness.InputsChangedAt : null,
            });
    }

    /// <summary>Whether the numbers of a sheet hold its inputs.</summary>
    /// <param name="Own">The sheet itself.</param>
    /// <param name="Behind">Sheets whose results it reads and which don't hold their own inputs.</param>
    /// <param name="Tables">The tables its numbers depend on; <c>null</c> - the whole document.</param>
    internal sealed record SheetFreshness(CalculationFreshness Own, IReadOnlyList<SourceBehind> Behind, IReadOnlyCollection<int>? Tables)
    {
        /// <summary>The numbers don't hold the inputs, or there are none.</summary>
        public bool IsBehind => Own.IsStale || Own.NeverCalculated || Behind.Count > 0;

        /// <summary>The methodologies of the sheet and all whose results they read.</summary>
        public IReadOnlyCollection<int> Methodologies { get; init; } = [];

        /// <summary>Those others alone.</summary>
        public IReadOnlyCollection<int> SourceMethodologies { get; init; } = [];

        /// <summary>The tables those others write to.</summary>
        public IReadOnlyCollection<int> SourceTables { get; init; } = [];
    }

    /// <summary>A sheet whose results are read and don't hold its inputs.</summary>
    /// <param name="Sheet">Sheet.</param>
    /// <param name="Of">Its freshness.</param>
    /// <param name="Tables">The tables its numbers depend on; <c>null</c> - the whole document.</param>
    internal sealed record SourceBehind(SheetDef Sheet, CalculationFreshness Of, IReadOnlyCollection<int>? Tables);

    /// <summary>
    /// The one answer about a sheet for the submission, "Check" and the approval; <c>null</c> - no methodology writes to it, or it is
    /// approved: nobody can calculate it, its numbers stay as they were approved.
    /// </summary>
    internal static async Task<SheetFreshness?> FreshnessOfSheetAsync(
        IMethodologyStore methodologies,
        ITemplateVersionStore versions,
        IScriptRuntimeStore? scriptRuntime,
        TemplateVersionSnapshot snapshot,
        int templateVersionId,
        IReadOnlyCollection<int> sheetTableIds,
        IReadOnlyList<int> boundMethodologyIds,
        long documentId,
        int periodKey,
        int mostSources,
        CancellationToken ct,
        Documents.Issues.SheetsOfYear? year = null)
    {
        if (boundMethodologyIds.Count == 0)
        {
            return null;
        }

        // ⛔ Не лише таблиці аркуша, а їхнє ЗАМИКАННЯ за графом формул (див. `FreshnessTablesAsync`).
        var (freshnessTables, sources) = await FreshnessTablesAsync(
            versions, scriptRuntime, snapshot, templateVersionId, sheetTableIds, boundMethodologyIds, ct).ConfigureAwait(false);
        // ✎ P-1204-ISSUES-ONE-SOURCE: свіжість — лише через SheetMonthState (одна функція для подання, «Перевірити», Issues, чипа).
        // One sheet asks: the last run may have calculated another one only.
        var ofMonth = year is null
            ? await Documents.Issues.SheetMonthState
                .FreshnessAsync(methodologies, documentId, periodKey, freshnessTables, ct).ConfigureAwait(false)
            : await year.FreshnessAsync(periodKey, freshnessTables, ct).ConfigureAwait(false);
        if (snapshot.Sheets.FirstOrDefault(s => s.Tables.Any(t => sheetTableIds.Contains(t.Id))) is not { } sheet)
        {
            return new SheetFreshness(ofMonth, [], freshnessTables);
        }

        if (ofMonth.ApprovedSheets.Contains(sheet.Id))
        {
            return null;
        }

        var own = ofMonth.OfSheet(sheet.Id);
        var behind = await SourcesBehindAsync(
            methodologies, versions, scriptRuntime, snapshot, templateVersionId, sheet.Id, boundMethodologyIds, sources, ofMonth,
            sheetIsBehind: own.IsStale || own.NeverCalculated, documentId, periodKey, mostSources, ct).ConfigureAwait(false);
        return new SheetFreshness(own, behind, freshnessTables)
        {
            Methodologies = [.. boundMethodologyIds.Union(sources.Methodologies)],
            SourceMethodologies = sources.Methodologies,
            SourceTables = sources.Tables,
        };
    }

    /// <summary>
    /// F335: the other months whose results the rules of the sheet read and which are out of date there. A month without a calculation has no old
    /// number: the rule says that itself. Nor does an approved sheet or a month that no recalculation may write.
    /// </summary>
    private static async Task<List<int>> RuleMonthsBehindAsync(
        IMethodologyStore methodologies,
        ITemplateVersionStore versions,
        IScriptRuntimeStore? scriptRuntime,
        TemplateVersionSnapshot snapshot,
        int templateVersionId,
        IReadOnlyCollection<int> sheetTableIds,
        IReadOnlyCollection<int> boundMethodologyIds,
        SheetFreshness here,
        OldNumbersRead oldNumbers,
        long documentId,
        int periodKey,
        Documents.Issues.SheetsOfYear? year,
        CancellationToken ct)
    {
        if (!oldNumbers.KeepsResultsByMonth
            || snapshot.Sheets.FirstOrDefault(s => s.Tables.Any(t => sheetTableIds.Contains(t.Id))) is not { } sheet)
        {
            return [];
        }

        var months = (await Validation.ResultsOfOtherMonths
            .FindAsync(versions, snapshot, templateVersionId, sheetTableIds, periodKey, ct).ConfigureAwait(false)).ToList();
        if (months.Count == 0)
        {
            return [];
        }

        var frozen = await oldNumbers.FrozenAsync(months, ct).ConfigureAwait(false);
        months.RemoveAll(frozen.Contains);
        if (months.Count == 0)
        {
            return [];
        }

        var many = year is null
            ? await Documents.Issues.SheetMonthState.FreshnessManyAsync(methodologies, documentId, months, here.Tables, ct).ConfigureAwait(false)
            : null;
        var behind = new List<int>();
        foreach (var month in months)
        {
            var state = many is null ? await year!.FreshnessAsync(month, here.Tables, ct).ConfigureAwait(false) : many.GetValueOrDefault(month);
            if (state is null || state.ApprovedSheets.Contains(sheet.Id))
            {
                continue;
            }

            var own = state.OfSheet(sheet.Id);
            if (own.NeverCalculated)
            {
                continue;
            }

            if (own.IsStale
                || (await SourcesBehindAsync(
                        methodologies, versions, scriptRuntime, snapshot, templateVersionId, sheet.Id, boundMethodologyIds,
                        (here.SourceMethodologies, here.SourceTables), state, sheetIsBehind: false, documentId, month, most: 1, ct)
                    .ConfigureAwait(false)).Count > 0)
            {
                behind.Add(month);
            }
        }

        return behind;
    }

    /// <summary>
    /// The sheets whose results the sheet reads, directly or through others, and which are out of date or never calculated: its number
    /// is made, or would be made, of an old one.
    /// </summary>
    /// <remarks>
    /// When the sheet itself is not behind, only the sheets that may be by what the month says are asked with their own inputs. When it
    /// is, its own inputs may be those of the source, so every source is asked.
    /// </remarks>
    private static async Task<List<SourceBehind>> SourcesBehindAsync(
        IMethodologyStore methodologies,
        ITemplateVersionStore versions,
        IScriptRuntimeStore? scriptRuntime,
        TemplateVersionSnapshot snapshot,
        int templateVersionId,
        int sheetDefId,
        IReadOnlyCollection<int> boundMethodologyIds,
        (IReadOnlyCollection<int> Methodologies, IReadOnlyCollection<int> Tables) sources,
        CalculationFreshness ofMonth,
        bool sheetIsBehind,
        long documentId,
        int periodKey,
        int most,
        CancellationToken ct)
    {
        var behind = new List<SourceBehind>();
        if (sources.Methodologies.Count == 0)
        {
            return behind;
        }

        // All sheets are asked in a fixed number of commands: a person approves and submits a sheet that reads fifty others, too.
        var asked = snapshot.Sheets
            .Where(s => s.Id != sheetDefId && !ofMonth.ApprovedSheets.Contains(s.Id)
                        && ofMonth.IncludedSheets?.Contains(s.Id) != false // Nobody can calculate a sheet the document doesn't have.
                        && (sheetIsBehind || ofMonth.IsBehind(s.Id)))
            .Select(s => (Sheet: s, Tables: s.Tables.Where(t => !t.IsDeleted).Select(t => t.Id).ToList()))
            .Where(s => s.Tables.Exists(sources.Tables.Contains))
            .ToList();
        if (asked.Count == 0 || scriptRuntime is null)
        {
            return behind;
        }

        var reads = await ScriptFreshnessScope.ReadsOfAsync(scriptRuntime, [.. sources.Methodologies.Union(boundMethodologyIds)], ct).ConfigureAwait(false);
        var formulas = new FormulaScope(versions, snapshot, templateVersionId);
        var inputs = new Dictionary<int, IReadOnlyCollection<int>?>();
        foreach (var (source, tables) in asked)
        {
            int[] read = [.. sources.Methodologies.Where(m => reads.Tables[m].Any(tables.Contains))];
            if (read.Length > 0)
            {
                var scope = new HashSet<int>(tables);
                ScriptFreshnessScope.Extend(reads, snapshot, scope, read);
                inputs[source.Id] = await formulas.CloseAsync(scope, ct).ConfigureAwait(false);
            }
        }

        var found = await Documents.Issues.SheetMonthState
            .FreshnessOfSheetsAsync(methodologies, ofMonth, documentId, periodKey, inputs, ct).ConfigureAwait(false);
        foreach (var (source, _) in asked)
        {
            if (found.TryGetValue(source.Id, out var ofSource) && (ofSource.IsStale || ofSource.NeverCalculated))
            {
                behind.Add(new SourceBehind(source, ofSource, inputs[source.Id]));
                if (behind.Count == most)
                {
                    break;
                }
            }
        }

        return behind;
    }

    /// <summary>
    /// F335: a comparison with another sheet stops the submission, and the number of that sheet is out of date. The refusal then names the sheet
    /// to recalculate, not a difference that the recalculation may remove. Nothing is read unless such a comparison failed.
    /// </summary>
    /// <param name="methodologies">Methodologies.</param>
    /// <param name="versions">Template versions.</param>
    /// <param name="scriptRuntime">Scripts.</param>
    /// <param name="access">Access decisions.</param>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="snapshot">Template version.</param>
    /// <param name="templateVersionId">Its id.</param>
    /// <param name="findings">What the comparisons found.</param>
    /// <param name="ownTables">Tables of the submitted sheet.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="names">Names of the periods.</param>
    /// <param name="ct">Cancellation.</param>
    internal static async Task<BusinessRuleException?> ComparedSheetBehindAsync(
        IMethodologyStore methodologies,
        ITemplateVersionStore versions,
        IScriptRuntimeStore? scriptRuntime,
        IAccessDecisionService access,
        AccessProfile profile,
        TemplateVersionSnapshot snapshot,
        int templateVersionId,
        IReadOnlyList<Validation.ValidationMessage> findings,
        IReadOnlyCollection<int> ownTables,
        long documentId,
        PeriodKey periodKey,
        PeriodNames? names,
        CancellationToken ct)
    {
        var read = findings.Where(f => f.Severity == Domain.Enums.ValidationSeverity.Error)
            .SelectMany(f => new[] { (Table: (int?)f.TableDefId, Column: f.ColumnCode), (Table: f.SourceTableDefId, Column: f.SourceColumnCode) })
            .Where(x => x.Table is { } id && !ownTables.Contains(id))
            .ToHashSet();
        if (read.Count == 0)
        {
            return null;
        }

        foreach (var sheet in snapshot.Sheets)
        {
            var tables = sheet.Tables.Where(t => !t.IsDeleted).ToList();
            if (!tables.Exists(t => t.Columns.Any(c => read.Contains((t.Id, c.Code)) && Templates.MethodologyResultReads.IsResult(t, c))))
            {
                continue;
            }

            int[] tableIds = [.. tables.Select(t => t.Id)];
            var bound = await methodologies.GetMethodologyIdsBoundToTablesAsync(tableIds, ct).ConfigureAwait(false) ?? [];
            var found = await FreshnessOfSheetAsync(
                methodologies, versions, scriptRuntime, snapshot, templateVersionId, tableIds, bound, documentId, periodKey.Value,
                mostSources: 1, ct).ConfigureAwait(false);
            if (found is { IsBehind: true })
            {
                return await StaleSourcesAsync(access, profile, found.Behind.Count == 0 ? sheet : null, documentId, periodKey, ct, names: names)
                    .ConfigureAwait(false);
            }
        }

        return null;
    }

    /// <summary>The refusal says what the person can do so that the next submission goes through; a sheet they may not see isn't named.</summary>
    /// <param name="access">Access decisions.</param>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="source">The one sheet whose calculation is enough; <c>null</c> - there is none.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="year">The caller asks several months in one request.</param>
    /// <param name="names">Names of the periods.</param>
    private static async Task<BusinessRuleException> StaleSourcesAsync(
        IAccessDecisionService access, AccessProfile profile, SheetDef? source, long documentId, PeriodKey periodKey, CancellationToken ct,
        Documents.Issues.SheetsOfYear? year = null, PeriodNames? names = null)
    {
        var month = await PeriodNames.TextAsync(names, [periodKey.Value], ct).ConfigureAwait(false);
        Dictionary<string, object?> details;
        if (source is not null
            && (await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false)).InPeriod(periodKey).CanReadSheet(source.Id)
            && await Documents.RecalculateDocumentHandler.MayRecalculateSheetAsync(access, profile, documentId, ct, year).ConfigureAwait(false))
        {
            details = new()
            {
                ["messageKey"] = StaleSourceSheetMessageKey,
                ["month"] = month,
                ["sheetCode"] = source.Code,
                ["sheetName"] = source.NameL10n,
            };
        }
        else
        {
            var mayCalculateAll = await Documents.RecalculateDocumentHandler
                .MayRecalculateWholeAsync(access, profile, documentId, periodKey, ct, year).ConfigureAwait(false);
            details = new() { ["messageKey"] = mayCalculateAll ? StaleSourcesMessageKey : StaleSourcesNoRightMessageKey, ["month"] = month };
        }

        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked, "The sheet cannot be submitted: it reads results of another sheet that are out of date.", details);
    }

    private static async Task<BusinessRuleException> StaleMonthsAsync(
        IAccessDecisionService access, AccessProfile profile, IDocumentStore? documents, IReadOnlyList<int> months, long documentId, CancellationToken ct,
        Documents.Issues.SheetsOfYear? year = null, PeriodNames? names = null)
    {
        const string message = "The sheet cannot be submitted: it reads numbers of other months that are out of date.";
        // Which month is behind is not told to a person whose role does not reach it.
        if (await Documents.NamedMonths.TextAsync(documentId, months, Documents.NamedMonths.For(access, profile, documents), ct, names)
                .ConfigureAwait(false)
            is not { } named)
        {
            return new BusinessRuleException(
                ErrorCodes.SubmitBlocked, message, new Dictionary<string, object?> { ["messageKey"] = StaleMonthsHiddenMessageKey });
        }

        var mayCalculateAll = true;
        foreach (var month in months)
        {
            mayCalculateAll = mayCalculateAll && await Documents.RecalculateDocumentHandler
                .MayRecalculateWholeAsync(access, profile, documentId, new(month), ct, year).ConfigureAwait(false);
        }

        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked,
            message,
            new Dictionary<string, object?>
            {
                ["messageKey"] = mayCalculateAll ? StaleMonthsMessageKey : StaleMonthsNoRightMessageKey,
                ["months"] = named,
            });
    }

    /// <summary>
    /// fx-submit-never-calculated: without a run nothing is "changed after it", so a month nobody calculated went through with empty
    /// numbers whenever no recalculation was queued by itself.
    /// </summary>
    private static async Task<BusinessRuleException> NeverCalculatedAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, int periodKey, CancellationToken ct,
        Documents.Issues.SheetsOfYear? year = null, PeriodNames? names = null)
    {
        var mayRecalculate = await Documents.RecalculateDocumentHandler
            .MayRecalculateSheetAsync(access, profile, documentId, ct, year).ConfigureAwait(false);
        var monthText = await PeriodNames.TextAsync(names, [periodKey], ct).ConfigureAwait(false);
        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked,
            "The sheet cannot be submitted: this month was never calculated.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = mayRecalculate ? NeverCalculatedMessageKey : NeverCalculatedNoRightMessageKey,
                ["month"] = monthText,
            });
    }

    /// <summary>
    /// Таблиці, за якими питаємо свіжість результатів методологій аркуша: самі таблиці аркуша, їхні міжтабличні читання за
    /// графом формул і таблиці, які читають скрипти методологій. <c>null</c> — перевірка по всьому документу.
    /// </summary>
    /// <remarks>
    /// ⚠ Замикання будується тим самим <see cref="Recalculation.RecalculationReadScope.Compute"/>, що звужує читання
    /// каскадного перерахунку, — другого графа тут немає. Граф версії порожній, а формули в замиканні Є — версія без
    /// наповненого графа: перевірка йде по всьому документу (<c>null</c>).
    /// </remarks>
    private static async Task<(IReadOnlyCollection<int>? Tables, (IReadOnlyCollection<int> Methodologies, IReadOnlyCollection<int> Tables) Sources)> FreshnessTablesAsync(
        ITemplateVersionStore versions,
        IScriptRuntimeStore? scriptRuntime,
        TemplateVersionSnapshot snapshot,
        int templateVersionId,
        IEnumerable<int> sheetTableIds,
        IReadOnlyCollection<int> boundMethodologyIds,
        CancellationToken ct)
    {
        var scope = new HashSet<int>(sheetTableIds);

        // ✎ MS (§13.1, §13.9): методологія-скрипт аркуша читає й ІНШІ таблиці і результати інших методологій.
        var sources = await ScriptFreshnessScope.ExtendAsync(scriptRuntime, snapshot, scope, boundMethodologyIds, ct).ConfigureAwait(false);

        return (await new FormulaScope(versions, snapshot, templateVersionId).CloseAsync(scope, ct).ConfigureAwait(false), sources);
    }

    /// <summary>Adds the tables the formulas of a set of tables read, step by step; the graph is read once for all sets.</summary>
    private sealed class FormulaScope(ITemplateVersionStore versions, TemplateVersionSnapshot snapshot, int templateVersionId)
    {
        private readonly Dictionary<int, int> tableByFormula = snapshot.Sheets
            .SelectMany(s => s.Tables)
            .Where(t => !t.IsDeleted)
            .SelectMany(t => t.Formulas.Where(f => !f.IsDeleted).Select(f => (FormulaId: f.Id, TableId: t.Id)))
            .ToDictionary(p => p.FormulaId, p => p.TableId);

        private IReadOnlyList<FormulaDependency>? dependencies;

        /// <summary>The closed set; <c>null</c> - not known, the whole document.</summary>
        public async Task<IReadOnlyCollection<int>?> CloseAsync(HashSet<int> scope, CancellationToken ct)
        {
            while (true)
            {
                var targets = tableByFormula.Where(p => scope.Contains(p.Value)).Select(p => p.Key).ToList();
                if (targets.Count == 0)
                {
                    break;
                }

                // Граф читається лише тоді, коли в замиканні взагалі є формули.
                dependencies ??= await versions.ListFormulaDependenciesAsync(templateVersionId, ct).ConfigureAwait(false) ?? [];
                if (dependencies.Count == 0)
                {
                    return null;
                }

                var reads = Recalculation.RecalculationReadScope.Compute(dependencies, targets, tableByFormula, targetsWithUnknownReads: []);
                if (reads.TableDefIds is null)
                {
                    return null;
                }

                var before = scope.Count;
                scope.UnionWith(reads.TableDefIds);
                if (scope.Count == before)
                {
                    break;
                }
            }

            return [.. scope.Order()];
        }
    }
}
