// src/Ecr.Application/Security/LateRowRule.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Security;

/// <summary>One sheet (or its copy) in one month: what the rule of late rows has to know about its approval.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="SheetCopyId">Sheet copy; <c>null</c> - the original.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="Status">Stored state of the sheet.</param>
/// <param name="Workflow">Mode of the template version of the month: without approval an old state means nothing.</param>
/// <param name="RowMark">The row mark of THIS approval; <c>null</c> - not known (approved before the mark was stored).</param>
public sealed record SheetMonthApproval(
    int SheetDefId, long? SheetCopyId, int PeriodKey, DocumentStatus Status, WorkflowMode Workflow, long? RowMark);

/// <summary>A row of a year table, or of a sheet copy.</summary>
/// <param name="SheetDefId">Sheet of the row.</param>
/// <param name="SheetCopyId">Sheet copy of the row; <c>null</c> - the original.</param>
/// <param name="RowId">Id of the row in the first month of the year; for a sheet copy - its own id.</param>
/// <param name="MirrorIds">Month to the id of the row's live mirror in that month.</param>
public sealed record RowOfYear(int SheetDefId, long? SheetCopyId, long RowId, IReadOnlyDictionary<int, long> MirrorIds)
{
    /// <summary>Whether the template defines the row (<c>TableRow.RowDefId</c>).</summary>
    public bool IsTemplateRow { get; init; }
}

/// <summary>
/// R4, the one rule of late rows: a row added after a month was approved is no part of what was approved, so that month neither
/// shows nor counts it until it is reopened, and its approval does not protect the row.
/// </summary>
public static class LateRowRule
{
    /// <summary>Whether the row is later than the approval.</summary>
    /// <param name="approval">Sheet and month.</param>
    /// <param name="row">Row.</param>
    /// <remarks>
    /// An unknown mark hides nothing: the month stays as it was before the marks. The first month of the year holds the row
    /// itself; another month has its mirror, and a mirror as old as the approval proves that the month was approved with the row
    /// even when the first month got the row again later. A row that gets back into the first month needs a new id for this.
    /// A row of the template belongs to every month, whatever its id. A row from a permit is a row like any other.
    /// </remarks>
    public static bool IsLate(SheetMonthApproval approval, RowOfYear row)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(row);

        return approval is { Status: DocumentStatus.Approved, Workflow: not WorkflowMode.None, RowMark: { } mark }
               && !row.IsTemplateRow
               && row.RowId > mark
               && !(row.MirrorIds.TryGetValue(approval.PeriodKey, out var mirror) && mirror <= mark);
    }

    /// <summary>The sheets and months whose approval is older than the row.</summary>
    /// <param name="approvals">States of the sheets of the year, each with its own mark.</param>
    /// <param name="row">Row.</param>
    /// <remarks>The own sheet by the row's own copy; another sheet only when every approved copy of it is older.</remarks>
    public static HashSet<(int SheetDefId, int Period)> OlderApprovals(IEnumerable<SheetMonthApproval> approvals, RowOfYear row)
        =>
        [
            .. approvals
                .Where(a => a is { Status: DocumentStatus.Approved, Workflow: not WorkflowMode.None })
                .Where(a => a.SheetDefId != row.SheetDefId || a.SheetCopyId == row.SheetCopyId)
                .GroupBy(a => (a.SheetDefId, a.PeriodKey))
                .Where(g => g.All(a => IsLate(a, row)))
                .Select(g => g.Key),
        ];
}
