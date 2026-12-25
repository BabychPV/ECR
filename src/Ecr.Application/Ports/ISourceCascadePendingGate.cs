// src/Ecr.Application/Ports/ISourceCascadePendingGate.cs
namespace Ecr.Application.Ports;

/// <summary>
/// F5 (рішення людини «Заборонити, поки йде перерахунок»): чи чекає документ-споживач × період у каскаді від правки
/// документа-джерела (HSE400, B179/<c>D-566</c>) — задача залежних (<c>doc{id}-y{рік}-dependents</c> чи поперіодна
/// <c>doc{id}-p{період}-dependents</c>) у черзі, відкладена чи виконується, і період ще є в її плані.
/// </summary>
/// <remarks>
/// ⛔ Подання й затвердження такого місяця відмовляють: затверджений аркуш каскад не переписує, і затвердження до
/// перерахунку закріпило б застарілі числа. Без живої задачі каскаду документа — <c>false</c> одним індексованим запитом.
/// </remarks>
public interface ISourceCascadePendingGate
{
    /// <summary>Чи період <paramref name="periodKey"/> документа ще має порахувати каскад від зміни джерела.</summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKey">Період аркуша, що подають чи затверджують.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> IsPendingAsync(long documentId, int periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ b11 (огляд координатора 24.11): ЧОМУ період чекає — каскад від зміни джерела чи власна жива задача перерахунку
    /// або формул самого документа (огляд b11-2 (A)); від причини залежить текст відмови. <see cref="CascadePendingReason.None"/>
    /// — не чекає (те саме, що <see cref="IsPendingAsync"/> = <c>false</c>).
    /// </summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKey">Період аркуша, що подають чи затверджують.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<CascadePendingReason> GetPendingReasonAsync(long documentId, int periodKey, CancellationToken ct);

    /// <summary>
    /// The stored recalculation that cannot be read, behind <see cref="CascadePendingReason.NotQueued"/> and
    /// <see cref="CascadePendingReason.NotQueuedOverdue"/>: how long it waits and how long it still holds the month. Asked right
    /// after <see cref="GetPendingReasonAsync"/> for the same month it costs no command.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The waiting recalculation; <c>null</c> - none waits.</returns>
    public Task<WaitingRecalculation?> GetWaitingAsync(long documentId, int periodKey, CancellationToken ct)
        => Task.FromResult<WaitingRecalculation?>(null);

    /// <summary>
    /// integ-recalc-self-heal: which published methodology holds the month and how its recalculation is doing, for the text of the
    /// refusal. Asked only after <see cref="CascadePendingReason.PublishedMethodology"/>.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The publish; <c>null</c> - no publish holds the month any more.</returns>
    public Task<PublishHold?> GetPublishHoldAsync(long documentId, int periodKey, CancellationToken ct)
        => Task.FromResult<PublishHold?>(null);

    /// <summary>
    /// The month waits for a recalculation that could not be queued (after a version migration or an approval of a source sheet), so
    /// nothing runs now: the refusal says so instead of "is being recalculated". Asked only after
    /// <see cref="CascadePendingReason.OwnRecalculation"/> or <see cref="CascadePendingReason.SourceCascade"/>.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The failed attempts and the next one; <c>null</c> - a job is waiting or running, or the first attempt is still ahead.</returns>
    public Task<QueueHold?> GetQueueHoldAsync(long documentId, int periodKey, CancellationToken ct)
        => Task.FromResult<QueueHold?>(null);

    /// <summary>
    /// The job of many documents that holds the month before the document has a job of its own (the recalculation of the whole project, or the
    /// one after a change of a registry), for the text of the refusal. Asked only after <see cref="CascadePendingReason.OwnRecalculation"/>.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The job; <c>null</c> - the document has a job of its own (the page shows it), or nothing holds the month any more.</returns>
    public Task<SharedJobHold?> GetSharedJobAsync(long documentId, int periodKey, CancellationToken ct)
        => Task.FromResult<SharedJobHold?>(null);

    /// <summary>
    /// The numbers of this month were calculated from source data that has changed since, and nothing is queued that would calculate
    /// them again (the queueing or the job failed, "recalculate dependents" is off). Asked only when nothing is pending.
    /// </summary>
    /// <param name="documentId">Consumer document.</param>
    /// <param name="periodKey">Period of the sheet being submitted.</param>
    /// <param name="sheetDefId">
    /// The sheet being submitted: its own last recalculation counts, so recalculating it is enough. <c>null</c> - any sheet of the
    /// month that is not approved.
    /// </param>
    /// <param name="sheetCopyId">The copy of the sheet being submitted; <c>null</c> - the original.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the month must be recalculated before it can be submitted.</returns>
    public Task<bool> SourceDataChangedAsync(long documentId, int periodKey, int? sheetDefId, long? sheetCopyId, CancellationToken ct)
        => Task.FromResult(false);
}

/// <summary>A stored recalculation of documents of the project (<see cref="IRecalcOutbox"/>) that cannot be read: nobody knows which documents.</summary>
/// <param name="IntentId">The record, as the nightly check and the service log name it.</param>
/// <param name="WaitingMinutes">Whole minutes since it was stored.</param>
/// <param name="HeldMinutes">Submit and approve wait at most this many minutes more; 0 - they do not wait any longer.</param>
public sealed record WaitingRecalculation(long IntentId, int WaitingMinutes, int HeldMinutes);

/// <summary>A published methodology whose recalculation of a document is not queued yet.</summary>
/// <param name="IntentId">Stored recalculation, as the service log names it.</param>
/// <param name="Methodology">Name of the methodology in the language of the reader.</param>
/// <param name="FailedAttempts">How many attempts to queue it failed; 0 - it only waits for its turn.</param>
/// <param name="NextAttemptAt">When the system tries again (UTC).</param>
/// <param name="RetryInMinutes">The same from now, rounded up, at least 1.</param>
/// <param name="PeriodKeys">Months still to be recalculated; empty - the publish is not divided into documents yet.</param>
/// <param name="SourceDocument">The source document it waits for («project / key»); <c>null</c> - the document itself.</param>
/// <param name="SourceDocumentId">Its id: whether the reader may open it, and so see its name, is for the caller to decide.</param>
public sealed record PublishHold(
    long IntentId, string Methodology, int FailedAttempts, DateTime NextAttemptAt, int RetryInMinutes,
    IReadOnlyList<int> PeriodKeys, string? SourceDocument, long? SourceDocumentId = null);

/// <summary>A job of many documents that waits or runs.</summary>
/// <param name="OfRegistry">After a change of a registry; otherwise the recalculation of the whole project.</param>
/// <param name="Percent">How far it is; 0 - it waits.</param>
/// <param name="Ahead">Jobs before it in its queue; at most 1000 are counted.</param>
/// <param name="Minutes">How long ago it was asked for.</param>
public sealed record SharedJobHold(bool OfRegistry, int Percent, int Ahead, int Minutes);

/// <summary>A recalculation of a document that could not be queued yet.</summary>
/// <param name="IntentId">Stored recalculation, as the service log names it.</param>
/// <param name="FailedAttempts">How many attempts to queue it failed; at least 1.</param>
/// <param name="NextAttemptAt">When the system tries again (UTC).</param>
/// <param name="RetryInMinutes">The same from now, rounded up, at least 1.</param>
/// <param name="OpenedMonths">
/// Months that were opened and wait for their first calculation: when the document has been recalculated as a whole in each of them, nothing holds
/// it any more. <c>null</c> - another change.
/// </param>
public sealed record QueueHold(
    long IntentId, int FailedAttempts, DateTime NextAttemptAt, int RetryInMinutes, IReadOnlyList<int>? OpenedMonths = null);

/// <summary>Причина, з якої ворота F5 тримають період (<see cref="ISourceCascadePendingGate.GetPendingReasonAsync"/>).</summary>
public enum CascadePendingReason
{
    /// <summary>Не чекає.</summary>
    None = 0,

    /// <summary>Каскад від зміни документа-джерела: каскад залежних цього документа чи ланка джерела (<c>D-567</c>).</summary>
    SourceCascade = 1,

    /// <summary>Власна жива задача перерахунку чи формул самого документа (натискання, <c>-auto</c>, формули, SHEETNAME…).</summary>
    OwnRecalculation = 2,

    /// <summary>
    /// A stored recalculation of documents of the project cannot be read, so it may concern this one. It holds for a limited time: it never
    /// becomes a job by itself. One that can be read holds as the job it turns into (<see cref="OwnRecalculation"/>,
    /// <see cref="SourceCascade"/>), without a limit.
    /// </summary>
    NotQueued = 3,

    /// <summary>
    /// The same, but it waits longer than the limit. It holds NOTHING (<see cref="ISourceCascadePendingGate.IsPendingAsync"/> is
    /// <c>false</c>): one broken record must not stop a project for good. "Validate" warns about it.
    /// </summary>
    NotQueuedOverdue = 4,

    /// <summary>
    /// integ-recalc-self-heal: a methodology was published and its recalculation of the document, or of a source document, is not
    /// queued yet (<see cref="ISourceCascadePendingGate.GetPublishHoldAsync"/>).
    /// </summary>
    PublishedMethodology = 5,

    /// <summary>A person asked for the newest values of the sources, and they are not in the document yet (<see cref="ISourceRefreshJob"/>).</summary>
    SourceRefresh = 6,
}
