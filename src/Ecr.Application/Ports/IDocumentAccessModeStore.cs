using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>✎ P-1129-ACCESS (batch 4): switching the project's document access mode. Everything — in the caller's transaction.</summary>
public interface IDocumentAccessModeStore
{
    /// <summary>
    /// Project under a lock of its row (<c>UPDLOCK, HOLDLOCK</c> — the same one document creation takes), tracked;
    /// <c>null</c> — none.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<Project?> FindForUpdateAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// What prevents enabling the owner mode: submitted sheets, submitted (not approved) assignments, active assignments from a non-owner.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="utcNow">Moment: assignments whose term has expired are not counted.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<AccessModeBusyItem>> ListBusyAsync(int projectId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ access-med AC-6: FULL counts of reasons by kind (<see cref="AccessModeBusyItem.Submitted"/> etc.) — the list of
    /// <see cref="ListBusyAsync"/> is truncated, counts in the refusal must not be truncated.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="utcNow">Moment.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Kind → count; <c>null</c> — the store cannot do it (counts then come from the list).</returns>
    public Task<IReadOnlyDictionary<string, int>?> CountBusyAsync(int projectId, DateTime utcNow, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<string, int>?>(null);
}

/// <summary>One reason for <c>409 accessModeBusy</c>.</summary>
/// <param name="Kind"><see cref="Submitted"/>, <see cref="Filled"/> or <see cref="Foreign"/>.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="DocumentKey">Document business key.</param>
/// <param name="SheetCode">Sheet; <c>null</c> — an assignment for the whole document.</param>
/// <param name="TableCode">Assignment table.</param>
/// <param name="PeriodKey">Period of the submitted sheet or assignment.</param>
/// <param name="MonthNumber">Assignment month.</param>
/// <param name="AssignmentId">Assignment; <c>null</c> — a submitted sheet.</param>
/// <param name="RecipientCount">How many assignees are in the assignment.</param>
public sealed record AccessModeBusyItem(
    string Kind,
    long DocumentId,
    string DocumentKey,
    string? SheetCode,
    string? TableCode,
    int? PeriodKey,
    byte? MonthNumber,
    long? AssignmentId,
    int RecipientCount)
{
    /// <summary>The sheet is submitted and not yet approved.</summary>
    public const string Submitted = "SubmittedSheet";

    /// <summary>The assignee sent it to the owner, the owner has not approved it yet.</summary>
    public const string Filled = "FilledAssignment";

    /// <summary>The assignment was issued by someone other than the document owner (B3): in owner mode it has no effect.</summary>
    public const string Foreign = "ForeignAssignment";
}
