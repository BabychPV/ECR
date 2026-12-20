// src/Ecr.Application/Ports/IApprovalQueueStore.cs
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Reads for the "For approval" queue (FR-12.5): candidates are submitted sheets; whether the current user may approve
/// them is decided by the handler with the rule <c>EditRules.CanApprove</c> (the same as in approval).
/// </summary>
public interface IApprovalQueueStore
{
    /// <summary>
    /// Projects where approval is possible at all (not archived and not being archived), with the template code.
    /// The table is small: one query, no per-project calls.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<ApprovalQueueProject>> ListProjectsAsync(CancellationToken ct);

    /// <summary>All current approval routes with steps and step role codes — in one call.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<ApprovalQueueRoutes> ListActiveRoutesAsync(CancellationToken ct);

    /// <summary>
    /// Submitted sheets of projects <paramref name="projectIds"/> by submission age (oldest first), after
    /// <paramref name="after"/>, at most <paramref name="take"/>.
    /// </summary>
    /// <param name="projectIds">Projects whose documents the caller sees.</param>
    /// <param name="requireIncludedSheet">
    /// Аркуш має бути у складі документа (<c>IsIncluded</c>) — лише для читача з обмеженнями нижче проєкту
    /// (як <c>RequireSheetVisibleAsync</c>); без обмежень — не перевіряється, як і в затвердженні.
    /// </param>
    /// <param name="after">Cursor (exclusive); <c>null</c> = from the start.</param>
    /// <param name="take">Page size.</param>
    /// <param name="participatedDocumentIds">
    /// D-444 (AN-131): documents opened to the caller by a participant grant are candidates IN ADDITION to projects
    /// <paramref name="projectIds"/>; empty = projects only (the previous predicate).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<ApprovalQueueCandidate>> ListSubmittedAsync(
        IReadOnlyCollection<int> projectIds, bool requireIncludedSheet, ApprovalQueueCursor? after, int take,
        IReadOnlyCollection<long> participatedDocumentIds, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3a, AC-12): the same plus the caller's OWN documents in owner-mode projects where they see
    /// only their own (<paramref name="owned"/>) — in the same query. Legacy calls the overload without them.
    /// </summary>
    /// <param name="projectIds">«Повні» проєкти викликача.</param>
    /// <param name="requireIncludedSheet">Аркуш у складі документа (див. перевантаження без <paramref name="owned"/>).</param>
    /// <param name="after">Курсор (виключно); <c>null</c> — з початку.</param>
    /// <param name="take">Розмір порції.</param>
    /// <param name="participatedDocumentIds">Документи-надання (D-444).</param>
    /// <param name="owned">Проєкти «лише власні документи» і власник.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<ApprovalQueueCandidate>> ListSubmittedAsync(
        IReadOnlyCollection<int> projectIds, bool requireIncludedSheet, ApprovalQueueCursor? after, int take,
        IReadOnlyCollection<long> participatedDocumentIds, OwnedDocumentsScope owned, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3c, AC-17): handovers where <paramref name="userId"/> is the assignee (level ≥ <c>Write</c>; including expired
    /// or with an invalid delegator), in the page's documents: the queue does not offer a person their own work.
    /// </summary>
    /// <param name="userId">Користувач.</param>
    /// <param name="documentIds">Документи кандидатів.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<Security.ParticipationGrant>>> ListOwnWorkAsync(
        int userId, IReadOnlyCollection<long> documentIds, CancellationToken ct);

    /// <summary>
    /// ✎ B79 (Q13): які з поданих рядків стану сторінки черги мають позначку «перераховано після подання» — те саме
    /// правило, що <c>sheets[].recalculatedAfterSubmission</c> картки документа (запис журналу
    /// <c>SheetRecalc / RecalculatedAfterSubmission</c>, пізніший за останнє подання). ОДИН запит на сторінку.
    /// </summary>
    /// <param name="stateIds">State keys (<see cref="ApprovalQueueCandidate.StateId"/>) of the page rows.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Subset of <paramref name="stateIds"/> with the mark.</returns>
    public Task<IReadOnlySet<long>> ListRecalculatedAfterSubmissionAsync(
        IReadOnlyCollection<long> stateIds, CancellationToken ct);

    /// <summary>
    /// ✎ D-449 ("Returned for rework" in "My tasks"): sheets returned for rework — rejected by the approver
    /// (<c>Rejected</c>) or returned to work (<c>Draft</c>, last journal event is <c>Reopen</c>; a withdrawal by the author does not count),
    /// of documents where <paramref name="userId"/> is the owner or the sheet's last submitter (in projects
    /// <paramref name="ownedProjectIds"/>), or of documents <paramref name="participatedDocumentIds"/>; from the oldest
    /// return, after <paramref name="after"/>, at most <paramref name="take"/>.
    /// </summary>
    /// <remarks>
    /// Окремого порту немає навмисно: та сама пара «аркуш × період» з <c>wf.ApprovalState</c>, ті самі проєкти
    /// (<see cref="ListProjectsAsync"/> — архівний проєкт повторно не подається) і той самий keyset. Чия це задача й чи
    /// видно аркуш — вирішує обробник (<c>ListMyReturnedSheetsHandler</c>), сховище лише звужує кандидатів.
    /// </remarks>
    /// <param name="userId">Caller (owner = <c>Document.CreatedByUserId</c>, D-443: the owner can be transferred).</param>
    /// <param name="ownedProjectIds">Projects whose documents the caller sees by roles.</param>
    /// <param name="requireIncludedSheet">
    /// Аркуш має бути у складі документа (<c>IsIncluded</c>) — для читача з обмеженнями нижче проєкту, як у черзі.
    /// </param>
    /// <param name="after">Cursor (exclusive); <c>null</c> = from the start.</param>
    /// <param name="take">Page size.</param>
    /// <param name="participatedDocumentIds">Documents where the caller has an active participant grant.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ReturnedSheetCandidate>> ListReturnedAsync(
        int userId,
        IReadOnlyCollection<int> ownedProjectIds,
        bool requireIncludedSheet,
        ReturnedSheetsCursor? after,
        int take,
        IReadOnlyCollection<long> participatedDocumentIds,
        CancellationToken ct);

    /// <summary>
    /// ✎ B74 P3 (D-576): версія шаблону документа іншого (не основного) шаблону проєкту за період —
    /// <c>doc.fn_TemplateVersionOf</c>; черга бере знімок і маршрут цієї версії, а не версії основного шаблону.
    /// </summary>
    public Task<int?> TemplateVersionOfAsync(int projectId, int templateId, int periodKey, CancellationToken ct)
        => throw new NotSupportedException("Версія пари проєкт × шаблон (B74) не реалізована цим сховищем.");
}

/// <summary>Проєкт для черги.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="TemplateVersionId">Версія шаблону проєкту.</param>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="Status">Статус проєкту.</param>
/// <param name="IsArchiving">Іде архівація.</param>
/// <param name="MultiVersion">RPT-STABLE B2: частина періодів проєкту на іншій версії шаблону (шкала версій).</param>
/// <param name="PrimaryTemplateId">✎ B74 P3 (D-576): основний шаблон проєкту (шаблон <paramref name="TemplateVersionId"/>).</param>
public sealed record ApprovalQueueProject(
    int ProjectId, string ProjectCode, int TemplateVersionId, string TemplateCode, ProjectStatus Status, bool IsArchiving,
    bool MultiVersion = false, int? PrimaryTemplateId = null);

/// <summary>Current routes with steps and role codes.</summary>
/// <param name="Routes">Routes with steps.</param>
/// <param name="RoleCodes">Role code by its identifier (step roles).</param>
public sealed record ApprovalQueueRoutes(
    IReadOnlyList<ApprovalRoute> Routes, IReadOnlyDictionary<int, string> RoleCodes)
{
    /// <summary>✎ B155: шаблон версії — для маршрутів шаблону (лише версії, на які посилаються проєкти й документи).</summary>
    public IReadOnlyDictionary<int, int> VersionTemplates { get; init; } = new Dictionary<int, int>();

    /// <summary>✎ B155: built-in general role <c>Approver</c>; <c>null</c> = absent.</summary>
    public int? GeneralApproverRoleId { get; init; }
}

/// <summary>Подана пара «аркуш × період» документа.</summary>
/// <param name="StateId">Ключ стану (тай-брейк порядку).</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="DocumentKey">Бізнес-ключ документа.</param>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="SubmittedAt">Момент подання (UTC); порядок і курсор.</param>
/// <param name="SubmittedByUserId">Хто подав.</param>
/// <param name="SubmittedByDisplayName">Ім'я того, хто подав; <c>null</c> — користувача немає.</param>
/// <param name="CurrentStepId">Збережений крок маршруту.</param>
public sealed record ApprovalQueueCandidate(
    long StateId,
    long DocumentId,
    int ProjectId,
    string DocumentKey,
    int SheetDefId,
    int PeriodKey,
    DateTime SubmittedAt,
    int? SubmittedByUserId,
    string? SubmittedByDisplayName,
    int? CurrentStepId)
{
    /// <summary>Sheet copy (RS); <c>null</c> = original.</summary>
    public long? SheetCopyId { get; init; }

    /// <summary>✎ B74 P3 (D-576): шаблон документа (<c>Document.TemplateId</c>); <c>null</c> — основний шаблон проєкту.</summary>
    public int? DocumentTemplateId { get; init; }

    /// <summary>
    /// ✎ P-1129-ACCESS (3a): власник документа (<c>Document.CreatedByUserId</c>); <c>null</c> — невідомий (у режимі
    /// власника — закрито).
    /// </summary>
    public int? DocumentOwnerUserId { get; init; }

    /// <summary>✎ fx-live-leftovers-2 (AC-3): document name (<c>Document.NameL10n</c>); <c>null</c> = no name.</summary>
    public Ecr.Domain.ValueObjects.LocalizedText? DocumentNameL10n { get; init; }
}

/// <summary>✎ P-1129-ACCESS (3a): власні документи користувача в проєктах режиму власника (без ViewAll).</summary>
/// <param name="UserId">Власник (<c>Document.CreatedByUserId</c>).</param>
/// <param name="ProjectIds">Проєкти «лише власні документи».</param>
public sealed record OwnedDocumentsScope(int UserId, IReadOnlyCollection<int> ProjectIds);

/// <summary>Позиція в порядку черги: момент подання (тики UTC) і ключ стану.</summary>
/// <param name="SubmittedAtTicks">Тики моменту подання.</param>
/// <param name="StateId">Ключ стану.</param>
public sealed record ApprovalQueueCursor(long SubmittedAtTicks, long StateId);

/// <summary>Відхилена пара «аркуш × період» документа.</summary>
/// <param name="StateId">Ключ стану (тай-брейк порядку).</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="DocumentKey">Бізнес-ключ документа.</param>
/// <param name="DocumentNameL10n">Назва документа; <c>null</c> — не задана.</param>
/// <param name="OwnerUserId">Власник документа.</param>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="ReturnedAt">Коли повернуто (UTC); порядок і курсор.</param>
/// <param name="ReturnedByDisplayName">Хто повернув; <c>null</c> — користувача немає.</param>
/// <param name="Reason">Причина повернення.</param>
public sealed record ReturnedSheetCandidate(
    long StateId,
    long DocumentId,
    int ProjectId,
    string DocumentKey,
    LocalizedText? DocumentNameL10n,
    int OwnerUserId,
    int SheetDefId,
    int PeriodKey,
    DateTime ReturnedAt,
    string? ReturnedByDisplayName,
    string Reason)
{
    /// <summary>Останній подавач аркуша за період (<c>ApprovalState.SubmittedByUserId</c>; ставить лише подання).</summary>
    public int? SubmittedByUserId { get; init; }

    /// <summary>Хто повернув; <c>null</c> — невідомо.</summary>
    public int? ReturnedByUserId { get; init; }

    /// <summary>Kind of return.</summary>
    public ReturnKind Kind { get; init; } = ReturnKind.Rejected;

    /// <summary>Sheet copy (RS); <c>null</c> = original.</summary>
    public long? SheetCopyId { get; init; }

    /// <summary>✎ B74 P3 (D-576): шаблон документа (<c>Document.TemplateId</c>); <c>null</c> — основний шаблон проєкту.</summary>
    public int? DocumentTemplateId { get; init; }
}

/// <summary>✎ D-449: kind of return for rework.</summary>
public enum ReturnKind
{
    /// <summary>Rejection by the approver (<c>Rejected</c>).</summary>
    Rejected = 1,

    /// <summary>Повернення в роботу правом <c>Document.Reopen</c> (<c>Draft</c>, остання подія — <c>Reopen</c>).</summary>
    Reopened = 2,
}

/// <summary>Position in the block order: return moment (UTC ticks) and state key.</summary>
/// <param name="ReturnedAtTicks">Ticks of the return moment.</param>
/// <param name="StateId">State key.</param>
public sealed record ReturnedSheetsCursor(long ReturnedAtTicks, long StateId);
