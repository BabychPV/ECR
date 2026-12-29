using Ecr.Application.Calculations;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Workflow;

/// <summary>
/// F335: which of the results that the rules and comparisons of a sheet read elsewhere (<see cref="Validation.ResultsReadElsewhere"/>) are out of date. A
/// result that was never calculated has no old number: the rule says that itself, and a comparison leaves an empty side out. Nor does an approved sheet
/// or a month that no recalculation may write: nothing the person could wait for.
/// </summary>
/// <remarks>
/// One question for all months when nothing is out of date. Otherwise a fixed number more, and one for each month or for each sheet, whichever are fewer:
/// it does not grow with the tables, nor with the months of one sheet.
/// </remarks>
internal static class ResultsBehindElsewhere
{
    /// <summary>A sheet with old numbers.</summary>
    /// <param name="Sheet">Sheet.</param>
    /// <param name="PeriodKey">Month.</param>
    /// <param name="ReadsOld">It reads old results of a further sheet, so its own recalculation is not enough.</param>
    /// <param name="OnlyWarns">Only checks of the kind "warning" read it.</param>
    internal sealed record Behind(SheetDef Sheet, int PeriodKey, bool ReadsOld, bool OnlyWarns);

    /// <summary>What a sheet is made of.</summary>
    /// <param name="Inputs">Tables its results depend on; <c>null</c> - the whole document.</param>
    /// <param name="Sources">Sheets whose results it reads, directly or not.</param>
    private sealed record Made(IReadOnlyCollection<int>? Inputs, IReadOnlyList<int> Sources);

    /// <summary>The sheets that are out of date.</summary>
    /// <param name="methodologies">Methodologies.</param>
    /// <param name="versions">Formulas of the version.</param>
    /// <param name="scriptRuntime">What scripts read; <c>null</c> - tests.</param>
    /// <param name="snapshot">Template version.</param>
    /// <param name="templateVersionId">Its id.</param>
    /// <param name="places">Sheets and months whose results are read.</param>
    /// <param name="oldNumbers">State of the months.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Checked month.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<Behind>> FindAsync(
        IMethodologyStore methodologies, ITemplateVersionStore versions, IScriptRuntimeStore? scriptRuntime, TemplateVersionSnapshot snapshot,
        int templateVersionId, IReadOnlyList<Validation.ResultsReadElsewhere.Place> places, OldNumbersRead oldNumbers, long documentId, int periodKey,
        CancellationToken ct)
    {
        if (places.Count == 0)
        {
            return [];
        }

        var states = await oldNumbers.WholeAsync([.. places.Select(p => p.PeriodKey)], ct).ConfigureAwait(false);
        var asked = places
            .Where(p => states.GetValueOrDefault(p.PeriodKey) is { MayHaveSheetBehind: true } state && MayCalculate(state, p.SheetDefId))
            .ToList();
        if (asked.Count == 0)
        {
            return [];
        }

        var frozen = await oldNumbers.FrozenAsync([.. asked.Select(p => p.PeriodKey).Where(m => m != periodKey).Distinct()], ct).ConfigureAwait(false);
        asked.RemoveAll(p => frozen.Contains(p.PeriodKey));
        var made = await MadeOfAsync(
            methodologies, versions, scriptRuntime, snapshot, templateVersionId, [.. asked.Select(p => p.SheetDefId).Distinct()], ct).ConfigureAwait(false);
        asked.RemoveAll(p => !made.ContainsKey(p.SheetDefId));
        if (asked.Count == 0)
        {
            return [];
        }

        var sheetsOfMonth = asked
            .SelectMany(p => made[p.SheetDefId].Sources.Append(p.SheetDefId), (p, sheet) => (p.PeriodKey, Sheet: sheet))
            .Distinct()
            .Where(x => MayCalculate(states[x.PeriodKey], x.Sheet))
            .ToLookup(x => x.PeriodKey, x => x.Sheet);
        var found = await FreshnessAsync(methodologies, documentId, states, sheetsOfMonth, made, ct).ConfigureAwait(false);
        var behind = new List<Behind>();
        foreach (var (sheetDefId, month, onlyWarns) in asked)
        {
            if (found.GetValueOrDefault((sheetDefId, month)) is not { NeverCalculated: false } own)
            {
                continue;
            }

            var readsOld = made[sheetDefId].Sources.Any(s => found.GetValueOrDefault((s, month)) is { } source && (source.IsStale || source.NeverCalculated));
            if (own.IsStale || readsOld)
            {
                behind.Add(new Behind(snapshot.Sheets.First(s => s.Id == sheetDefId), month, readsOld, onlyWarns));
            }
        }

        return behind;
    }

    /// <summary>Nobody can calculate an approved sheet, or one the document does not have.</summary>
    private static bool MayCalculate(CalculationFreshness state, int sheetDefId)
        => !state.ApprovedSheets.Contains(sheetDefId) && state.IncludedSheets?.Contains(sheetDefId) != false;

    /// <summary>What the sheets are made of, and the sheets whose results they read; one without a methodology is not here. A fixed number of commands.</summary>
    private static async Task<Dictionary<int, Made>> MadeOfAsync(
        IMethodologyStore methodologies, ITemplateVersionStore versions, IScriptRuntimeStore? scriptRuntime, TemplateVersionSnapshot snapshot,
        int templateVersionId, IReadOnlyCollection<int> sheetDefIds, CancellationToken ct)
    {
        var made = new Dictionary<int, Made>();
        if (sheetDefIds.Count == 0)
        {
            return made;
        }

        var tables = snapshot.Sheets.DistinctBy(s => s.Id).ToDictionary(s => s.Id, s => s.Tables.Where(t => !t.IsDeleted).Select(t => t.Id).ToHashSet());
        var bound = await methodologies
            .GetMethodologyIdsBoundToTablesAsync([.. sheetDefIds.SelectMany(s => tables[s]).Distinct().Order()], ct).ConfigureAwait(false) ?? [];
        if (bound.Count == 0)
        {
            return made;
        }

        var formulas = new SubmitBlockChecks.FormulaScope(versions, snapshot, templateVersionId);
        if (scriptRuntime is null)
        {
            foreach (var sheet in sheetDefIds)
            {
                made[sheet] = new Made(await formulas.CloseAsync([.. tables[sheet]], ct).ConfigureAwait(false), []);
            }

            return made;
        }

        var closure = await scriptRuntime.GetSourceClosureAsync(bound, ct).ConfigureAwait(false);
        var reads = await ScriptFreshnessScope.ReadsOfAsync(scriptRuntime, closure, ct).ConfigureAwait(false);
        var next = new Queue<int>(sheetDefIds);
        while (next.TryDequeue(out var sheet))
        {
            int[] own = [.. closure.Where(m => reads.Tables[m].Any(tables[sheet].Contains))];
            if (made.ContainsKey(sheet) || own.Length == 0)
            {
                continue;
            }

            var sources = SourcesOf(reads, own).SelectMany(m => reads.Tables[m]).ToHashSet();
            var scope = new HashSet<int>(tables[sheet]);
            ScriptFreshnessScope.Extend(reads, snapshot, scope, own);
            made[sheet] = new Made(
                await formulas.CloseAsync(scope, ct).ConfigureAwait(false),
                [.. tables.Where(s => s.Key != sheet && s.Value.Overlaps(sources)).Select(s => s.Key).Order()]);
            foreach (var source in made[sheet].Sources)
            {
                next.Enqueue(source);
            }
        }

        return made;
    }

    /// <summary>The methodologies whose results these read, directly or not.</summary>
    private static HashSet<int> SourcesOf(ScriptFreshnessScope.Reads reads, IReadOnlyCollection<int> own)
    {
        var found = new HashSet<int>();
        var next = new Queue<int>(own);
        while (next.TryDequeue(out var id))
        {
            foreach (var source in reads.Sources[id].Where(found.Add))
            {
                next.Enqueue(source);
            }
        }

        found.ExceptWith(own);
        return found;
    }

    /// <summary>Each sheet with its own inputs only: one command for a month with all its sheets, or for a sheet with all its months.</summary>
    private static async Task<Dictionary<(int SheetDefId, int PeriodKey), CalculationFreshness>> FreshnessAsync(
        IMethodologyStore methodologies, long documentId, IReadOnlyDictionary<int, CalculationFreshness> states, ILookup<int, int> sheetsOfMonth,
        Dictionary<int, Made> made, CancellationToken ct)
    {
        var found = new Dictionary<(int SheetDefId, int PeriodKey), CalculationFreshness>();
        var monthsOfSheet = sheetsOfMonth.SelectMany(m => m, (m, sheet) => (Sheet: sheet, Month: m.Key))
            .Where(x => made.ContainsKey(x.Sheet)).ToLookup(x => x.Sheet, x => x.Month);
        if (sheetsOfMonth.Count <= monthsOfSheet.Count)
        {
            foreach (var month in sheetsOfMonth)
            {
                var inputs = month.Where(made.ContainsKey).ToDictionary(s => s, s => made[s].Inputs);
                foreach (var (sheet, state) in await SheetMonthState
                             .FreshnessOfSheetsAsync(methodologies, states[month.Key], documentId, month.Key, inputs, ct).ConfigureAwait(false))
                {
                    found[(sheet, month.Key)] = state;
                }
            }

            return found;
        }

        foreach (var sheet in monthsOfSheet)
        {
            foreach (var (month, state) in await SheetMonthState
                         .FreshnessManyAsync(methodologies, documentId, [.. sheet], made[sheet.Key].Inputs, ct).ConfigureAwait(false))
            {
                found[(sheet.Key, month)] = state.OfSheet(sheet.Key);
            }
        }

        return found;
    }
}
