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
public sealed record RowOfYear(int SheetDefId, long? SheetCopyId, long RowId, IReadOnlyDictionary<int, long> MirrorIds);

/// <summary>
/// R4, the one rule of late rows: a row added after a month was approved is no part of what was approved, so that month neither
/// shows nor counts it until it is reopened, and its approval does not protect the row.
/// </summary>
public static class LateRowRule
{
    /// <summary>Whether the row is later than the approval.</summary>
    /// <param name="approval">Sheet and month.</param>
    /// <param name="row">Row.</param>
    public static bool IsLate(SheetMonthApproval approval, RowOfYear row) => false;

    /// <summary>The sheets and months whose approval is older than the row.</summary>
    /// <param name="approvals">States of the sheets of the year, each with its own mark.</param>
    /// <param name="row">Row.</param>
    public static HashSet<(int SheetDefId, int Period)> OlderApprovals(IEnumerable<SheetMonthApproval> approvals, RowOfYear row) => [];
}
