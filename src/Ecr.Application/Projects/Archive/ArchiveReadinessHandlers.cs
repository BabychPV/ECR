using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects.Archive;

/// <summary>Аркуш×період у переліку готовності.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="DocumentName">Номер документа.</param>
/// <param name="DocumentSheetId">Рядок складу (копія — свій).</param>
/// <param name="SheetCode">Код аркуша.</param>
/// <param name="SheetName">Назва аркуша мовами каталогу.</param>
/// <param name="CopyOrdinal">Номер копії; 1 — оригінал.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Status"><c>Draft</c> (повернуто в чернетку), <c>Rejected</c> або <c>Submitted</c>.</param>
public sealed record ArchivePendingSheet(
    long DocumentId,
    string DocumentName,
    long DocumentSheetId,
    string SheetCode,
    IReadOnlyDictionary<string, string> SheetName,
    short CopyOrdinal,
    int PeriodKey,
    string Status);

/// <summary>
/// ✎ fx-lifecycle-not-submitted-grouped (тестер b75 MED-3): повернуте на доопрацювання одного документа — рядок із лічильником. Групи містять
/// КОЖЕН документ (без межі <see cref="ArchiveReadinessHandlers.MaxListed"/>): на 200 документів — 200 рядків. Аркуші групи
/// приходять окремим запитом, коли групу відкрито (огляд #1257: аркуші всіх документів в одній відповіді — ~2,5 МБ на
/// 200 документів × 60 аркушів × 12 місяців навіть зі словником назв).
/// </summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="DocumentName">Номер документа.</param>
/// <param name="Count">Повернутих на доопрацювання аркушів×місяців документа.</param>
/// <param name="RejectedCount">З них відхилених.</param>
public sealed record ArchivePendingDocument(
    long DocumentId,
    string DocumentName,
    int Count,
    int RejectedCount);

/// <summary>Аркуші одного документа, повернуті на доопрацювання, за місяцями (відповідь на відкриття групи).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="DocumentName">Номер документа (порожньо — у документа немає повернутого).</param>
/// <param name="Sheets">Аркуші (рядки складу) з місяцями.</param>
public sealed record ArchivePendingDocumentSheets(
    long DocumentId,
    string DocumentName,
    IReadOnlyList<ArchivePendingDocumentSheet> Sheets);

/// <summary>Аркуш групи документа: повернуті на доопрацювання місяці.</summary>
/// <param name="DocumentSheetId">Рядок складу (копія — свій).</param>
/// <param name="SheetCode">Код аркуша.</param>
/// <param name="SheetName">Назва аркуша мовами каталогу.</param>
/// <param name="CopyOrdinal">Номер копії; 1 — оригінал.</param>
/// <param name="PeriodKeys">Повернуті періоди (знову чернетка або відхилено), за зростанням.</param>
/// <param name="RejectedPeriodKeys">З них відхилені (стан <c>Rejected</c>), за зростанням; решта — чернетка.</param>
public sealed record ArchivePendingDocumentSheet(
    long DocumentSheetId,
    string SheetCode,
    IReadOnlyDictionary<string, string> SheetName,
    short CopyOrdinal,
    IReadOnlyList<int> PeriodKeys,
    IReadOnlyList<int> RejectedPeriodKeys);

/// <summary>Готовність року проєкту до архіву (§10.1) і зняття аркушів з очікування (§10.2).</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectStatus">Стан проєкту.</param>
/// <param name="Ready">Рік готовий до автоматичної позначки.</param>
/// <param name="ManualBlockers">Що заважає кнопці «Archive» (порожньо — нічого з перевірок готовності).</param>
/// <param name="Blockers">Що заважає автоматичній позначці.</param>
/// <param name="AutoMarkEnabled">Автоматичну позначку ввімкнено (<c>Projects.Archive.AutoMark</c>).</param>
/// <param name="WindowEndsAtUtc">Кінець вікна проєкту.</param>
/// <param name="WindowClosed">Вікно закрите.</param>
/// <param name="OpenPeriodKeys">Незакриті періоди.</param>
/// <param name="DocumentReopenPeriodKeys">Місяці діючих винятків документів.</param>
/// <param name="ReturnedTotal">Повернутих на доопрацювання аркушів×періодів усього (подавали, нині чернетка чи відхилено).</param>
/// <param name="Returned">Перші з них (не більше <see cref="ArchiveReadinessHandlers.MaxListed"/>).</param>
/// <param name="ReturnedDocuments">Усі документи з повернутим — рядок із лічильником (без межі); аркуші — запитом групи.</param>
/// <param name="SubmittedNotApprovedTotal">Поданих, але не погоджених усього.</param>
/// <param name="SubmittedNotApproved">Перші з них.</param>
/// <param name="WaivedSheets">Знято з очікування аркушів×періодів.</param>
/// <param name="RecalculationsActive">Перерахунків у черзі чи в роботі.</param>
/// <param name="StreamSyncsActive">Синхронізацій потоків у черзі чи в роботі.</param>
/// <param name="Waivers">Діючі зняття з очікування.</param>
/// <param name="CanWaive">Поточний користувач може знімати й повертати (проєкт не архівований).</param>
/// <param name="ReturnedNotNamed">How many of the returned ones the reader does not see: counted here and in the total, named nowhere.</param>
/// <param name="SubmittedNotNamed">The same among the submitted, not approved ones.</param>
public sealed record ArchiveReadinessView(
    int ProjectId,
    string ProjectStatus,
    bool Ready,
    IReadOnlyList<string> ManualBlockers,
    IReadOnlyList<string> Blockers,
    bool AutoMarkEnabled,
    DateTime WindowEndsAtUtc,
    bool WindowClosed,
    IReadOnlyList<int> OpenPeriodKeys,
    IReadOnlyList<int> DocumentReopenPeriodKeys,
    int ReturnedTotal,
    IReadOnlyList<ArchivePendingSheet> Returned,
    IReadOnlyList<ArchivePendingDocument> ReturnedDocuments,
    int SubmittedNotApprovedTotal,
    IReadOnlyList<ArchivePendingSheet> SubmittedNotApproved,
    int WaivedSheets,
    int RecalculationsActive,
    int StreamSyncsActive,
    IReadOnlyList<SheetPeriodWaiverView> Waivers,
    bool CanWaive,
    int ReturnedNotNamed,
    int SubmittedNotNamed);

/// <summary>Запит «не подається».</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="DocumentSheetId">Рядок складу; <c>null</c> — увесь документ.</param>
/// <param name="PeriodKey">Період; <c>null</c> — усі періоди проєкту (весь рік).</param>
/// <param name="Reason">Причина; обов'язкова, до 400 символів.</param>
public sealed record CreateSheetWaiverRequest(long DocumentId, long? DocumentSheetId, int? PeriodKey, string Reason);

/// <summary>
/// ✎ project-window (план 12.12, етап 7, §10.1–10.2): готовність року до архіву й дія «не подається» (зняття аркуша з
/// очікування з причиною; скасовувана). Право — керування проєктом (<c>Project.Manage</c> у проєкті й грант
/// <c>Manage</c>), як у самої архівації.
/// </summary>
/// <remarks>
/// ⛔ Зняти з очікування можна лише НЕ поданий аркуш: поданий чи погоджений — відмова <c>409</c> з переліком. Знятий
/// аркуш не блокує архів і окремо лічиться у зведенні кампанії (не «прострочено»). Кожне зняття й повернення — запис
/// <c>aud.StructureChange</c> (<c>SheetPeriodWaiver</c> / <c>Waive</c>, <c>Revoke</c>).
/// </remarks>
public sealed class ArchiveReadinessHandlers(
    IPeriodStore periods,
    IArchiveReadinessStore store,
    IProjectWindowStore settings,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Тип сутності в журналі.</summary>
    public const string AuditEntityType = "SheetPeriodWaiver";

    /// <summary>Скільки аркушів перелічується у відповіді.</summary>
    public const int MaxListed = 200;

    /// <summary>
    /// ✎ fx-lifecycle-not-submitted-grouped (огляд #1257): аркуші одного документа з повернутими місяцями — той самий розрахунок
    /// готовності, що й <see cref="GetAsync"/>, лише документ. Документ без повернутого — порожній перелік.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ArchivePendingDocumentSheets> GetDocumentSheetsAsync(int projectId, long documentId, CancellationToken ct)
    {
        var profile = await RequireAsync(projectId, ct).ConfigureAwait(false);
        var (_, readiness) = await EvaluateAsync(projectId, ct).ConfigureAwait(false);
        var seen = await ArchiveSheetsSeen.ReadAsync(access, profile, [documentId], ct).ConfigureAwait(false);
        return SheetsOf(documentId, seen.Of([.. readiness.Returned.Where(s => s.DocumentId == documentId)]));
    }

    private async Task<(Project Project, ArchiveReadiness Readiness)> EvaluateAsync(int projectId, CancellationToken ct)
    {
        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw ProjectVisibility.NotFound(projectId);
        var now = clock.UtcNow;
        var window = await windowResolver.ResolveAsync(windowDefaults, ProjectWindowFacts.Of(project), ct).ConfigureAwait(false);

        // ⚠ Лише читання: зсув станів у пам'яті не зберігається (запит не має одиниці роботи зі збереженням).
        var open = project.Status == ProjectStatus.Active ? ProjectArchiving.AdvanceAndListOpen(project, now, window) : [];
        var data = await store.ReadAsync(projectId, now, ct).ConfigureAwait(false);
        store.DiscardChanges();
        return (project, ArchiveReadinessRule.Evaluate(new ArchiveReadinessFacts(now, window.EndsAtUtc, open, data)));
    }

    /// <summary>Готовність року.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ArchiveReadinessView> GetAsync(int projectId, CancellationToken ct)
    {
        var profile = await RequireAsync(projectId, ct).ConfigureAwait(false);
        var (project, readiness) = await EvaluateAsync(projectId, ct).ConfigureAwait(false);
        var waivers = await store.ListActiveWaiversAsync(projectId, ct).ConfigureAwait(false);
        var enabled = ProjectAutoArchiveRunner.ParseEnabled(
            await settings.ReadSettingAsync(ProjectAutoArchiveRunner.EnabledKey, ct).ConfigureAwait(false));

        // The right to archive does not mean seeing every sheet: a deny of a sheet is stronger. What may not be named is still counted, so that the
        // year never looks ready when it is not.
        var seen = await ArchiveSheetsSeen
            .ReadAsync(
                access, profile,
                [
                    .. readiness.Returned.Select(s => s.DocumentId),
                    .. readiness.SubmittedNotApproved.Select(s => s.DocumentId),
                    .. waivers.Select(w => w.DocumentId),
                ],
                ct)
            .ConfigureAwait(false);
        var returned = seen.Of(readiness.Returned);
        var submitted = seen.Of(readiness.SubmittedNotApproved);

        return new ArchiveReadinessView(
            projectId,
            project.Status.ToString(),
            readiness.IsReady,
            [.. readiness.Blockers(ArchiveMode.Manual).Select(b => b.ToString())],
            [.. readiness.Blockers(ArchiveMode.Automatic).Select(b => b.ToString())],
            enabled,
            readiness.WindowEndsAtUtc,
            readiness.WindowClosed,
            readiness.OpenPeriodKeys,
            readiness.DocumentReopenPeriodKeys,
            readiness.Returned.Count,
            [.. returned.Take(MaxListed).Select(ToView)],
            SummarizeByDocument(returned),
            readiness.SubmittedNotApproved.Count,
            [.. submitted.Take(MaxListed).Select(ToView)],
            readiness.WaivedSheets,
            readiness.RecalculationsActive,
            readiness.StreamSyncsActive,
            [.. waivers.Where(w => seen.Sees(w.DocumentId, w.SheetCode, w.PeriodKey))],
            project.Status != ProjectStatus.Archived && !project.IsArchiving,
            ReturnedNotNamed: readiness.Returned.Count - returned.Count,
            SubmittedNotNamed: readiness.SubmittedNotApproved.Count - submitted.Count);
    }

    /// <summary>«Не подається»: знімає аркуш (документ) з очікування за період (рік).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="request">Ціль і причина.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Документа (рядка складу) немає в проєкті чи він невидимий.</exception>
    /// <exception cref="ConcurrencyConflictException">
    /// Проєкт архівований; таке зняття вже є; серед охоплених аркушів є поданий чи погоджений.
    /// </exception>
    /// <exception cref="BusinessRuleException">Період не з проєкту; нічого знімати.</exception>
    public async Task<SheetPeriodWaiverView> CreateAsync(int projectId, CreateSheetWaiverRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await RequireAsync(projectId, ct).ConfigureAwait(false);

        // ⛔ Невидимий документ — 404, як відсутній (до стану й причини).
        await DocumentVisibility.RequireVisibleAsync(access, profile, request.DocumentId, ct).ConfigureAwait(false);
        var target = await store.FindTargetAsync(request.DocumentId, request.DocumentSheetId, ct).ConfigureAwait(false);
        if (target is null || target.ProjectId != projectId)
        {
            throw DocumentVisibility.NotFound(request.DocumentId);
        }

        if (request.DocumentSheetId is { } sheetId
            && (!target.SheetIncluded || !await SeesSheetAsync(projectId, request, sheetId, profile, ct).ConfigureAwait(false)))
        {
            throw new NotFoundException(
                ErrorCodes.DocumentNotFound,
                $"Sheet {sheetId} is not in document {request.DocumentId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.sheetNotInDocument",
                    ["documentSheetId"] = sheetId.ToString(CultureInfo.InvariantCulture),
                    ["documentId"] = request.DocumentId.ToString(CultureInfo.InvariantCulture),
                });
        }

        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw ProjectVisibility.NotFound(projectId);
        EnsureWritable(project);

        if (request.PeriodKey is { } key && project.Periods.All(p => p.PeriodKeyValue != key))
        {
            throw new BusinessRuleException(
                ErrorCodes.PeriodOutOfProject,
                $"Періоду {key} у проєкті {project.Code} немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0422.waiverPeriodNotInProject",
                    ["projectId"] = projectId,
                    ["periodKey"] = key.ToString(CultureInfo.InvariantCulture),
                    ["projectCode"] = project.Code,
                });
        }

        var now = clock.UtcNow;

        // Причина — доменна перевірка (422) до транзакції.
        var waiver = SheetPeriodWaiver.Create(
            request.DocumentId, request.DocumentSheetId, request.PeriodKey, request.Reason, profile.UserId, now);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            if (await store.ActiveWaiverExistsAsync(request.DocumentId, request.DocumentSheetId, request.PeriodKey, innerCt)
                    .ConfigureAwait(false))
            {
                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    "Цей аркуш за цей період уже знято з очікування.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0409.waiverExists",
                        ["document"] = target.BusinessKey,
                    });
            }

            var states = await store.DocumentSheetStatesAsync(projectId, request.DocumentId, innerCt).ConfigureAwait(false);
            var covered = states
                .Where(s => !s.NoWorkflow
                            && (request.DocumentSheetId is null || s.DocumentSheetId == request.DocumentSheetId)
                            && (request.PeriodKey is null || s.PeriodKey == request.PeriodKey))
                .ToList();
            if (covered.Count == 0)
            {
                throw new BusinessRuleException(
                    ErrorCodes.RequestInvalid,
                    "Серед охоплених аркушів немає жодного, що очікується.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-REQ-0422.waiverNothingToWaive",
                        ["document"] = target.BusinessKey,
                    });
            }

            // ⛔ §10.2: заборона зняття для поданого чи погодженого аркуша.
            var refused = covered
                .Where(s => s.Status is SheetPeriodStatus.SubmittedStatus or SheetPeriodStatus.ApprovedStatus)
                .OrderBy(s => s.PeriodKey).ThenBy(s => s.DocumentSheetId)
                .ToList();
            if (refused.Count > 0)
            {
                var seen = await ArchiveSheetsSeen.ReadAsync(access, profile, [request.DocumentId], innerCt).ConfigureAwait(false);
                var listed = seen.Of(refused).Take(ProjectArchiving.MaxListedSheets).ToList();
                var rest = ProjectArchiving.Rest(refused.Count - listed.Count, listed.Count);
                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    $"Поданий чи погоджений аркуш не знімається з очікування ({refused.Count}).",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0409.waiverSubmittedOrApproved",
                        ["count"] = refused.Count.ToString(CultureInfo.InvariantCulture),
                        ["sheets"] = string.Join(
                            ", ", listed.Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.SheetCode} ({s.PeriodKey})"))) + rest,
                        ["sheetNames"] = MessageNames.Compose(
                            listed.Select(s => s.SheetName),
                            language => string.Join(
                                ", ",
                                listed.Select(s => string.Create(
                                    CultureInfo.InvariantCulture, $"{MessageNames.Text(s.SheetName, language, s.SheetCode)} ({s.PeriodKey})"))) + rest),
                    });
            }

            store.Add(waiver);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    now,
                    TemplateVersionId: 0,
                    EntityType: AuditEntityType,
                    EntityId: waiver.Id,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: "Waive",
                    OldJson: null,
                    NewJson: JsonSerializer.Serialize(new
                    {
                        projectId,
                        documentId = waiver.DocumentId,
                        document = target.BusinessKey,
                        documentSheetId = waiver.DocumentSheetId,
                        periodKey = waiver.PeriodKeyValue,
                        sheets = covered.Count(s => s.IsDraftOrRejected),
                    }),
                    ChangeReason: waiver.Reason,
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var sheet = request.DocumentSheetId is null
            ? null
            : (await store.DocumentSheetStatesAsync(projectId, request.DocumentId, ct).ConfigureAwait(false))
                .FirstOrDefault(s => s.DocumentSheetId == request.DocumentSheetId);

        return new SheetPeriodWaiverView(
            waiver.Id, waiver.DocumentId, target.BusinessKey, waiver.DocumentSheetId, sheet?.SheetCode,
            sheet?.SheetName.Values ?? new Dictionary<string, string>(), sheet?.CopyOrdinal ?? 1, waiver.PeriodKeyValue,
            waiver.Reason, CreatedByName: null, waiver.CreatedAt);
    }

    /// <summary>Whether the person sees the sheet of a request: in the period asked for, or in any when the year is asked for or lacks that period.</summary>
    private async Task<bool> SeesSheetAsync(
        int projectId, CreateSheetWaiverRequest request, long documentSheetId, AccessProfile profile, CancellationToken ct)
    {
        var periodsOfSheet = (await store.DocumentSheetStatesAsync(projectId, request.DocumentId, ct).ConfigureAwait(false))
            .Where(s => s.DocumentSheetId == documentSheetId)
            .ToList();
        var asked = periodsOfSheet.Where(s => s.PeriodKey == request.PeriodKey).ToList();
        var seen = await ArchiveSheetsSeen.ReadAsync(access, profile, [request.DocumentId], ct).ConfigureAwait(false);
        return seen.Of(asked.Count > 0 ? asked : periodsOfSheet).Count > 0;
    }

    /// <summary>Скасовує зняття з очікування: аркуш знову очікується. Уже скасоване — нічого не робить.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="waiverId">Зняття.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task RevokeAsync(int projectId, int waiverId, CancellationToken ct)
    {
        var profile = await RequireAsync(projectId, ct).ConfigureAwait(false);

        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw ProjectVisibility.NotFound(projectId);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var waiver = await store.FindWaiverAsync(waiverId, innerCt).ConfigureAwait(false);
            var target = waiver is null
                ? null
                : await store.FindTargetAsync(waiver.DocumentId, null, innerCt).ConfigureAwait(false);
            if (waiver is null || target is null || target.ProjectId != projectId)
            {
                throw new NotFoundException(
                    ErrorCodes.DocumentNotFound,
                    $"Зняття з очікування {waiverId} у проєкті {projectId} немає.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-DOC-0404.waiverNotFound",
                        ["waiverId"] = waiverId.ToString(CultureInfo.InvariantCulture),
                    });
            }

            if (!waiver.IsActive)
            {
                return;
            }

            EnsureWritable(project);

            var now = clock.UtcNow;
            waiver.Revoke(now, profile.UserId);
            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    now,
                    TemplateVersionId: 0,
                    EntityType: AuditEntityType,
                    EntityId: waiver.Id,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: "Revoke",
                    OldJson: JsonSerializer.Serialize(new
                    {
                        projectId,
                        documentId = waiver.DocumentId,
                        document = target.BusinessKey,
                        documentSheetId = waiver.DocumentSheetId,
                        periodKey = waiver.PeriodKeyValue,
                        reason = waiver.Reason,
                    }),
                    NewJson: JsonSerializer.Serialize(new { revokedAt = waiver.RevokedAt }),
                    ChangeReason: StoredMessage.Encode(
                        "audit.reason.sheetWaiverRevoked", ("document", target.BusinessKey), ("reason", waiver.Reason)),
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task<AccessProfile> RequireAsync(int projectId, CancellationToken ct)
    {
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);

        // ⛔ Як в архівації (P-1201-LIMITS): перелік і зняття стосуються документів УСІХ власників.
        if (!profile.SeesDocumentsOf(projectId))
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Year readiness of project {projectId} is visible only to someone who sees all its documents.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.archiveNeedsViewAll",
                    ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                });
        }

        return profile;
    }

    private static void EnsureWritable(Project project)
    {
        if (project.Status == ProjectStatus.Archived || project.IsArchiving)
        {
            throw new ConcurrencyConflictException(
                "ECR-PRD-0409",
                $"Проєкт {project.Code} архівований: зняття з очікування не змінюються.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.projectArchivedWaiver",
                    ["projectCode"] = project.Code,
                });
        }
    }

    /// <summary>
    /// ✎ fx-lifecycle-not-submitted-grouped: рядок на кожен документ із повернутим (номер, потім Id) — лічильник і відхилені.
    /// </summary>
    /// <param name="sheets">Повернуті аркуші×періоди.</param>
    public static IReadOnlyList<ArchivePendingDocument> SummarizeByDocument(IEnumerable<SheetPeriodStatus> sheets)
    {
        ArgumentNullException.ThrowIfNull(sheets);

        return
        [
            .. sheets
                .GroupBy(s => (s.DocumentId, s.DocumentName))
                .OrderBy(g => g.Key.DocumentName, StringComparer.Ordinal).ThenBy(g => g.Key.DocumentId)
                .Select(g => new ArchivePendingDocument(
                    g.Key.DocumentId, g.Key.DocumentName, g.Count(), g.Count(s => s.Status == SheetPeriodStatus.RejectedStatus))),
        ];
    }

    /// <summary>
    /// Аркуші одного документа (код, копія, рядок складу) з повернутими місяцями за зростанням і відхиленими з них.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheets">Повернуті аркуші×періоди (усього проєкту — береться лише документ).</param>
    public static ArchivePendingDocumentSheets SheetsOf(long documentId, IEnumerable<SheetPeriodStatus> sheets)
    {
        ArgumentNullException.ThrowIfNull(sheets);

        var own = sheets.Where(s => s.DocumentId == documentId).ToList();
        return new ArchivePendingDocumentSheets(
            documentId,
            own.Count == 0 ? string.Empty : own[0].DocumentName,
            [
                .. own.GroupBy(s => s.DocumentSheetId)
                    .Select(sheet => sheet.ToList())
                    .OrderBy(x => x[0].SheetCode, StringComparer.Ordinal).ThenBy(x => x[0].CopyOrdinal).ThenBy(x => x[0].DocumentSheetId)
                    .Select(x => new ArchivePendingDocumentSheet(
                        x[0].DocumentSheetId,
                        x[0].SheetCode,
                        x[0].SheetName.Values,
                        x[0].CopyOrdinal,
                        [.. x.Select(s => s.PeriodKey).Distinct().Order()],
                        [.. x.Where(s => s.Status == SheetPeriodStatus.RejectedStatus).Select(s => s.PeriodKey).Distinct().Order()])),
            ]);
    }

    private static ArchivePendingSheet ToView(SheetPeriodStatus s)
        => new(
            s.DocumentId,
            s.DocumentName,
            s.DocumentSheetId,
            s.SheetCode,
            s.SheetName.Values,
            s.CopyOrdinal,
            s.PeriodKey,
            s.Status switch
            {
                SheetPeriodStatus.SubmittedStatus => "Submitted",
                SheetPeriodStatus.RejectedStatus => "Rejected",
                _ => "Draft",
            });
}
