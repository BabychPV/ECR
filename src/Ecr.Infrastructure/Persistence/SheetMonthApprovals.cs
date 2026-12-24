// src/Ecr.Infrastructure/Persistence/SheetMonthApprovals.cs
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>What <see cref="LateRowRule"/> has to know about the approvals of a document, in one command.</summary>
internal static class SheetMonthApprovals
{
    /// <summary>The approved original sheets of the months; a version without approval has none.</summary>
    /// <param name="db">Context. The caller holds the locks of the sheets when it writes by the answer.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefIds">Sheets.</param>
    /// <param name="periods">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<List<SheetMonthApproval>> OfOriginalsAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> sheetDefIds, IReadOnlyCollection<int> periods, CancellationToken ct)
        => db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(a => a.DocumentId == documentId && a.SheetCopyId == null && a.Status == DocumentStatus.Approved
                        && sheetDefIds.Contains(a.SheetDefId) && periods.Contains(a.PeriodKey))
            .Select(a => new SheetMonthApproval(
                a.SheetDefId, a.SheetCopyId, a.PeriodKey, a.Status, WorkflowMode.SubmitApprove, a.ApprovedRowMark))
            .ToListAsync(ct);
}
