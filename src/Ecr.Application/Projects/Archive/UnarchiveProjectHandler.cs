using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects.Archive;

/// <summary>Запит повернення проєкту з архіву.</summary>
/// <param name="Reason">Причина; обов'язкова, ≤ <see cref="ProjectUnarchiving.MaxReasonLength"/>.</param>
/// <param name="WindowOffsetDays">Нове власне зміщення вікна; <c>null</c> — «як у системі».</param>
public sealed record UnarchiveProjectRequest(string? Reason, int? WindowOffsetDays);

/// <summary>Чим закінчився запит повернення.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="State">
/// <see cref="UnarchiveProjectHandler.ActiveState"/>, <see cref="UnarchiveProjectHandler.PendingRestoreState"/> or <see cref="UnarchiveProjectHandler.ReturningState"/>.
/// </param>
/// <param name="Year">Рік проєкту.</param>
/// <param name="RestoreRequestId">Запит нічного повернення року; <c>null</c> — рік не переносився, проєкт уже в роботі.</param>
/// <param name="Window">Нове вікно (після нічного повернення — те саме).</param>
/// <param name="JobId">The job that opens the project; only with <see cref="UnarchiveProjectHandler.ReturningState"/>.</param>
public sealed record UnarchiveProjectResult(
    int ProjectId, string State, int Year, long? RestoreRequestId, ProjectWindowView Window, string? JobId = null);

/// <summary>✎ P8b: поставлене нічне повернення року проєкту з архіву.</summary>
/// <param name="RequestId">Запит черги.</param>
/// <param name="Year">Рік, який повернеться (партиція спільна — для всіх проєктів року).</param>
/// <param name="WindowOffsetDays">Нове власне зміщення вікна; <c>null</c> — «як у системі».</param>
/// <param name="RequestedAtUtc">Коли попросили (UTC).</param>
/// <param name="Attempts">
/// ✎ restore-retry: невдалих нічних спроб досі (0 — ще не пробували); більше 0 — наступна ніч — повторна спроба
/// <c>Attempts + 1</c> з <see cref="ArchiveRestoreRetry.MaxAttempts"/>.
/// </param>
public sealed record UnarchivePendingView(long RequestId, int Year, int? WindowOffsetDays, DateTime RequestedAtUtc, int Attempts);

/// <summary>✎ P8b: стан повернення проєкту з архіву для вкладки Lifecycle.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Pending">Чекаючий запит; <c>null</c> — нічого не поставлено.</param>
/// <param name="Return">The job that opens the project now, or the last one that did not open it; <c>null</c> - neither.</param>
public sealed record UnarchiveStateView(int ProjectId, UnarchivePendingView? Pending, UnarchiveReturnView? Return = null);

/// <summary>H14: the return of a project that runs as a job, for everybody who manages the project.</summary>
/// <param name="JobId">Job.</param>
/// <param name="State"><c>Queued</c>, <c>Running</c>, <c>Failed</c> or <c>Cancelled</c>.</param>
/// <param name="Percent">Progress, 0-100.</param>
/// <param name="Message">What it does now, in the language of the reader.</param>
/// <param name="Error">Why it failed, in the language of the reader; only for <c>Failed</c>.</param>
/// <param name="UpdatedAtUtc">When it said so last (UTC).</param>
/// <param name="MayStop">Whether the reader may stop it: it runs, and he started it or may stop the jobs of others.</param>
public sealed record UnarchiveReturnView(
    string JobId, string State, int Percent, string? Message, string? Error, DateTime UpdatedAtUtc, bool MayStop);

/// <summary>
/// ✎ project-window (етап 7, порція 2, P8a, §10.5): ядро повернення проєкту з архіву — спільне для обробника (рік не
/// переносився: одразу) і нічного диригента (рік повернуто <c>arc.usp_RestoreYear</c>: завершення запиту черги).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Одна транзакція: позначка <c>Archived → Active</c>, нове вікно (<see cref="Project.ChangeWindowOffset"/> + рядок
/// <c>doc.ProjectWindowChange</c>), журнал структурних змін (<c>Project</c> / <c>Unarchive</c>, причина людини) і лист
/// власнику (черга без власного <c>SaveChanges</c>) — або нічого.
/// </para>
/// <para>
/// ⛔ Повторної позначки «заархівовано» тієї ж ночі не буде: обробник вимагає нового вікна до сьогодні + 7 днів (П9), а
/// автопозначка й планувальник перенесення беруть лише проєкти з закритим вікном / позначені — повернутий проєкт
/// <c>Active</c> з відкритим вікном блокує свій рік (<c>NotArchived</c>), доки вікно знову не закриється.
/// </para>
/// <para>⚠ <c>arc.*</c> тут не читається й не пишеться: дані року повертає лише процедура під паузою (диригент).</para>
/// </remarks>
public sealed class ProjectUnarchiving(
    IPeriodStore periods,
    IProjectWindowStore windows,
    IArchiveRestoreQueue queue,
    IUnitOfWork uow,
    IAuditWriter audit,
    IArchiveTransferNotifier notifier,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    // fx-reopen-after-version-migration: months of a returned project may be recalculated again.
    IUnlockedMonthRecalculation? unlocked = null)
{
    /// <summary>Тип сутності в журналі структурних змін.</summary>
    public const string AuditEntityType = "Project";

    /// <summary>Операція: проєкт повернуто в роботу.</summary>
    public const string AuditOperation = "Unarchive";

    /// <summary>Операція: поставлено нічне повернення року з архіву.</summary>
    public const string RequestAuditOperation = "UnarchiveRequested";

    /// <summary>Межа причини (як у зміни вікна).</summary>
    public const int MaxReasonLength = ProjectWindowChange.MaxReasonLength;

    /// <summary>Мінімальне продовження вікна від сьогодні (рішення власника П9).</summary>
    public static readonly TimeSpan MinWindowAhead = TimeSpan.FromDays(7);

    /// <summary>Рік проєкту — найменший рік його періодів (проєкт річний); без періодів — рік початку.</summary>
    /// <param name="project">Проєкт.</param>
    public static int YearOf(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.Periods.Count > 0 ? project.Periods.Min(p => p.PeriodKeyValue) / 100 : project.PeriodStart.Year;
    }

    /// <summary>
    /// Діапазон повернення — увесь рік (<c>РРРР01..РРРР12</c>): партиція спільна, а місячні сусіди річного проєкту лежать у
    /// тих самих ключах. Порожні ключі процедура просто проходить.
    /// </summary>
    /// <param name="year">Рік.</param>
    public static (int From, int To) RangeOf(int year) => ((year * 100) + 1, (year * 100) + 12);

    /// <summary>
    /// Повертає проєкт у роботу ВСЕРЕДИНІ транзакції викликача (без <c>SaveChanges</c>): позначка, вікно, журнал, лист.
    /// </summary>
    /// <param name="project">Відстежуваний проєкт.</param>
    /// <param name="offsetDays">Нове власне зміщення.</param>
    /// <param name="reason">Причина людини.</param>
    /// <param name="actorUserId">Хто попросив.</param>
    /// <param name="correlationId">Кореляція.</param>
    /// <param name="restored">Рік повернуто з <c>arc.*</c> цієї ночі (для журналу).</param>
    /// <param name="extension">
    /// ✎ restore-tails: нічна перевірка П9 продовжила вікно (<paramref name="offsetDays"/> — уже продовжене); <c>null</c> — ні.
    /// </param>
    /// <param name="now">Момент.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Нове вікно.</returns>
    public async Task<ProjectWindowView> ApplyAsync(
        Project project, int? offsetDays, string reason, int actorUserId, string? correlationId, bool restored,
        UnarchiveWindowExtension? extension, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        var oldOffset = project.WindowOffsetDays;
        project.Unarchive(now);
        project.ChangeWindowOffset(offsetDays);
        windows.AddChange(new ProjectWindowChange(project.Id, oldOffset, offsetDays, reason, actorUserId, now));

        var window = await windowResolver.ResolveAsync(windowDefaults, ProjectWindowFacts.Of(project), ct).ConfigureAwait(false);
        var view = ProjectWindowView.Of(window, offsetDays);
        var year = YearOf(project);
        var windowEnds = view.WindowLastDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await audit.WriteStructureChangeAsync(
            new StructureChangeRecord(
                now,
                TemplateVersionId: 0,
                EntityType: AuditEntityType,
                EntityId: project.Id,
                ChangeClass: ChangeClass.Guarded,
                Operation: AuditOperation,
                OldJson: JsonSerializer.Serialize(new { status = nameof(ProjectStatus.Archived), windowOffsetDays = oldOffset }),
                NewJson: JsonSerializer.Serialize(new
                {
                    status = nameof(ProjectStatus.Active),
                    windowOffsetDays = offsetDays,
                    windowEndsAtUtc = view.WindowEndsAtUtc,
                    year,
                    restoredFromArchive = restored,
                    // ⚠ `windowExtended` — лише АВТОПРОДОВЖЕННЯ нічною перевіркою П9 (зміщення більше за запитане), а не «вікно
                    // стало довшим, ніж до архіву»: старе зміщення — в OldJson. `requestedWindowOffsetDays` — що просила людина
                    // ЗАВЖДИ (F-10, нічний прогін 16.12: при запиті 400 без продовження тут писався null); null — «як у системі».
                    windowExtended = extension is not null,
                    requestedWindowOffsetDays = extension is null ? offsetDays : extension.RequestedOffsetDays,
                }),
                ChangeReason: extension is null ? reason : reason + ExtendedReasonSuffix(windowEnds),
                ChangedByUserId: actorUserId,
                CorrelationId: correlationId),
            ct).ConfigureAwait(false);

        await notifier.TransferAsync(
            extension is null ? ArchiveTransferMail.Unarchived : ArchiveTransferMail.UnarchivedWindowExtended,
            [project.Id],
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["projects"] = project.Code,
                ["year"] = year.ToString(CultureInfo.InvariantCulture),
                ["reason"] = reason,
                ["windowEnds"] = windowEnds,
            },
            ct).ConfigureAwait(false);
        return view;
    }

    /// <summary>In the transaction of the return: marks the months with a version migration since their last run.</summary>
    /// <param name="projectId">Project returned from the archive.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored intent for <see cref="EnqueueUnlockedAsync"/>; <c>null</c> - nothing to queue after the commit.</returns>
    public Task<RecalcIntentRef?> MarkUnlockedAsync(int projectId, CancellationToken ct)
        => unlocked?.MarkAsync(new UnlockedMonths(projectId), ct) ?? Task.FromResult<RecalcIntentRef?>(null);

    /// <summary>After the commit: queues the months of <see cref="MarkUnlockedAsync"/>.</summary>
    /// <param name="stored">Result of <see cref="MarkUnlockedAsync"/>.</param>
    /// <param name="ct">Cancellation token; the callers pass none, because the return is committed by then.</param>
    public Task EnqueueUnlockedAsync(RecalcIntentRef? stored, CancellationToken ct)
        => unlocked?.EnqueueAsync(stored, ct) ?? Task.CompletedTask;

    /// <summary>
    /// ✎ restore-tails: суфікс причини в журналі структурних змін, коли нічна перевірка П9 продовжила вікно (мова журналу —
    /// як у решти системних причин; людині те саме каже лист <see cref="ArchiveTransferMail.UnarchivedWindowExtended"/>).
    /// </summary>
    /// <param name="windowEnds">Новий останній день вікна, <c>yyyy-MM-dd</c>.</param>
    public static string ExtendedReasonSuffix(string windowEnds)
        => $" [window extended to {windowEnds}: the requested window would end before the return date + 7 days]";

    /// <summary>
    /// Нічний диригент: рік запиту вже повернуто процедурою — проєкт у роботу, запит <see cref="ArchiveRestoreStatus.Done"/>,
    /// одна транзакція. Проєкт, що вже не в архіві (повернули іншим шляхом), лише закриває запит.
    /// </summary>
    /// <param name="request">Запит.</param>
    /// <param name="now">Момент.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — проєкт повернуто цим викликом.</returns>
    public async Task<bool> CompleteRestoreAsync(ArchiveRestoreRequest request, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var unarchived = false;
        RecalcIntentRef? migrated = null;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            unarchived = false;
            var project = await periods.FindProjectAsync(request.ProjectId, innerCt).ConfigureAwait(false)
                          ?? throw ProjectVisibility.NotFound(request.ProjectId);
            if (project.Status == ProjectStatus.Archived)
            {
                // ✎ restore-tails (П9): кнопка перевіряла «≥ сьогодні + 7» у день запиту; рік повертається цієї ночі (чи пізніше,
                // після відкладення) — тож перевірка ще раз на момент повернення, з мінімальним продовженням.
                var systemDefault = await ProjectWindowResolution.SystemOffsetDaysAsync(windowDefaults, innerCt).ConfigureAwait(false);
                var extension = UnarchiveWindowRecheck.Decide(
                    ProjectWindowFacts.Of(project), request.WindowOffsetDays, systemDefault, now, windowResolver);
                _ = await ApplyAsync(
                        project, extension?.OffsetDays ?? request.WindowOffsetDays, request.Reason, request.RequestedBy, null,
                        restored: true, extension, now, innerCt)
                    .ConfigureAwait(false);
                unarchived = true;
            }

            _ = await queue.CompleteAsync(request.Id, ArchiveRestoreStatus.Done, now, null, innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            migrated = unarchived ? await MarkUnlockedAsync(request.ProjectId, innerCt).ConfigureAwait(false) : null;
        }, ct).ConfigureAwait(false);
        await EnqueueUnlockedAsync(migrated, CancellationToken.None).ConfigureAwait(false);
        return unarchived;
    }

    /// <summary>
    /// Нічний диригент: повернення не вдалося — запит закрито станом, лист тим, хто чекав. Проєкт лишається в архіві.
    /// ✎ restore-retry: технічний збій (<see cref="ArchiveRestoreStatus.Failed"/>), поки спроби ще є
    /// (<see cref="ArchiveRestoreRetry.WillRetry"/>), запит НЕ закривається — лишається <see cref="ArchiveRestoreStatus.Pending"/>
    /// зі спробою + 1, лист <see cref="ArchiveTransferMail.RestoreRetrying"/> тому, хто просив, і власнику; наступна ніч пробує
    /// знову. Відмова запобіжника й останній збій — як раніше, <see cref="ArchiveTransferMail.RestoreFailed"/> (з кількістю спроб).
    /// </summary>
    /// <param name="request">Запит.</param>
    /// <param name="status"><see cref="ArchiveRestoreStatus.Failed"/> чи <see cref="ArchiveRestoreStatus.Refused"/>.</param>
    /// <param name="error">Номер помилки чи тип винятку.</param>
    /// <param name="projectCode">Код проєкту для листа.</param>
    /// <param name="now">Момент.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — запит лишився в черзі на повтор наступної ночі.</returns>
    public async Task<bool> FailRestoreAsync(
        ArchiveRestoreRequest request, string status, string error, string projectCode, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var retry = ArchiveRestoreRetry.WillRetry(status, request.Attempts);
        var attempts = request.Attempts + 1; // ця ніч — теж спроба.
        var retried = false;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            retried = false;
            var args = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["projects"] = projectCode,
                ["year"] = request.Year.ToString(CultureInfo.InvariantCulture),
                ["error"] = error,
                ["attempts"] = attempts.ToString(CultureInfo.InvariantCulture),
                ["maxAttempts"] = ArchiveRestoreRetry.MaxAttempts.ToString(CultureInfo.InvariantCulture),
            };
            if (retry)
            {
                // Скасовано людиною між читанням і цією миттю — ні повтору, ні листа.
                if (!await queue.RetryAsync(request.Id, error, innerCt).ConfigureAwait(false))
                {
                    return;
                }

                // Номер НАСТУПНОЇ спроби (наступна ніч): після першого збою — 2 з 3.
                args["attempt"] = (attempts + 1).ToString(CultureInfo.InvariantCulture);
                await notifier.RestoreAsync(ArchiveTransferMail.RestoreRetrying, request.ProjectId, request.RequestedBy, args, innerCt)
                    .ConfigureAwait(false);
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
                retried = true;
                return;
            }

            _ = await queue.CompleteAsync(request.Id, status, now, error, innerCt).ConfigureAwait(false);
            await notifier.TransferAsync(ArchiveTransferMail.RestoreFailed, [request.ProjectId], args, innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return retried;
    }
}

/// <summary>
/// ✎ project-window (етап 7, порція 2, P8a, §10.5): «Повернути в роботу» заархівований проєкт. Право <c>Project.Unarchive</c>
/// (глобальне) плюс <c>Project.Manage</c> і грант <c>Manage</c> у проєкті; у режимі власника — лише хто бачить усі документи.
/// Причина обов'язкова; нове вікно — щонайменше до сьогодні + 7 днів (П9). HTTP-маршрут і клієнт — P8b.
/// </summary>
/// <remarks>
/// <para>
/// Рік не переносився (<see cref="IArchivedYearCheck"/>: жодного періоду року в архіві) — одразу <c>Active</c>
/// (<see cref="ProjectUnarchiving.ApplyAsync"/>). Перенесено (хоч один період) — рядок черги
/// <c>itg.ArchiveTransferRequest</c> і журнал «поставлено»; наступної ночі диригент під паузою виконує
/// <c>arc.usp_RestoreYear</c> і завершує тією самою транзакцією, що й тут (<see cref="ProjectUnarchiving.CompleteRestoreAsync"/>).
/// </para>
/// <para>
/// H14: the year is hot, but its return has not marked the numbers people typed - minutes for a large project, so a job does it
/// (<see cref="RunQueuedAsync"/>: the same checks and the same one transaction). A second press gets the job that is running.
/// </para>
/// <para>
/// ⚠ Партиція спільна: повернення року робить гарячими дані ВСІХ проєктів року; інші проєкти лишаються <c>Archived</c>
/// (правки заборонені позначкою), повторна архівація — звичайним шляхом.
/// </para>
/// </remarks>
public sealed class UnarchiveProjectHandler(
    ProjectUnarchiving core,
    IPeriodStore periods,
    IProjectTemplateStore projectTemplates,
    IArchivedYearCheck archived,
    IArchiveRestoreQueue queue,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    IMaintenanceWindow? maintenance = null,
    IManualMarkProtection? manualMarks = null,
    IFieldMapConversionStore? typedNumbers = null,
    ICellStore? cells = null,
    IBackgroundJobScheduler? jobs = null,
    IUiStringCatalog? catalog = null)
{
    /// <summary>Право повернення з архіву (глобальне).</summary>
    public const string Permission = "Project.Unarchive";

    /// <summary>Право керування проєктом (у проєкті, з грантом <c>Manage</c>).</summary>
    public const string ManagePermission = "Project.Manage";

    /// <summary>Стан: проєкт уже в роботі.</summary>
    public const string ActiveState = "Active";

    /// <summary>Стан: чекає нічного повернення року з архіву.</summary>
    public const string PendingRestoreState = "PendingRestore";

    /// <summary>State: a job is opening the project.</summary>
    public const string ReturningState = "Returning";

    /// <summary>Code of the job that opens a project.</summary>
    public static readonly string ReturnJobCode = typeof(IUnarchiveProjectJob).FullName!;

    /// <summary>What the job says while it reads and checks.</summary>
    public const string CheckingMessage = "jobs.unarchiveChecking";

    /// <summary>What it says while it marks: <c>{done}</c> of <c>{total}</c> parts.</summary>
    public const string MarkingMessage = "jobs.unarchiveMarking";

    /// <summary>
    /// Between the look for a running return and the start of a new one nobody else in the process looks: the queue in memory does not merge two
    /// starts of one instant. The queue in the database merges them by the target, also between processes.
    /// </summary>
    private static readonly SemaphoreSlim ReturnGate = new(1, 1);

    /// <summary>How many of the newest returns of a project are looked at.</summary>
    private const int RecentReturns = 10;

    /// <summary>✎ archive-tails: операція журналу — поставлене нічне повернення скасовано.</summary>
    public const string CancelAuditOperation = "UnarchiveCancelled";

    /// <summary>
    /// ✎ P8b: чи поставлено нічне повернення року проєкту — для позначки «Повернення заплановано на ніч». Права — як у
    /// решти дій вкладки (<c>Project.Manage</c> у проєкті й грант <c>Manage</c>): стан бачить керівник проєкту, навіть
    /// без <c>Project.Unarchive</c>. Нічого не змінює.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права чи гранта (403).</exception>
    /// <exception cref="NotFoundException">Проєкту немає або він невидимий.</exception>
    public async Task<UnarchiveStateView> GetStateAsync(int projectId, CancellationToken ct)
    {
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, ManagePermission, projectId, ct)
            .ConfigureAwait(false);
        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false) ?? throw ProjectVisibility.NotFound(projectId);
        var pending = await queue.FindPendingAsync(projectId, ct).ConfigureAwait(false);
        return new UnarchiveStateView(
            projectId,
            pending is null
                ? null
                : new UnarchivePendingView(pending.Id, pending.Year, pending.WindowOffsetDays, pending.CreatedAt, pending.Attempts),
            await ReturnOfAsync(project, profile, pending is not null, ct).ConfigureAwait(false));
    }

    /// <summary>The return that runs, or the last one since the project was archived that ended without opening it.</summary>
    /// <remarks>Only a year with an unfinished return has such jobs, so for all other projects this is one look at the queue of returns.</remarks>
    private async Task<UnarchiveReturnView?> ReturnOfAsync(Project project, AccessProfile profile, bool waitsForNight, CancellationToken ct)
    {
        if (project.Status != ProjectStatus.Archived
            || jobs is null
            || !await queue.IsReturnUnfinishedAsync(ProjectUnarchiving.YearOf(project), ct).ConfigureAwait(false)
            || Shown(await RecentReturnsAsync(jobs, project.Id, ct).ConfigureAwait(false)) is not { } job)
        {
            return null;
        }

        var failed = string.Equals(job.State, "Failed", StringComparison.Ordinal);
        if (!IsActive(job))
        {
            // Of an earlier closing, or the person has a newer answer already: the night will do it.
            var old = job.CreatedAt is { } started && project.ClosedAt is { } closed && started < closed;
            if (waitsForNight || old || (!failed && !string.Equals(job.State, "Cancelled", StringComparison.Ordinal)))
            {
                return null;
            }
        }

        var error = failed ? (await jobs.GetStatusAsync(job.JobId, ct).ConfigureAwait(false)).Error : null;
        return new UnarchiveReturnView(
            job.JobId, job.State, job.Percent, await TextAsync(job.Message, ct).ConfigureAwait(false), await TextAsync(error, ct).ConfigureAwait(false),
            job.UpdatedAt,
            IsActive(job)
                && (job.CreatedByUserId == profile.UserId || PermissionCheck.IsGranted(profile, Integration.CancelJobHandler.ForeignJobPermission)));
    }

    private Task<string?> TextAsync(string? stored, CancellationToken ct)
        => catalog is null
            ? Task.FromResult(stored)
            : Integration.JobProgressMessageResolver.ResolveAsync(catalog, currentUser.Language, stored, ct);

    private static bool IsActive(JobSummary job) => job.State is "Queued" or "Running";

    /// <summary>
    /// The newest returns of the project. A new one starts only when none runs, so those that overlap are at most one for each server, and ten hold them all.
    /// </summary>
    private static Task<IReadOnlyList<JobSummary>> RecentReturnsAsync(IBackgroundJobScheduler jobs, int projectId, CancellationToken ct)
        => jobs.ListRecentAsync(new JobListFilter(JobCode: ReturnJobCode, ProjectId: projectId), RecentReturns, ct);

    /// <summary>
    /// The one the page speaks of: a return that runs, then one that waits, then the newest. With the jobs in memory two servers can each have one, and
    /// the failure of the second ("the project is busy") must not hide the first.
    /// </summary>
    private static JobSummary? Shown(IReadOnlyList<JobSummary> returns)
        => returns.OrderBy(r => r.State switch { "Running" => 0, "Queued" => 1, _ => 2 }).FirstOrDefault();

    /// <summary>Повертає проєкт у роботу або ставить нічне повернення року.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="request">Причина й нове зміщення вікна.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права, гранта чи видимості всіх документів (403).</exception>
    /// <exception cref="NotFoundException">Проєкту немає або він невидимий.</exception>
    /// <exception cref="BusinessRuleException">Причина, зміщення чи закоротке вікно (422).</exception>
    /// <exception cref="ConcurrencyConflictException">Повернення вже поставлено; вікна шаблонів ширші (409).</exception>
    public async Task<UnarchiveProjectResult> HandleAsync(int projectId, UnarchiveProjectRequest request, CancellationToken ct)
        => (await OpenAsync(projectId, request, jobId: null, report: null, ct).ConfigureAwait(false)).Answer!;

    /// <summary>
    /// The body of <see cref="IUnarchiveProjectJob"/>: the same rights and checks as in the request, asked again, and the whole return in one transaction.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="request">Reason and window of the person.</param>
    /// <param name="jobId">The job itself; <c>null</c> - it has no entry in the list of jobs.</param>
    /// <param name="report">Progress: percent, key of the text, its parameters. Must not write in the transaction of the return.</param>
    /// <param name="ct">Stop of the job: everything done so far is rolled back.</param>
    /// <returns>
    /// Code of the project, and whether the year has gone to the archive meanwhile and comes back at night. A project that is open already is what the
    /// person asked for, so it is no failure.
    /// </returns>
    public async Task<(string ProjectCode, bool AtNight)> RunQueuedAsync(
        int projectId, UnarchiveProjectRequest request, string? jobId,
        Func<int, string, IReadOnlyDictionary<string, string>?, CancellationToken, Task> report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        var (answer, code) = await OpenAsync(projectId, request, jobId, report, ct).ConfigureAwait(false);
        return (code, string.Equals(answer?.State, PendingRestoreState, StringComparison.Ordinal));
    }

    /// <summary>The return itself; with <paramref name="report"/> it is the job, without it the request.</summary>
    /// <returns>No answer: the job has found the project open.</returns>
    private async Task<(UnarchiveProjectResult? Answer, string ProjectCode)> OpenAsync(
        int projectId, UnarchiveProjectRequest request, string? jobId,
        Func<int, string, IReadOnlyDictionary<string, string>?, CancellationToken, Task>? report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = report is null
            ? await RequireRightsAsync(projectId, ct).ConfigureAwait(false)
            : await RequireRightsOfStarterAsync(projectId, ct).ConfigureAwait(false);

        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length == 0 || reason.Length > ProjectUnarchiving.MaxReasonLength)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Причина повернення з архіву обов'язкова, до {ProjectUnarchiving.MaxReasonLength} символів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.unarchiveReasonRequired",
                    ["max"] = ProjectUnarchiving.MaxReasonLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        ProjectWindowPlan.EnsureOffset(request.WindowOffsetDays);
        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw ProjectVisibility.NotFound(projectId);
        if (report is not null)
        {
            if (project.Status == ProjectStatus.Active)
            {
                return (null, project.Code);
            }

            await report(1, CheckingMessage, null, ct).ConfigureAwait(false);
        }

        project.EnsureUnarchivable();

        var now = clock.UtcNow;
        var codes = (await projectTemplates.ListAsync(projectId, ct).ConfigureAwait(false))
            .ToDictionary(r => r.ProjectTemplateId, r => r.TemplateCode);
        var plan = await ProjectWindowPlan
            .PreviewAsync(project, request.WindowOffsetDays, codes, now, windowDefaults, windowResolver, ct)
            .ConfigureAwait(false);
        if (plan.WiderTemplates.Count > 0)
        {
            throw ProjectWindowPlan.Wider(plan.WiderTemplates);
        }

        if (plan.Proposed.WindowEndsAtUtc < now + ProjectUnarchiving.MinWindowAhead)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Нове вікно проєкту має тривати щонайменше 7 днів від сьогодні.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.unarchiveWindowTooShort",
                    ["minDate"] = DateOnly.FromDateTime(now + ProjectUnarchiving.MinWindowAhead)
                        .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                });
        }

        var year = ProjectUnarchiving.YearOf(project);
        var (from, to) = ProjectUnarchiving.RangeOf(year);
        var transferred = await archived.ArchivedPeriodKeysAsync(from, to, ct).ConfigureAwait(false);

        // Marking the numbers of a large project takes minutes: a job does it, and the person sees how far it is.
        if (report is null && jobs is not null && transferred.Count == 0 && typedNumbers is not null
            && await queue.IsReturnUnfinishedAsync(year, ct).ConfigureAwait(false))
        {
            var started = await StartReturnAsync(
                jobs, new UnarchiveProjectTask(projectId, reason, request.WindowOffsetDays, ActorOf(profile)), profile.UserId, ct).ConfigureAwait(false);
            return (new UnarchiveProjectResult(projectId, ReturningState, year, null, plan.Proposed, started), project.Code);
        }

        // The year is hot already: never transferred, or a return whose last step failed. Manual marks of an older version may
        // lie in another month; they are moved before anyone can recalculate the project.
        if (transferred.Count == 0 && manualMarks is not null)
        {
            await manualMarks.MoveAsync(ct).ConfigureAwait(false);
        }

        UnarchiveProjectResult? result = null;
        RecalcIntentRef? migrated = null;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // Two people may press at once, and both have seen the project in the archive: the second waits here and is told that it is open. Marking the
            // numbers of a large project takes minutes, so the wait has the limit of the other writes and ends in "busy", not in a server error.
            if (cells is not null)
            {
                await cells.LimitLockWaitAsync(innerCt).ConfigureAwait(false);
            }

            var current = await projectTemplates.LockProjectAsync(projectId, innerCt).ConfigureAwait(false)
                          ?? throw ProjectVisibility.NotFound(projectId);
            Project.EnsureUnarchivable(current.Status, current.IsArchiving, project.Code);
            if (jobs is not null && jobId is not null)
            {
                await EnsureNotStoppedBeforeAsync(jobs, projectId, jobId, innerCt).ConfigureAwait(false);
            }

            if (transferred.Count == 0)
            {
                // A return that failed after the data were hot has not marked the numbers people typed into cells connected meanwhile. With the opening or
                // not at all: afterwards the next load would write over them. The other projects of the year get theirs when they are opened.
                if (typedNumbers is not null && await queue.IsReturnUnfinishedAsync(year, innerCt).ConfigureAwait(false))
                {
                    await MarkTypedNumbersAsync(typedNumbers, projectId, from, to, now, report, innerCt).ConfigureAwait(false);
                }

                var window = await core
                    .ApplyAsync(
                        project, request.WindowOffsetDays, reason, profile.UserId, currentUser.CorrelationId, restored: false,
                        extension: null, now, innerCt)
                    .ConfigureAwait(false);
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
                migrated = await core.MarkUnlockedAsync(projectId, innerCt).ConfigureAwait(false);
                result = new UnarchiveProjectResult(projectId, ActiveState, year, null, window);
                return;
            }

            if (await queue.FindPendingAsync(projectId, innerCt).ConfigureAwait(false) is not null)
            {
                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    $"Повернення проєкту {project.Code} з архіву вже поставлено.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0409.unarchivePending",
                        ["projectCode"] = project.Code,
                    });
            }

            var id = await queue
                .EnqueueAsync(new ArchiveRestoreRequest(0, year, projectId, profile.UserId, reason, request.WindowOffsetDays, now), innerCt)
                .ConfigureAwait(false);
            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    now,
                    TemplateVersionId: 0,
                    EntityType: ProjectUnarchiving.AuditEntityType,
                    EntityId: projectId,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: ProjectUnarchiving.RequestAuditOperation,
                    OldJson: null,
                    NewJson: JsonSerializer.Serialize(new
                    {
                        restoreRequestId = id,
                        year,
                        windowOffsetDays = request.WindowOffsetDays,
                        archivedPeriodKeys = transferred,
                    }),
                    ChangeReason: reason,
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            result = new UnarchiveProjectResult(projectId, PendingRestoreState, year, id, plan.Proposed);
        }, ct).ConfigureAwait(false);
        await core.EnqueueUnlockedAsync(migrated, CancellationToken.None).ConfigureAwait(false);

        return (result!, project.Code);
    }

    private async Task<AccessProfile> RequireRightsAsync(int projectId, CancellationToken ct)
    {
        _ = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, ManagePermission, projectId, ct)
            .ConfigureAwait(false);
        EnsureSeesAllDocuments(profile, projectId);
        return profile;
    }

    /// <summary>
    /// The same rights, asked in the job. Everybody who manages the project reads its refusal, so it speaks of the person who started the return and not
    /// of the reader, and names nobody.
    /// </summary>
    private async Task<AccessProfile> RequireRightsOfStarterAsync(int projectId, CancellationToken ct)
    {
        try
        {
            return await RequireRightsAsync(projectId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AccessDeniedException or NotFoundException)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", "The person who started the return no longer has the right to it.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0403.unarchiveStarterLostRight" });
        }
    }

    /// <summary>
    /// Two servers can queue a return each in one instant. Whoever stops the first wants the project to stay in the archive, and must not find it open a
    /// minute later: a return that waited behind one that was stopped or refused does nothing either.
    /// </summary>
    /// <remarks>
    /// Asked under the lock of the project, so nobody else opens it meanwhile. An earlier return that still runs has just let the lock go and has not written
    /// its end yet, or waits for it: the refusal is one the queue repeats after half a minute.
    /// </remarks>
    private static async Task EnsureNotStoppedBeforeAsync(IBackgroundJobScheduler jobs, int projectId, string jobId, CancellationToken ct)
    {
        var returns = await RecentReturnsAsync(jobs, projectId, ct).ConfigureAwait(false);
        if (returns.FirstOrDefault(r => string.Equals(r.JobId, jobId, StringComparison.Ordinal))?.CreatedAt is not { } queued)
        {
            return;
        }

        foreach (var other in returns)
        {
            // Of two queued in the same instant the identifier decides: each must see the same one as the first.
            if (other.CreatedAt is not { } first || first > queued || (first == queued && string.CompareOrdinal(other.JobId, jobId) >= 0))
            {
                continue;
            }

            if (IsActive(other))
            {
                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409", "Another return of the project from the archive has not ended yet.",
                    new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRD-0409.unarchiveRunning" });
            }

            if (other.State is "Failed" or "Cancelled" && other.UpdatedAt >= queued)
            {
                throw new BusinessRuleException(
                    ErrorCodes.JobStateConflict, "The return this one waited for was stopped or failed.",
                    new Dictionary<string, object?> { ["messageKey"] = "err.ECR-JOB-0409.unarchiveStoppedBefore" });
            }
        }
    }

    /// <summary>Gives the return that is running, or starts one.</summary>
    private static async Task<string> StartReturnAsync(IBackgroundJobScheduler jobs, UnarchiveProjectTask task, int userId, CancellationToken ct)
    {
        await ReturnGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var jobId = Shown(await RecentReturnsAsync(jobs, task.ProjectId, ct).ConfigureAwait(false)) is { } running && IsActive(running)
                ? running.JobId
                : await jobs.EnqueueCoalescedAsync<IUnarchiveProjectJob>(UnarchiveProjectTarget.Of(task.ProjectId), task, ct, userId).ConfigureAwait(false);
            await jobs.MarkAskedAsync(jobId, userId, ct).ConfigureAwait(false);
            return jobId;
        }
        finally
        {
            ReturnGate.Release();
        }
    }

    private JobActor ActorOf(AccessProfile profile)
        => new(currentUser.UserId ?? profile.UserId, currentUser.UserName, currentUser.Language, [.. currentUser.GroupSids], currentUser.CorrelationId);

    /// <summary>
    /// Marks the numbers people typed; in the job month by month, so that it can say how far it is. The number of the calls is the number of the months,
    /// whatever the project holds. The parts are counted and not named: a month may be one the reader has no right to.
    /// </summary>
    private static async Task MarkTypedNumbersAsync(
        IFieldMapConversionStore typedNumbers, int projectId, int from, int to, DateTime now,
        Func<int, string, IReadOnlyDictionary<string, string>?, CancellationToken, Task>? report, CancellationToken ct)
    {
        if (report is null)
        {
            await typedNumbers.KeepHumanCellsOfReturnedMonthsAsync(projectId, from, to, now, ct).ConfigureAwait(false);
            return;
        }

        var total = to - from + 1;
        for (var done = 0; done < total; done++)
        {
            await report(
                5 + (90 * done / total), MarkingMessage,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["done"] = done.ToString(CultureInfo.InvariantCulture),
                    ["total"] = total.ToString(CultureInfo.InvariantCulture),
                },
                ct).ConfigureAwait(false);
            await typedNumbers.KeepHumanCellsOfReturnedMonthsAsync(projectId, from + done, from + done, now, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ✎ archive-tails: скасовує поставлене нічне повернення (до початку ночі) — запит черги стає
    /// <see cref="ArchiveRestoreStatus.Cancelled"/>, проєкт лишається в архіві, журнал структурних змін. Права — як у самого
    /// запиту: <c>Project.Unarchive</c>, <c>Project.Manage</c> з грантом і видимість усіх документів.
    /// </summary>
    /// <remarks>
    /// ⛔ Під вікном обслуговування (оголошено чи пауза) — 409 <c>unarchiveCancelTooLate</c>: диригент уже прочитав чергу й
    /// може саме повертати рік. Диригент і сам перечитує запит перед процедурою (скасований між читанням черги й
    /// оголошенням — пропускається).
    /// </remarks>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права, гранта чи видимості всіх документів (403).</exception>
    /// <exception cref="NotFoundException">Проєкту немає або він невидимий (404).</exception>
    /// <exception cref="ConcurrencyConflictException">Нічого не поставлено або ніч уже почалась (409).</exception>
    public async Task CancelAsync(int projectId, CancellationToken ct)
    {
        _ = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, ManagePermission, projectId, ct)
            .ConfigureAwait(false);
        EnsureSeesAllDocuments(profile, projectId);
        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw ProjectVisibility.NotFound(projectId);

        if (maintenance is not null && await maintenance.ReadAsync(ct).ConfigureAwait(false) is not null)
        {
            throw new ConcurrencyConflictException(
                "ECR-PRD-0409",
                $"Нічне обслуговування вже почалося: повернення проєкту {project.Code} з архіву скасувати не можна.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.unarchiveCancelTooLate",
                    ["projectCode"] = project.Code,
                });
        }

        var now = clock.UtcNow;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var pending = await queue.FindPendingAsync(projectId, innerCt).ConfigureAwait(false);
            if (pending is null
                || !await queue.CompleteAsync(pending.Id, ArchiveRestoreStatus.Cancelled, now, null, innerCt).ConfigureAwait(false))
            {
                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    $"Повернення проєкту {project.Code} з архіву не заплановано.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0409.unarchiveNotPending",
                        ["projectCode"] = project.Code,
                    });
            }

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    now,
                    TemplateVersionId: 0,
                    EntityType: ProjectUnarchiving.AuditEntityType,
                    EntityId: projectId,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: CancelAuditOperation,
                    OldJson: JsonSerializer.Serialize(new
                    {
                        restoreRequestId = pending.Id,
                        status = ArchiveRestoreStatus.Pending,
                        year = pending.Year,
                        windowOffsetDays = pending.WindowOffsetDays,
                        requestedBy = pending.RequestedBy,
                    }),
                    NewJson: JsonSerializer.Serialize(new { restoreRequestId = pending.Id, status = ArchiveRestoreStatus.Cancelled }),
                    ChangeReason: null,
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ⛔ P-1201-LIMITS: як у позначки архіву — дія стосується документів УСІХ власників. ✎ archive-tails: власний ключ
    /// тексту (<c>unarchiveNeedsViewAll</c>, «повернути з архіву»), а не «архівувати».
    /// </summary>
    private static void EnsureSeesAllDocuments(AccessProfile profile, int projectId)
    {
        if (!profile.SeesDocumentsOf(projectId))
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Only someone who sees all documents of project {projectId} can restore it from the archive.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.unarchiveNeedsViewAll",
                    ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                });
        }
    }
}
