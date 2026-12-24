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
    /// Whether the message says that the numbers of a sheet don't hold its inputs (out of date, or never calculated). A recalculation
    /// clears both, so a stored one is always replaced by what is true now.
    /// </summary>
    /// <param name="messageKey">Key of the message.</param>
    public static bool IsAboutFreshness(string? messageKey)
        => messageKey is StaleMethodologyMessageKey or NeverCalculatedMessageKey or NeverCalculatedNoRightMessageKey;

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
    /// живі таблиці аркуша.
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
        CancellationToken ct)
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
        var freshness = await Documents.Issues.SheetMonthState
            .FreshnessAsync(methodologies, documentId, periodKey, freshnessTables, ct)
            .ConfigureAwait(false);
        if (snapshot.Sheets.FirstOrDefault(s => s.Tables.Any(t => sheetTableIds.Contains(t.Id))) is { } sheet)
        {
            // Nobody can calculate an approved sheet: its numbers stay as they were approved.
            if (freshness.ApprovedSheets.Contains(sheet.Id))
            {
                return null;
            }

            var ofMonth = freshness;
            freshness = ofMonth.OfSheet(sheet.Id);
            if (freshness is { IsStale: false, NeverCalculated: false })
            {
                freshness = await OfSourcesAsync(
                    methodologies, versions, scriptRuntime, snapshot, templateVersionId, sheet.Id, sources, ofMonth, freshness,
                    documentId, periodKey, ct).ConfigureAwait(false);
            }
        }

        if (!freshness.IsStale)
        {
            return freshness.NeverCalculated
                ? await NeverCalculatedAsync(access, profile, documentId, ct).ConfigureAwait(false)
                : null;
        }

        // ⛔ S6 (ФВ-6.6): `inputsChangedAt` — час правки, яка могла лежати в прихованій таблиці замикання. Читач, що не бачить
        // бодай однієї таблиці замикання, отримує те саме блокування без цього часу (`null`).
        var readable = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var seesAllInputs = freshnessTables is null
            ? readable.HiddenTableIds().Count == 0
            : freshnessTables.All(readable.CanReadTable);

        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked,
            "Подання неможливе: результати методологій застаріли — "
            + "входи документа змінилися після прогону розрахунку.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = StaleMethodologyMessageKey,
                ["calculatedAt"] = freshness.CalculatedAt,
                ["inputsChangedAt"] = seesAllInputs ? freshness.InputsChangedAt : null,
            });
    }

    /// <summary>
    /// The sheet was calculated after every change, but it reads the results of another sheet that was not: its number is made of an old
    /// one. A sheet that is not behind by what the month says costs nothing; one that may be is asked with its own inputs.
    /// </summary>
    private static async Task<CalculationFreshness> OfSourcesAsync(
        IMethodologyStore methodologies,
        ITemplateVersionStore versions,
        IScriptRuntimeStore? scriptRuntime,
        TemplateVersionSnapshot snapshot,
        int templateVersionId,
        int sheetDefId,
        (IReadOnlyCollection<int> Methodologies, IReadOnlyCollection<int> Tables) sources,
        CalculationFreshness ofMonth,
        CalculationFreshness ofSheet,
        long documentId,
        int periodKey,
        CancellationToken ct)
    {
        foreach (var source in snapshot.Sheets.Where(s => s.Id != sheetDefId && ofMonth.IsBehind(s.Id)))
        {
            var tables = source.Tables.Where(t => !t.IsDeleted).Select(t => t.Id).ToList();
            if (!tables.Exists(sources.Tables.Contains))
            {
                continue;
            }

            var bound = await methodologies.GetMethodologyIdsBoundToTablesAsync(tables, ct).ConfigureAwait(false) ?? [];
            var (inputs, _) = await FreshnessTablesAsync(
                versions, scriptRuntime, snapshot, templateVersionId, tables, [.. bound.Intersect(sources.Methodologies)], ct).ConfigureAwait(false);
            var ofSource = (await Documents.Issues.SheetMonthState
                .FreshnessAsync(methodologies, documentId, periodKey, inputs, ct)
                .ConfigureAwait(false)).OfSheet(source.Id);
            if (ofSource.IsStale || ofSource.NeverCalculated)
            {
                return ofSheet with { InputsChangedAt = ofSource.InputsChangedAt ?? ofMonth.LastInputAt ?? ofMonth.RunStartedAt };
            }
        }

        return ofSheet;
    }

    /// <summary>
    /// fx-submit-never-calculated: without a run nothing is "changed after it", so a month nobody calculated went through with empty
    /// numbers whenever no recalculation was queued by itself.
    /// </summary>
    private static async Task<BusinessRuleException> NeverCalculatedAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, CancellationToken ct)
    {
        var mayRecalculate = await Documents.RecalculateDocumentHandler
            .MayRecalculateSheetAsync(access, profile, documentId, ct).ConfigureAwait(false);
        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked,
            "The sheet cannot be submitted: this month was never calculated.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = mayRecalculate ? NeverCalculatedMessageKey : NeverCalculatedNoRightMessageKey,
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

        var tableByFormula = snapshot.Sheets
            .SelectMany(s => s.Tables)
            .Where(t => !t.IsDeleted)
            .SelectMany(t => t.Formulas.Where(f => !f.IsDeleted).Select(f => (FormulaId: f.Id, TableId: t.Id)))
            .ToDictionary(p => p.FormulaId, p => p.TableId);

        IReadOnlyList<FormulaDependency>? dependencies = null;

        while (true)
        {
            var targets = tableByFormula
                .Where(p => scope.Contains(p.Value))
                .Select(p => p.Key)
                .ToList();
            if (targets.Count == 0)
            {
                break;
            }

            // Граф читається лише тоді, коли в замиканні взагалі є формули.
            dependencies ??= await versions
                .ListFormulaDependenciesAsync(templateVersionId, ct)
                .ConfigureAwait(false) ?? [];
            if (dependencies.Count == 0)
            {
                return (null, sources);
            }

            var reads = Recalculation.RecalculationReadScope.Compute(
                dependencies, targets, tableByFormula, targetsWithUnknownReads: []);
            if (reads.TableDefIds is null)
            {
                return (null, sources);
            }

            var before = scope.Count;
            scope.UnionWith(reads.TableDefIds);
            if (scope.Count == before)
            {
                break;
            }
        }

        return ([.. scope.Order()], sources);
    }
}
