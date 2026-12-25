// src/Ecr.Infrastructure/Jobs/RecalculationJob.BeforeApproval.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// F130: a run of the first month of a year replaces the run an approved number of the year is known from, so it hands on what that one knew.
/// </summary>
public sealed partial class RecalculationJob
{
    /// <summary>What the run of the month hands on (<see cref="NumbersBeforeApproval"/>); <c>null</c> - nothing.</summary>
    /// <param name="request">Payload.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="previous">Current run of the month before it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// One command, and only for the first month of a year whose numbers are kept once (<see cref="ComputedRoutingOfYearAsync"/>): nobody asks for it in
    /// another month. The caller asks only when the document has an approved month.
    /// </remarks>
    private async Task<NumbersBeforeApproval?> NumbersBeforeApprovalAsync(
        RecalculationRequest request, int period, SheetMoments.PreviousRun? previous, CancellationToken ct)
    {
        if (previous is null || monthRouter is not { Enabled: true })
        {
            return null;
        }

        var year = new PeriodKey(period).Year;
        if (await ComputedRoutingOfYearAsync(request.DocumentId, period, ct).ConfigureAwait(false) is not { } routing
            || await monthRouter.AnchorOfAsync(routing.ProjectId, year, ct).ConfigureAwait(false) is not { } anchor
            || anchor.Value != period)
        {
            return null;
        }

        var (from, to) = (year * 100, (year * 100) + 99);
        var approvals = await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db)
            .OriginalOnly()
            .Where(a => a.DocumentId == request.DocumentId && a.Status == Domain.Enums.DocumentStatus.Approved
                        && a.PeriodKey >= from && a.PeriodKey <= to && a.ApprovedAt != null)
            .GroupBy(a => a.SheetDefId)
            .Select(g => new { SheetDefId = g.Key, At = g.Min(a => a.ApprovedAt) })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var numbers = NumbersBeforeApproval.After(
            previous, approvals.Where(a => a.At is not null).ToDictionary(a => a.SheetDefId, a => a.At!.Value), SharedReadSheet.Margin);
        return numbers.IsEmpty ? null : numbers;
    }
}
