using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Recalculation;

public sealed partial class RecalculationService
{
    /// <inheritdoc />
    /// <remarks>
    /// The numbers are worked out and not written: that needs the locks of every month, and the submission holds its own. A template without
    /// a layout of the year costs nothing here.
    /// </remarks>
    public async Task<OldYearNumbers?> FindOldYearNumbersAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, int templateVersionId, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true } router || !router.RoutesComputedVersion(templateVersionId))
        {
            return null;
        }

        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        var ofMonth = snapshot.Sheets
            .Where(s => s.Id == sheetDefId)
            .SelectMany(s => s.Tables)
            .Where(t => !t.IsDeleted && router.AppliesToTable(t))
            .SelectMany(t => t.Columns
                .Where(c => !c.IsDeleted && c.IsMonthColumn && c.MonthNumber == periodKey.Sequence)
                .Select(c => (TableDefId: t.Id, ColumnDefId: c.Id, MonthNumber: (int?)c.MonthNumber)))
            .ToList();
        if (ofMonth.Count == 0
            || await router.GetDocumentAsync(documentId, periodKey, ct).ConfigureAwait(false) is not { } routed
            || await router.AnchorOfAsync(routed.ProjectId, periodKey.Year, ct).ConfigureAwait(false) is not { } first
            || first == periodKey)
        {
            return null;
        }

        var dependencies = await versions.ListFormulaDependenciesAsync(templateVersionId, ct).ConfigureAwait(false);
        var sources = CrossPeriodReaders.ReadsRoutedInput(dependencies, ofMonth)
            .Select(c => new CrossPeriodSource(periodKey.Sequence, c.TableDefId, c.ColumnDefId, OwnerInput: true))
            .ToList();
        if (sources.Count == 0)
        {
            return null;
        }

        var instances = await rowStore.GetTableInstancesAsync(documentId, first, ct).ConfigureAwait(false);
        foreach (var (representative, _) in ScopeRepresentatives(instances, ScopeFilter.Of(null)))
        {
            var pending = await ComputeAsync(
                    representative, dirty: null, ct, knownInstances: instances, crossPeriodSources: sources, writeSubmitted: true)
                .ConfigureAwait(false);
            if (pending is not null && SheetsWithNumbersOfYear(pending).Count > 0)
            {
                return new OldYearNumbers(first, sources);
            }
        }

        return null;
    }

    /// <summary>
    /// The other months of the submitted sheet, when the pass writes a number of the year into it; empty - it does not. Their inputs are in
    /// that number, so they have to be locked before it is worked out.
    /// </summary>
    private List<SheetPeriod> OtherMonthsToHold(PendingFormulaWrite pending)
        => pending is { HeldSheet: { } held, OpenAnchorYear: { } year } && SheetsWithNumbersOfYear(pending).Contains(held)
            ? MonthsOf(held.SheetDefId, year.Where(m => m != pending.PeriodKey.Value))
            : [];

    private HashSet<(int SheetDefId, long? CopyId)> SheetsWithNumbersOfYear(PendingFormulaWrite pending)
        => AnnualTargetSheets(
            pending.ByInstance,
            pending.Instances.Where(i => pending.Tables.ContainsKey(i.TableDefId))
                .ToDictionary(i => i.TableInstanceId, i => (pending.Tables[i.TableDefId].SheetDefId, i.SheetCopyId)),
            pending.Instances, pending.Tables, pending.ErrorDelta.Cells());
}
