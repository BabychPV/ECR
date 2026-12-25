using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;

namespace Ecr.Application.Projects;

/// <summary>Попередній перегляд видалення проєкту з даними — що зникне і що заважає.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Code">Код (людина набирає його для підтвердження).</param>
/// <param name="Status">Стан.</param>
/// <param name="Documents">Документи з ключами й кількістю комірок.</param>
/// <param name="Counts">Кількості рядків.</param>
/// <param name="DataMonths">Місяці з даними (<c>yyyyMM</c>).</param>
/// <param name="ArchivedPeriodKeys">Заархівовані періоди (B69) — видалення заборонене.</param>
/// <param name="Dependants">Документи інших проєктів, що читають цей (B80) — видалення заборонене.</param>
/// <param name="EventMaps">Документи ЦЬОГО проєкту з мапами подій джерела — прибрати в Sources (✎ R3 C2-b).</param>
/// <param name="ApprovedMonths">Періоди із затвердженими аркушами — видаляються без повернення (C2-f, у журнал).</param>
/// <param name="Warnings">Попередження без блокування (<see cref="ProjectPurgeWarnings"/>): рішення за людиною.</param>
/// <param name="Blocker">
/// Чому видалити не можна: <c>null</c> — можна; інакше ключ каталогу причини (той самий, що у відмові 409).
/// </param>
/// <param name="Incomplete">
/// ✎ b29 AC-5: попереднє видалення проєкту порціями обірвалось — видалено N з M документів; повторне видалення продовжить.
/// <c>null</c> — видалення не починалось (або завершене).
/// </param>
/// <param name="CalcSubjectStreams">
/// ✎ integ-calc-pi-1 (review MED-3): потоки розрахунку, привʼязані до проєкту — їхні звʼязки з проєктом видаляються разом із
/// ним (потік лишається); не блокує.
/// </param>
public sealed record ProjectPurgePreviewDto(
    int ProjectId,
    string Code,
    string Status,
    IReadOnlyList<ProjectPurgeDocument> Documents,
    ProjectPurgeCounts Counts,
    IReadOnlyList<int> DataMonths,
    IReadOnlyList<int> ArchivedPeriodKeys,
    IReadOnlyList<ProjectPurgeDependant> Dependants,
    IReadOnlyList<ProjectPurgeDependant> EventMaps,
    IReadOnlyList<int> ApprovedMonths,
    IReadOnlyList<string> Warnings,
    string? Blocker,
    ProjectPurgeProgress? Incomplete = null,
    IReadOnlyList<string>? CalcSubjectStreams = null)
{
    /// <summary>
    /// ✎ project-window (етап 4, §7.8; рішення 16-B): дані потоків розрахунку за місяці цього проєкту, що видаляються разом
    /// із ним (рядки, запуски, результати, розбіжності, стани місяців; довідкові потоки не чіпаються) і записи
    /// «рік → проєкт-джерело» на цей проєкт; <c>null</c> — немає що показати.
    /// </summary>
    public ProjectPurgeStreamCounts? CalcSubjectStreamData { get; init; }
}

/// <summary>Тіло запиту видалення проєкту з даними.</summary>
/// <param name="Code">Код проєкту, набраний людиною (має збігтися точно).</param>
/// <param name="Reason">Причина (обов'язкова; іде в журнал безпеки).</param>
public sealed record PurgeProjectRequest(string? Code, string? Reason);

/// <summary>
/// ✎ 25.11: видалення НЕ-чернетки проєкту з усіма даними (людина: видалити активні HSE401_2026, TEST_COORD_2026,
/// HSE400_GOLD через інтерфейс; доти Lifecycle → «Delete draft project…» пускав лише порожню чернетку).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Право — НОВЕ <see cref="Permission"/> (<c>Project.DeleteWithData</c>), глобальне (<c>PermissionScopes.Global</c>)
/// і НЕ небезпечне за прапорцем: з вбудованих ролей його бере лише <c>SystemAdministrator</c> шаблоном <c>%</c>
/// (прецедент — <c>Calculation.RecalculateApprovedDependents</c>, B80 N5). Чому не <c>Project.Manage</c>: його мають
/// <c>PeriodAdministrator</c> і ролі з областю проєкту — незворотне стирання чужої роботи не має йти з правом «керувати
/// календарем». Чому не прапорець «небезпечне»: такі права сід не дає ЖОДНІЙ вбудованій ролі, тобто адміністратор не
/// мав би права без окремої ручної дії, а людина просила саме «SystemAdministrator». Глобальне — бо роль з областю
/// («адміністратор лише проєкту A») не має знищувати проєкт цілком.
/// </para>
/// <para>
/// ⛔ Відмови (409 <c>ECR-PRD-0409</c>, ключ причини): архівований проєкт, архівація, що триває, або період, дані якого
/// в архіві (<c>purgeArchived</c>, B69 «архів незмінний»); документ іншого проєкту читає цей (<c>purgeHasDependants</c>,
/// B80: Land читає затверджені місяці HSE400; мапа подій джерела). Перелік залежних — у подробицях відмови й у
/// попередньому перегляді.
/// </para>
/// <para>
/// ⚠ Підтвердження — код проєкту, набраний точно, і обов'язкова причина (422 <c>ECR-PRD-0422</c>). Усе в ОДНІЙ
/// транзакції: структура кожного документа виключно (той самий замок, що й у видаленні документа), факти під
/// <c>UPDLOCK</c>, видалення, запис журналу безпеки з причиною й підсумком, журнал змін, рядок проєкту.
/// </para>
/// </remarks>
public sealed class PurgeProjectHandler(
    IProjectPurgeStore purge,
    ISheetEditGate structureGate,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IProjectStore projects)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.DeleteWithData";

    /// <summary>Подія журналу безпеки.</summary>
    public const string DeletedEventType = "ProjectDeletedWithData";

    /// <summary>Найдовша причина.</summary>
    public const int MaxReasonLength = 500;

    /// <summary>Ключ відмови «архів».</summary>
    public const string ArchivedKey = "err.ECR-PRD-0409.purgeArchived";

    /// <summary>Ключ відмови «є залежні».</summary>
    public const string DependantsKey = "err.ECR-PRD-0409.purgeHasDependants";

    /// <summary>P-1201-LIMITS: є залежні, зокрема невидимі викликачеві, — без кількості.</summary>
    public const string DependantsHiddenKey = "err.ECR-PRD-0409.purgeHasDependantsHidden";

    /// <summary>
    /// ✎ R3 C2-b: ключ відмови «у документів ЦЬОГО проєкту є мапи подій джерела» — окремо від «читають інші проєкти»:
    /// інший шлях виходу (прибрати мапи в Sources), інший текст.
    /// </summary>
    public const string EventMapKey = "err.ECR-PRD-0409.purgeHasEventMap";

    /// <summary>✎ R3 C2-e: ключ відмови «проєкт змінився під час видалення» (новий документ тощо) — 409, не 500.</summary>
    public const string ConcurrentChangeKey = "err.ECR-PRD-0409.purgeConcurrentChange";

    /// <summary>
    /// ✎ b29 AC-5 (P-1202-PURGE-PORTIONS): ключ відмови «видалення не завершено: видалено {deleted} з {total} документів» —
    /// порція чи завершальна транзакція зламалась; уже видалене лишилось видаленим, повторне видалення продовжить.
    /// </summary>
    public const string IncompleteKey = "err.ECR-PRD-0409.purgeIncomplete";

    /// <summary>Попередній перегляд.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права.</exception>
    /// <exception cref="NotFoundException">Проєкту немає або він невидимий.</exception>
    public async Task<ProjectPurgePreviewDto> PreviewAsync(int projectId, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        ProjectVisibility.RequireVisible(profile, projectId);

        var facts = await purge.ReadFactsAsync(projectId, lockForDelete: false, ct).ConfigureAwait(false)
                    ?? throw ProjectVisibility.NotFound(projectId);

        // ✎ b27 (P-1201-LIMITS, AC-2): перегляд — за тим самим правилом, що й відмова: невидимих викликачеві залежних і
        // документів з мапами подій не названо й не пораховано; є невидимі — причина «приховані», без кількості.
        var dependants = await VisibleAsync(profile, facts.Dependants, ct).ConfigureAwait(false);
        var eventMaps = await VisibleAsync(profile, facts.EventMaps, ct).ConfigureAwait(false);
        var blocker = BlockerKey(facts);
        if (blocker == DependantsKey && dependants.Count < facts.Dependants.Count)
        {
            blocker = DependantsHiddenKey;
        }

        return new ProjectPurgePreviewDto(
            projectId,
            facts.Code,
            facts.Status.ToString(),
            facts.Documents,
            facts.Counts,
            facts.DataMonths,
            facts.ArchivedPeriodKeys,
            dependants,
            eventMaps,
            facts.ApprovedMonths,
            facts.Warnings,
            blocker,
            facts.Incomplete,
            facts.CalcSubjectStreams ?? [])
        {
            CalcSubjectStreamData = facts.CalcSubjectStreamData,
        };
    }

    /// <summary>Видаляє проєкт з усіма даними.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="request">Код і причина.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права.</exception>
    /// <exception cref="NotFoundException">Проєкту немає або він невидимий.</exception>
    /// <exception cref="DomainException">422: код не збігся або причини немає.</exception>
    /// <exception cref="ConcurrencyConflictException">409: архів або залежні.</exception>
    public async Task HandleAsync(int projectId, PurgeProjectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        ProjectVisibility.RequireVisible(profile, projectId);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot delete a project.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length == 0 || reason.Length > MaxReasonLength)
        {
            throw new DomainException(
                "ECR-PRD-0422",
                reason.Length == 0 ? "Причина видалення проєкту обов'язкова." : $"The reason is longer than {MaxReasonLength} characters.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0422.purgeReasonRequired",
                    ["maxLength"] = MaxReasonLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        // ✎ b29 (project-delete-large): проєкт, що не вміщається в одну порцію, видаляється ПОРЦІЯМИ — див. PurgePortionedAsync.
        ProjectPurgeFacts? portioned = null;
        ProjectPurgeProgress? start = null;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var facts = await purge.ReadFactsAsync(projectId, lockForDelete: true, innerCt).ConfigureAwait(false)
                        ?? throw ProjectVisibility.NotFound(projectId);

            // ⛔ Код — точний збіг (з урахуванням регістру): саме він стоїть у заголовку діалогу.
            if (!string.Equals(request.Code?.Trim(), facts.Code, StringComparison.Ordinal))
            {
                throw new DomainException(
                    "ECR-PRD-0422",
                    $"Набраний код не збігається з кодом проєкту {facts.Code}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0422.purgeCodeMismatch",
                        ["code"] = facts.Code,
                    });
            }

            Refuse(
                projectId, facts, await VisibleAsync(profile, facts.Dependants, innerCt).ConfigureAwait(false),
                await VisibleAsync(profile, facts.EventMaps, innerCt).ConfigureAwait(false));

            if (Portions(facts.Documents).Count > 1)
            {
                // Перевірки пройдено; ця транзакція нічого не видаляла — порції ідуть кожна у СВОЇЙ транзакції.
                // ✎ AC-5: маркер «видалення не завершено» ставиться ДО першої порції (повтор після збою зберігає початкове total).
                var remaining = facts.Documents.Count;
                var total = facts.Incomplete is { } previous ? Math.Max(previous.Total, previous.Deleted + remaining) : remaining;
                start = new ProjectPurgeProgress(total - remaining, total);
                await purge.MarkPurgeIncompleteAsync(projectId, start, innerCt).ConfigureAwait(false);
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
                portioned = facts;
                return;
            }

            // ⛔ Структура кожного документа — ВИНЯТКОВО, як у видаленні документа (X8-05): запис, що вже в транзакції,
            // або завершується до видалення (і зникає разом із рештою), або чекає й бачить 404.
            foreach (var document in facts.Documents.OrderBy(d => d.DocumentId))
            {
                await structureGate.EnterStructureAsync(document.DocumentId, exclusive: true, innerCt).ConfigureAwait(false);
            }

            var documentIds = facts.Documents.Select(d => d.DocumentId).Order().ToList();
            var result = await purge.PurgeAsync(projectId, documentIds, innerCt).ConfigureAwait(false);

            // ⛔ Журнал — у тій самій транзакції (F2-03): збій між видаленням і записом не лишає стирання без сліду.
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    DeletedEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        projectId,
                        code = facts.Code,
                        status = facts.Status.ToString(),
                        reason,
                        cells = result.Cells,
                        counts = facts.Counts,
                        // ✎ project-window (§7.8): дані потоків розрахунку за місяці проєкту, видалені разом із ним.
                        calcSubjectStreamData = facts.CalcSubjectStreamData,
                        months = facts.DataMonths,
                        // ✎ R3 C2-f: затверджені місяці видаляються БЕЗ повернення (рішення людини «просто відкрий місяця і
                        // видали» прочитане як дозвіл на видалення неархівних даних) — у журналі видно, які саме.
                        approvedMonthsDeletedWithoutReopen = facts.ApprovedMonths,
                        // ✎ R3 C2-d: задачі документів проєкту — у черзі скасовано, виконуваним поставлено запит скасування.
                        cancelledJobs = result.CancelledJobs,
                        warnings = facts.Warnings,
                        documents = facts.Documents.Select(d => new { d.DocumentId, d.BusinessKey, d.TemplateCode, d.Cells }),
                    }),
                    userId,
                    currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow,
                    TemplateVersionId: facts.TemplateVersionId,
                    EntityType: DeleteProjectHandler.AuditEntityType,
                    EntityId: projectId,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: DeleteProjectHandler.AuditOperation,
                    OldJson: JsonSerializer.Serialize(new { code = facts.Code, status = facts.Status.ToString(), documents = documentIds.Count }),
                    NewJson: null,
                    ChangeReason: reason,
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            // ✎ project-window (рішення власника 14.12): проєкт зникає й з областей дії ролей — та сама транзакція.
            await ProjectRoleScopeCleanup
                .RunAsync(projects, audit, projectId, clock.UtcNow, userId, currentUser.CorrelationId, innerCt)
                .ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        if (portioned is not null && start is not null)
        {
            await PurgePortionedAsync(projectId, reason, userId, portioned, start, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Бюджет комірок однієї порції. Виміряно (<c>ProjectPurgeLargeTests</c>, 02.12, машина під навантаженням): 200 документів,
    /// 273 600 комірок — однією транзакцією 22,0 с (≈80 мс на 1000 комірок, 110 мс на документ), і ВСІ 200 документів під
    /// виключним блокуванням структури до кінця; порціями — 8 порцій по ≤ 34 200 комірок, найдовша транзакція 3,3 с.
    /// Час пропорційний комірках, тож 100 тис. комірок ≈ 8 с блокування однієї порції. Live-копія документа Land (8,2 с на одному
    /// документі, AC-4 project-delete) показує, що на живих обсягах однією транзакцією було б значно довше за 30 с.
    /// </summary>
    public const long PortionCellBudget = 100_000;

    /// <summary>Найбільше документів в одній порції (порожні документи не мають вартості в комірках).</summary>
    public const int PortionMaxDocuments = 25;

    /// <summary>Подія журналу безпеки — порція документів, видалена в окремій транзакції.</summary>
    public const string PortionEventType = "ProjectDocumentsDeletedWithData";

    /// <summary>
    /// Розбиває документи на порції за бюджетом комірок: документ більший за бюджет — порція з одного документа; кожна
    /// порція не більша за <see cref="PortionMaxDocuments"/>. Один документ не ділиться (це одиниця блокування).
    /// </summary>
    /// <param name="documents">Документи проєкту.</param>
    /// <returns>Порції в порядку ідентифікаторів; порожній проєкт — одна порожня порція не створюється.</returns>
    public static IReadOnlyList<IReadOnlyList<ProjectPurgeDocument>> Portions(IReadOnlyList<ProjectPurgeDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);

        var result = new List<IReadOnlyList<ProjectPurgeDocument>>();
        var current = new List<ProjectPurgeDocument>();
        long cells = 0;
        foreach (var document in documents.OrderBy(d => d.DocumentId))
        {
            if (current.Count > 0 && (cells + document.Cells > PortionCellBudget || current.Count >= PortionMaxDocuments))
            {
                result.Add(current);
                current = [];
                cells = 0;
            }

            current.Add(document);
            cells += document.Cells;
        }

        if (current.Count > 0)
        {
            result.Add(current);
        }

        return result;
    }

    /// <summary>
    /// ✎ b29: видалення великого проєкту порціями. Кожна порція — своя транзакція (структура документів порції виключно,
    /// видалення, запис журналу безпеки <see cref="PortionEventType"/>); останньою — транзакція з прогонами проєкту, рядком
    /// проєкту й підсумковим записом.
    /// </summary>
    /// <remarks>
    /// ⛔ Це змінює гарантію «усе або нічого» для ВЕЛИКОГО проєкту (мале видаляється як і раніше однією транзакцією): збій
    /// посередині лишає проєкт без вже видалених документів, кожне видалення має свій запис журналу, а повторний запуск
    /// (код і причина вводяться знову) читає факти заново й ПРОДОВЖУЄ з документів, що лишились. Блокування документів
    /// тримається на порцію, а не на весь проєкт.
    /// </remarks>
    private async Task PurgePortionedAsync(
        int projectId, string reason, int userId, ProjectPurgeFacts first, ProjectPurgeProgress start, CancellationToken ct)
    {
        var done = start.Deleted;
        try
        {
            await PurgePortionsCoreAsync(projectId, reason, userId, first, start, n => done = n, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // ✎ b29 AC-5 (рішення людини 02.12: «якщо щось відбулося не так, користувач має про це знати і потім продовжити»):
            // збій посередині — НЕ загальна 500, а 409 «видалення не завершено: видалено N з M документів». Маркер у проєкті
            // (зафіксований разом з останньою вдалою порцією) лишає проєкт у переліку позначеним; повторне видалення продовжить.
            throw new ConcurrencyConflictException(
                "ECR-PRD-0409",
                $"Видалення проєкту {first.Code} не завершено: видалено {done} з {start.Total} документів ({ex.GetType().Name}: {ex.Message}). Повторіть — видалення продовжиться.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = IncompleteKey,
                    ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                    ["code"] = first.Code,
                    ["deleted"] = done.ToString(CultureInfo.InvariantCulture),
                    ["total"] = start.Total.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    private async Task PurgePortionsCoreAsync(
        int projectId, string reason, int userId, ProjectPurgeFacts first, ProjectPurgeProgress start,
        Action<int> reportDeleted, CancellationToken ct)
    {
        var portions = Portions(first.Documents);
        var deleted = start.Deleted;
        long cells = 0;
        var cancelledJobs = 0;
        var index = 0;
        foreach (var portion in portions)
        {
            index++;
            var number = index;
            await uow.ExecuteInTransactionAsync(async innerCt =>
            {
                await purge.LockProjectAsync(projectId, innerCt).ConfigureAwait(false);
                foreach (var document in portion.OrderBy(d => d.DocumentId))
                {
                    await structureGate.EnterStructureAsync(document.DocumentId, exclusive: true, innerCt).ConfigureAwait(false);
                }

                var result = await purge
                    .PurgeDocumentsAsync(projectId, [.. portion.Select(d => d.DocumentId).Order()], innerCt)
                    .ConfigureAwait(false);
                cells += result.Cells;
                cancelledJobs += result.CancelledJobs;

                // ✎ AC-5: лічильник — у ТІЙ САМІЙ транзакції, що й видалення порції: відкат порції відкочує й лічильник.
                await purge.MarkPurgeIncompleteAsync(
                    projectId, new ProjectPurgeProgress(deleted + portion.Count, start.Total), innerCt).ConfigureAwait(false);

                await audit.WriteSecurityEventAsync(
                    new SecurityEventRecord(
                        clock.UtcNow,
                        PortionEventType,
                        TargetUserId: null,
                        TargetRoleId: null,
                        JsonSerializer.Serialize(new
                        {
                            projectId,
                            code = first.Code,
                            reason,
                            portion = number,
                            portions = portions.Count,
                            cells = result.Cells,
                            cancelledJobs = result.CancelledJobs,
                            documents = portion.Select(d => new { d.DocumentId, d.BusinessKey, d.TemplateCode, d.Cells }),
                        }),
                        userId,
                        currentUser.CorrelationId),
                    innerCt).ConfigureAwait(false);

                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);

            deleted += portion.Count;
            reportDeleted(deleted);
        }

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var facts = await purge.ReadFactsAsync(projectId, lockForDelete: true, innerCt).ConfigureAwait(false)
                        ?? throw ProjectVisibility.NotFound(projectId);

            // Документ, що з'явився між порціями, — зміна під час видалення (409); повторний запуск видалить і його.
            if (facts.Documents.Count > 0)
            {
                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    $"Проєкт {projectId} змінився під час видалення: з'явились документи ({facts.Documents.Count}). Повторіть — видалення продовжиться.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = ConcurrentChangeKey,
                        ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                    });
            }

            await purge.PurgeProjectRowsAsync(projectId, innerCt).ConfigureAwait(false);

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    DeletedEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        projectId,
                        code = first.Code,
                        status = first.Status.ToString(),
                        reason,
                        cells,
                        counts = first.Counts,
                        calcSubjectStreamData = first.CalcSubjectStreamData,
                        months = first.DataMonths,
                        approvedMonthsDeletedWithoutReopen = first.ApprovedMonths,
                        cancelledJobs,
                        warnings = first.Warnings,
                        portions = portions.Count,
                        documents = first.Documents.Select(d => new { d.DocumentId, d.BusinessKey, d.TemplateCode, d.Cells }),
                    }),
                    userId,
                    currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow,
                    TemplateVersionId: facts.TemplateVersionId,
                    EntityType: DeleteProjectHandler.AuditEntityType,
                    EntityId: projectId,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: DeleteProjectHandler.AuditOperation,
                    OldJson: JsonSerializer.Serialize(new { code = first.Code, status = first.Status.ToString(), documents = first.Documents.Count }),
                    NewJson: null,
                    ChangeReason: reason,
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            // ✎ project-window (рішення власника 14.12): проєкт зникає й з областей дії ролей — та сама транзакція.
            await ProjectRoleScopeCleanup
                .RunAsync(projects, audit, projectId, clock.UtcNow, userId, currentUser.CorrelationId, innerCt)
                .ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Ключ причини, чому видалити не можна; <c>null</c> — можна.</summary>
    /// <param name="facts">Факти.</param>
    public static string? BlockerKey(ProjectPurgeFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (facts.Status == ProjectStatus.Archived || facts.IsArchiving || facts.ArchivedPeriodKeys.Count > 0)
        {
            return ArchivedKey;
        }

        if (facts.EventMaps.Count > 0)
        {
            return EventMapKey;
        }

        return facts.Dependants.Count > 0 ? DependantsKey : null;
    }

    private async Task<IReadOnlyList<ProjectPurgeDependant>> VisibleAsync(
        AccessProfile profile, IReadOnlyList<ProjectPurgeDependant> dependants, CancellationToken ct)
    {
        var visible = new List<ProjectPurgeDependant>();
        foreach (var dependant in dependants)
        {
            if ((await access.CanReadDocumentAsync(profile, dependant.DocumentId, ct).ConfigureAwait(false)).IsAllowed)
            {
                visible.Add(dependant);
            }
        }

        return visible;
    }

    /// <summary>Відмова 409, якщо видалити не можна; подробиці називають архівні періоди чи залежні документи.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="facts">Факти.</param>
    /// <param name="visible">Залежні, яких викликач бачить.</param>
    /// <param name="visibleEventMaps">Документи з мапами подій, яких викликач бачить; <c>null</c> — усі (тести, ручні виклики).</param>
    public static void Refuse(
        int projectId, ProjectPurgeFacts facts, IReadOnlyList<ProjectPurgeDependant> visible,
        IReadOnlyList<ProjectPurgeDependant>? visibleEventMaps = null)
    {
        ArgumentNullException.ThrowIfNull(facts);
        visibleEventMaps ??= facts.EventMaps;

        var key = BlockerKey(facts);
        if (key is null)
        {
            return;
        }

        var id = projectId.ToString(CultureInfo.InvariantCulture);
        if (key == ArchivedKey)
        {
            throw new ConcurrencyConflictException(
                "ECR-PRD-0409",
                $"Проєкт {facts.Code}: дані в архіві (B69) — архів незмінний, видалення заборонене.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = ArchivedKey,
                    ["projectId"] = id,
                    ["code"] = facts.Code,
                    ["status"] = facts.Status.ToString(),
                    ["periods"] = string.Join(", ", facts.ArchivedPeriodKeys.Select(k => k.ToString(CultureInfo.InvariantCulture))),
                });
        }

        if (key == EventMapKey)
        {
            throw new ConcurrencyConflictException(
                "ECR-PRD-0409",
                $"Документи проєкту {facts.Code} мають мапи подій джерела ({visibleEventMaps.Count}): спершу приберіть їх у Sources.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = EventMapKey,
                    ["projectId"] = id,
                    ["code"] = facts.Code,
                    // ✎ b27 (AC-2): лише документи, які викликач бачить, — і їх кількість.
                    ["count"] = visibleEventMaps.Count.ToString(CultureInfo.InvariantCulture),
                    ["documents"] = string.Join(", ", visibleEventMaps.Select(d => d.BusinessKey)),
                });
        }

        // P-1201-LIMITS: кількість — лише коли видно всіх залежних; інакше названо тільки видимих.
        var seesAll = visible.Count == facts.Dependants.Count;
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = seesAll ? DependantsKey : DependantsHiddenKey,
            ["projectId"] = id,
            ["code"] = facts.Code,
            ["dependants"] = visible.Count == 0 ? "—" : string.Join(", ", visible.Select(d => $"{d.ProjectCode}/{d.BusinessKey}")),
        };
        if (seesAll)
        {
            details["count"] = facts.Dependants.Count.ToString(CultureInfo.InvariantCulture);
        }

        throw new ConcurrencyConflictException(
            "ECR-PRD-0409", $"Project {facts.Code} is read by documents of other projects: remove the dependency first.", details);
    }
}
