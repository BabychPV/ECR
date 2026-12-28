using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window (stage 7, §10.1–10.2): facts about a year's readiness for the archive and about waiving sheets from waiting
/// (<c>doc.SheetPeriodWaiver</c>).
/// </summary>
/// <remarks>
/// ⛔ «Очікуваний аркуш» — те саме правило, що в зведенні кампанії (<c>CampaignSummaryStore</c>): рядок складу
/// (<c>IsIncluded</c>), аркуш є у версії періоду (<c>PeriodSheetScope</c>), стан — свій рядок <c>wf.ApprovalState</c>
/// (копія — окремий аркуш); аркуш версії без подання й затвердження (<c>WorkflowMode = None</c>) — фінальний. Одне SQL-правило
/// на обидва читання (<c>SheetExpectation</c>), тож зведення й готовність не розходяться.
/// </remarks>
public interface IArchiveReadinessStore
{
    /// <summary>
    /// Project readiness facts in ONE query: sheets×periods not yet approved (with the "waived from waiting" mark),
    /// active "month opened for document" exceptions, recalculations of the project's documents queued or running, syncs
    /// of the project's streams queued or running.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="utcNow">Момент (для винятків документів).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<ArchiveReadinessData> ReadAsync(int projectId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Стани аркушів одного документа проєкту за всі періоди проєкту — для перевірки «зняти можна лише не поданий».
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<SheetPeriodStatus>> DocumentSheetStatesAsync(int projectId, long documentId, CancellationToken ct);

    /// <summary>Документ (і рядок складу) для зняття з очікування; <c>null</c> — документа немає.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="documentSheetId">Рядок складу; <c>null</c> — увесь документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<SheetWaiverTarget?> FindTargetAsync(long documentId, long? documentSheetId, CancellationToken ct);

    /// <summary>Діючі зняття з очікування документів проєкту — з номером документа, аркушем і автором.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<SheetPeriodWaiverView>> ListActiveWaiversAsync(int projectId, CancellationToken ct);

    /// <summary>Зняття з очікування (відстежуване); <c>null</c> — немає.</summary>
    /// <param name="waiverId">Ідентифікатор.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<SheetPeriodWaiver?> FindWaiverAsync(int waiverId, CancellationToken ct);

    /// <summary>Чи є вже діюче зняття на ту саму ціль (документ, рядок складу, період).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="documentSheetId">Рядок складу; <c>null</c> — увесь документ.</param>
    /// <param name="periodKey">Період; <c>null</c> — увесь рік.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> ActiveWaiverExistsAsync(long documentId, long? documentSheetId, int? periodKey, CancellationToken ct);

    /// <summary>Додає зняття до одиниці роботи.</summary>
    /// <param name="waiver">Зняття.</param>
    public void Add(SheetPeriodWaiver waiver);

    /// <summary>
    /// Candidates for automatic marking: active projects (not "archiving") whose year ended before
    /// <paramref name="periodEndBefore"/> — the exact "window closed" is computed by the window-resolver job.
    /// </summary>
    /// <param name="periodEndBefore">Bound: <c>PeriodEnd</c> earlier than this date.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<int>> ListAutoArchiveCandidatesAsync(DateOnly periodEndBefore, CancellationToken ct);

    /// <summary>Discards unsaved context changes (between the projects of a job run).</summary>
    public void DiscardChanges();
}

/// <summary>Стан аркуша (рядка складу) документа за період — за правилом очікуваного.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="DocumentName">Номер документа (<c>BusinessKey</c>).</param>
/// <param name="DocumentSheetId">Рядок складу (копія — свій рядок).</param>
/// <param name="SheetCode">Код аркуша версії періоду.</param>
/// <param name="SheetName">Назва аркуша версії періоду (або власна назва копії).</param>
/// <param name="CopyOrdinal">Номер копії аркуша; 1 — оригінал.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Status">Стан: 0 — не подано (чернетка, без рядка стану), 1 — подано, 2 — погоджено, 3 — відхилено.</param>
/// <param name="NoWorkflow">Версія без подання й затвердження: аркуш фінальний (<see cref="Status"/> = 2).</param>
/// <param name="Waived">Знято з очікування (лише для не поданого: 0 чи 3).</param>
/// <param name="EverSubmitted">
/// ✎ 16.12 (рішення власника): аркуш хоч раз подавали — <c>wf.ApprovalState.SubmittedAt</c> не порожній. Подання ставить
/// його, а повернення в роботу, відкликання й відхилення не стирають, тож повернутий у чернетку аркуш лишається «поданим
/// колись»; аркуш без рядка стану чи без подання — ні.
/// </param>
public sealed record SheetPeriodStatus(
    long DocumentId,
    string DocumentName,
    long DocumentSheetId,
    string SheetCode,
    LocalizedText SheetName,
    short CopyOrdinal,
    int PeriodKey,
    int Status,
    bool NoWorkflow,
    bool Waived,
    bool EverSubmitted = false)
{
    /// <summary>Стан «чернетка» (не подано; так само — без рядка стану).</summary>
    public const int DraftStatus = 0;

    /// <summary>"Submitted" state.</summary>
    public const int SubmittedStatus = 1;

    /// <summary>"Approved" state.</summary>
    public const int ApprovedStatus = 2;

    /// <summary>"Rejected" state.</summary>
    public const int RejectedStatus = 3;

    /// <summary>Currently not submitted: draft, no state row or rejected (whether it was submitted or not — <see cref="WasSubmitted"/>).</summary>
    public bool IsDraftOrRejected => Status is DraftStatus or RejectedStatus;

    /// <summary>
    /// The sheet was submitted at some point: a store mark or a state that cannot be reached without submission (submitted, approved, rejected).
    /// </summary>
    public bool WasSubmitted => EverSubmitted || Status is SubmittedStatus or ApprovedStatus or RejectedStatus;

    /// <summary>
    /// Returned for rework: was submitted, and is now a draft (return to work, withdrawal) or rejected.
    /// </summary>
    public bool IsReturned => IsDraftOrRejected && WasSubmitted;

    /// <summary>Submitted and not yet approved.</summary>
    public bool IsSubmittedNotApproved => Status == SubmittedStatus;
}

/// <summary>Year readiness facts read in one query.</summary>
/// <param name="Sheets">Sheets×periods not yet approved (approved and final ones are not returned).</param>
/// <param name="DocumentReopenPeriodKeys">Months of active "month opened for document" exceptions.</param>
/// <param name="RecalculationsActive">Recalculations of the project's documents queued or running.</param>
/// <param name="StreamSyncsActive">Syncs of the project's streams queued or running.</param>
public sealed record ArchiveReadinessData(
    IReadOnlyList<SheetPeriodStatus> Sheets,
    IReadOnlyList<int> DocumentReopenPeriodKeys,
    int RecalculationsActive,
    int StreamSyncsActive);

/// <summary>Документ для зняття з очікування.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Проєкт документа.</param>
/// <param name="BusinessKey">Номер документа.</param>
/// <param name="SheetIncluded">
/// Рядок складу належить документу й увімкнений; для зняття всього документа — <c>true</c>.
/// </param>
/// <param name="SheetCode">Code of the sheet, also when it is not included; <c>null</c> - the whole document, or no such sheet.</param>
public sealed record SheetWaiverTarget(long DocumentId, int ProjectId, string BusinessKey, bool SheetIncluded, string? SheetCode = null);

/// <summary>Діюче зняття з очікування — рядок переліку.</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="DocumentName">Номер документа.</param>
/// <param name="DocumentSheetId">Рядок складу; <c>null</c> — увесь документ.</param>
/// <param name="SheetCode">Код аркуша (без номера копії); <c>null</c> — увесь документ.</param>
/// <param name="SheetName">Назва аркуша мовами каталогу (або власна назва копії); порожній словник — увесь документ.</param>
/// <param name="CopyOrdinal">Номер копії аркуша; 1 — оригінал й увесь документ.</param>
/// <param name="PeriodKey">Період; <c>null</c> — увесь рік.</param>
/// <param name="Reason">Причина.</param>
/// <param name="CreatedByName">Хто зняв; <c>null</c> — невідомо.</param>
/// <param name="CreatedAt">Коли (UTC).</param>
public sealed record SheetPeriodWaiverView(
    int Id,
    long DocumentId,
    string DocumentName,
    long? DocumentSheetId,
    string? SheetCode,
    IReadOnlyDictionary<string, string> SheetName,
    short CopyOrdinal,
    int? PeriodKey,
    string Reason,
    string? CreatedByName,
    DateTime CreatedAt);

/// <summary>
/// ✎ project-window (stage 6/7, §10.1): notifications about a year's readiness for the archive. The implementation is mail
/// (<see cref="Projects.Archive.ArchiveReadinessMailNotifier"/>, portion 2, P2); "My tasks" is the next portion of stage 6.
/// </summary>
/// <remarks>
/// ⛔ Called only inside the marking transaction (<see cref="Projects.Archive.ProjectArchivingPorts.Notifier"/>), without
/// its own commit: the mail and the mark are committed together.
/// </remarks>
public interface IArchiveReadinessNotifier
{
    /// <summary>Вікно проєкту закрите, а рік не готовий до архіву: перелік аркушів (повернуто на доопрацювання / подано, не погоджено).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="projectCode">Код проєкту.</param>
    /// <param name="readiness">Оцінка готовності.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task NotReadyAsync(int projectId, string projectCode, Projects.Archive.ArchiveReadiness readiness, CancellationToken ct);

    /// <summary>Проєкт позначено заархівованим автоматично.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="projectCode">Код проєкту.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task ArchivedAsync(int projectId, string projectCode, CancellationToken ct);
}

/// <summary>
/// ✎ project-window (stage 7, §10.6 item 1): whether the years have already been moved to the archive (<c>itg.ArchiveRun</c>): a project for such a year is not
/// created or cloned.
/// </summary>
public interface IArchivedYearCheck
{
    /// <summary>
    /// Periods of the range that physically lie in the archive: the last completed run that covered the period (of any project —
    /// the partition is shared) — <c>ToArchive</c>.
    /// </summary>
    /// <param name="fromPeriodKey">First period (YYYYMM).</param>
    /// <param name="toPeriodKey">Last period (YYYYMM).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<int>> ArchivedPeriodKeysAsync(int fromPeriodKey, int toPeriodKey, CancellationToken ct);
}
