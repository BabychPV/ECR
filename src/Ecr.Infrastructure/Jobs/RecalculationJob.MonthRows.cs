// src/Ecr.Infrastructure/Jobs/RecalculationJob.MonthRows.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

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
    /// <summary>Those of the fully approved months that keep rows of a month that is not approved.</summary>
    /// <param name="request">Request of the run.</param>
    /// <param name="approved">Months with every sheet approved.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>First months of their years.</returns>
    /// <remarks>One reading of approvals a year, and only when a first month is approved and the version has such a table.</remarks>
    private async Task<List<int>> AnchorsWithOpenRowsAsync(
        RecalculationRequest request, IReadOnlyCollection<int> approved, CancellationToken ct)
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
                .Where(t => RowMonths.Has(t) && monthRouter.AppliesToTable(t))
                .ToList();
            if (tables.Count == 0)
            {
                continue;
            }

            var year = await monthRouter.YearPeriodKeysAsync(routing.ProjectId, ofYear.Key, ct).ConfigureAwait(false);
            var tableIds = tables.Select(t => t.Id).ToList();
            var present = await db.TableInstances.AsNoTracking()
                .Where(i => i.DocumentId == request.DocumentId && i.PeriodKeyValue == anchor.Value && i.SheetCopyId == null
                            && tableIds.Contains(i.TableDefId))
                .Select(i => i.TableDefId)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var sheetIds = tables.Where(t => present.Contains(t.Id)).Select(t => t.SheetDefId).Distinct().ToList();
            var states = await db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db)
                .Where(a => a.DocumentId == request.DocumentId && a.SheetCopyId == null && a.Status == DocumentStatus.Approved
                            && sheetIds.Contains(a.SheetDefId) && year.Contains(a.PeriodKey))
                .Select(a => new { a.SheetDefId, a.PeriodKey })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var closed = states.Select(a => (a.SheetDefId, a.PeriodKey)).ToHashSet();
            if (tables.Exists(t => present.Contains(t.Id) && t.Rows.Any(r => !r.IsDeleted
                    && RowMonths.Of(snapshot, t.Id, r.RowKeyValue) is { } month
                    && year.FirstOrDefault(p => p % 100 == month) is var period and not 0
                    && !closed.Contains((t.SheetDefId, period)))))
            {
                open.Add(anchor.Value);
            }
        }

        return open;
    }
}
