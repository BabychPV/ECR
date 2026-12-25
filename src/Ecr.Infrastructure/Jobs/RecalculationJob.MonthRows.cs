// src/Ecr.Infrastructure/Jobs/RecalculationJob.MonthRows.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-month-rows-two-numbers: a year table with its months in rows is kept and calculated in the first month of the year. That month may be
/// approved with all its sheets while the rows of later months are open: it is then not a month with nothing to calculate.
/// </summary>
/// <remarks>
/// What is approved stays: the formula pass leaves the rows of approved months (<c>RowMonthLocks</c>) and the sheets of the approved month,
/// and the results of the methodologies on approved sheets are carried over.
/// </remarks>
public sealed partial class RecalculationJob
{
    /// <summary>Those of the fully approved months that keep rows of a month that is not approved, or numbers of a year that is not.</summary>
    /// <param name="request">Request of the run.</param>
    /// <param name="approved">Months with every sheet approved.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>First months of their years.</returns>
    /// <remarks>Read once a year (<see cref="RowMonthAnchors"/>, the rule of the trigger too), and only when a first month is approved and the version has such a table.</remarks>
    private async Task<List<int>> AnchorsWithOpenRowsAsync(
        RecalculationRequest request, HashSet<int> approved, CancellationToken ct)
    {
        var open = new List<int>();
        if (approved.Count == 0 || monthRouter is null || metadataCache is null || request.DocumentId <= 0)
        {
            return open;
        }

        foreach (var ofYear in approved.GroupBy(p => new PeriodKey(p).Year))
        {
            if (await ComputedRoutingOfYearAsync(request.DocumentId, ofYear.Min(), ct).ConfigureAwait(false) is not { } routing
                || await monthRouter.AnchorOfAsync(routing.ProjectId, ofYear.Key, ct).ConfigureAwait(false) is not { } anchor
                || !ofYear.Contains(anchor.Value))
            {
                continue;
            }

            var snapshot = await metadataCache.GetAsync(routing.TemplateVersionId, ct).ConfigureAwait(false);
            var tables = snapshot.Sheets
                .Where(s => request.SheetDefId is null || s.Id == request.SheetDefId)
                .SelectMany(s => s.Tables)
                .Where(monthRouter.AppliesToTable)
                .ToList();
            if (!tables.Any(RowMonths.Has) && !NumbersOfYear.AnyIn(snapshot, tables))
            {
                continue;
            }

            open.AddRange((await new RowMonthAnchors(db, monthRouter)
                    .WithOpenRowsAsync([new CalculationTarget(request.DocumentId, anchor)], request.SheetDefId, ct)
                    .ConfigureAwait(false))
                .Select(t => t.PeriodKey.Value));
        }

        return open;
    }
}
