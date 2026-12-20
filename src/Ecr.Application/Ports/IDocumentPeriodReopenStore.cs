using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Store of exceptions "a closed month is opened for one document" (<c>doc.DocumentPeriodReopen</c>,
/// acceptance 08.11 (i)).
/// </summary>
public interface IDocumentPeriodReopenStore
{
    /// <summary>
    /// Document and month facts for the decision: project, its state and time zone, effective period state WITHOUT the exception.
    /// <c>null</c> — there is no document.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="utcNow">Moment for the effective state.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<DocumentPeriodFacts?> GetFactsAsync(long documentId, int periodKey, DateTime utcNow, CancellationToken ct);

    /// <summary>Document's unclosed exception for a month (tracked); <c>null</c> — none.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>⚠ May already be expired but not yet marked closed: the decision is <see cref="DocumentPeriodReopen.IsActiveAt"/>.</remarks>
    public Task<DocumentPeriodReopen?> FindOpenAsync(long documentId, int periodKey, CancellationToken ct);

    /// <summary>Active exception with the name of whoever opened it; <c>null</c> — none.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="utcNow">Moment.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<DocumentPeriodReopenView?> FindActiveViewAsync(
        long documentId, int periodKey, DateTime utcNow, CancellationToken ct);

    /// <summary>Adds a new exception to the unit of work.</summary>
    /// <param name="exception">Exception.</param>
    public void Add(DocumentPeriodReopen exception);

    /// <summary>
    /// Active exceptions of all project documents (the Periods tab, acceptance i4) — WITHOUT a visibility filter: it is applied by the
    /// handler.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="utcNow">Moment: expired but not yet marked closed ones are not returned.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ProjectDocumentReopenItem>> ListActiveForProjectAsync(
        int projectId, DateTime utcNow, CancellationToken ct);
}

/// <summary>Active exception of a project document — a row of the Periods tab (acceptance i4).</summary>
/// <param name="Id">Exception identifier.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="DocumentName">Document number (<c>BusinessKey</c>).</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="OpenUntil">Until which moment (UTC) the document is open.</param>
/// <param name="Reason">Reason for opening.</param>
/// <param name="OpenedByName">Name of whoever opened it; <c>null</c> — unknown.</param>
public sealed record ProjectDocumentReopenItem(
    int Id,
    long DocumentId,
    string DocumentName,
    int PeriodKey,
    DateTime OpenUntil,
    string Reason,
    string? OpenedByName);

/// <summary>Document and month facts for opening an exception.</summary>
/// <param name="ProjectId">Document project.</param>
/// <param name="ProjectCode">Project code — for the "archived" refusal.</param>
/// <param name="ProjectStatus">Project state.</param>
/// <param name="TemplateVersionId">Project template version — for the log.</param>
/// <param name="TimeZoneId">Site time zone (IANA).</param>
/// <param name="BusinessKey">Document number — for the log.</param>
/// <param name="PeriodState">Effective month state WITHOUT the exception; <c>null</c> — the month is not in the project calendar.</param>
/// <param name="IsArchiving">B69 (G3): the project is being archived — the exception is not opened, as in an archived one.</param>
public sealed record DocumentPeriodFacts(
    int ProjectId,
    string ProjectCode,
    ProjectStatus ProjectStatus,
    int TemplateVersionId,
    string TimeZoneId,
    string BusinessKey,
    PeriodState? PeriodState,
    bool IsArchiving = false)
{
    /// <summary>
    /// ✎ project-window (stage 2, §5.2 item 7): end of the project window (exclusive) — the exception is not opened beyond it;
    /// <c>null</c> — no boundary (direct constructions in tests).
    /// </summary>
    public DateTime? WindowEndsAtUtc { get; init; }
}

/// <summary>Active document exception for a month.</summary>
/// <param name="Id">Exception identifier.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="OpenUntil">Until which moment (UTC) the document is open.</param>
/// <param name="Reason">Reason for opening.</param>
/// <param name="OpenedByUserId">Who opened it.</param>
/// <param name="OpenedByName">Name of whoever opened it; <c>null</c> — unknown.</param>
/// <param name="OpenedAt">When it was opened (UTC).</param>
public sealed record DocumentPeriodReopenView(
    int Id,
    int PeriodKey,
    DateTime OpenUntil,
    string Reason,
    int OpenedByUserId,
    string? OpenedByName,
    DateTime OpenedAt);
