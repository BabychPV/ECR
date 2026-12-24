// src/Ecr.Domain/Entities/Workflow/ApprovedLateColumn.cs
namespace Ecr.Domain.Entities.Workflow;

/// <summary>
/// A common column (one value for the row, not one per month) that a template version added after a month had been approved: the
/// approval does not cover it. The month neither shows nor counts the column, and does not protect it from an edit of an open month.
/// </summary>
/// <remarks>
/// Written by SQL only: the move of a document to the new version adds the pairs in its own transaction and carries the older ones to
/// the ids of the new version; the return of the month to work removes them. An approval given later writes nothing here, it covers
/// every column the sheet has. The sheet of the approval may be another one than that of the column: a sheet whose formulas read it.
/// </remarks>
public sealed class ApprovedLateColumn
{
    private ApprovedLateColumn() { }

    /// <summary>The approval that is older than the column (<c>wf.ApprovalState</c>).</summary>
    public long ApprovalStateId { get; private set; }

    /// <summary>The column in <c>cfg.ColumnDef</c>, of the version the month is on. No foreign key: a discarded version deletes columns.</summary>
    public int ColumnDefId { get; private set; }
}
