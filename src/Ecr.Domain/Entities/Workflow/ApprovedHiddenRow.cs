// src/Ecr.Domain/Entities/Workflow/ApprovedHiddenRow.cs
namespace Ecr.Domain.Entities.Workflow;

/// <summary>
/// R4: a row of an approved month that was added to the year after the approval and is hidden in this month since the marks of old
/// approvals were set. Reopening the month shows it again and removes the record.
/// </summary>
/// <remarks>Written by SQL only (the script for old approvals), in the transaction that hides the row. New approvals write nothing here.</remarks>
public sealed class ApprovedHiddenRow
{
    private ApprovedHiddenRow() { }

    /// <summary>The approval the row is hidden for (<c>wf.ApprovalState</c>).</summary>
    public long ApprovalStateId { get; private set; }

    /// <summary>The row in <c>doc.TableRow</c>; its month is the month of the approval. No foreign key: the archive moves rows away.</summary>
    public long TableRowId { get; private set; }
}
