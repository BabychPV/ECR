using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Documents;

/// <summary>Попередній перегляд видалення документа з даними — що зникне і що заважає.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Його проєкт (лишається).</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="Code">Ключ документа (людина набирає його для підтвердження).</param>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="Counts">Кількості рядків.</param>
/// <param name="DataMonths">Місяці з даними (<c>yyyyMM</c>).</param>
/// <param name="ArchivedPeriodKeys">Заархівовані періоди (B69) — видалення заборонене.</param>
/// <param name="Dependants">Інші документи, що читають цей (B80) — видалення заборонене.</param>
/// <param name="EventMaps">Мапи подій джерела на документ — прибрати в Sources.</param>
/// <param name="ApprovedMonths">Періоди із затвердженими аркушами — видаляються без повернення (у журнал).</param>
/// <param name="Blocker">Чому видалити не можна: <c>null</c> — можна; інакше ключ каталогу причини (той самий, що у 409).</param>
public sealed record DocumentPurgePreviewDto(
    long DocumentId,
    int ProjectId,
    string ProjectCode,
    string Code,
    string? TemplateCode,
    DocumentPurgeCounts Counts,
    IReadOnlyList<int> DataMonths,
    IReadOnlyList<int> ArchivedPeriodKeys,
    IReadOnlyList<ProjectPurgeDependant> Dependants,
    IReadOnlyList<ProjectPurgeDependant> EventMaps,
    IReadOnlyList<int> ApprovedMonths,
    string? Blocker);

/// <summary>Тіло запиту видалення документа з даними.</summary>
/// <param name="Code">Ключ документа, набраний людиною (має збігтися точно).</param>
/// <param name="Reason">Причина (обов'язкова; іде в журнал безпеки).</param>
public sealed record PurgeDocumentRequest(string? Code, string? Reason);

/// <summary>
/// ✎ 29.11 (картка document-purge): видалення документа БУДЬ-ЯКОГО стану з усіма даними — дзеркало
/// <see cref="PurgeProjectHandler"/> для одного документа. Доти продукт видаляв лише чернетку
/// (<see cref="DeleteDocumentHandler"/>: погоджений → 409), а purge був лише для проєкту цілком.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Право — те саме <see cref="PurgeProjectHandler.Permission"/> (<c>Project.DeleteWithData</c>, глобальне, з вбудованих
/// ролей лише <c>SystemAdministrator</c>): незворотне стирання чужої погодженої роботи — та сама довіра, що й для проєкту.
/// Невидимий документ — 404, як неіснуючий.
/// </para>
/// <para>
/// ⛔ Відмови (409 <c>ECR-DOC-0409</c>): архівований проєкт, архівація, що триває, або період, дані якого в архіві
/// (<c>purgeArchived</c>, B69); мапа подій джерела на документ (<c>purgeHasEventMap</c>); інший документ — будь-якого
/// проєкту, ЗОКРЕМА того самого — читає цей (<c>purgeHasDependants</c>, B80).
/// </para>
/// <para>
/// ⚠ Підтвердження — ключ документа, набраний точно, і обов'язкова причина (422 <c>ECR-DOC-0422</c>). Усе в ОДНІЙ
/// транзакції: структура документа виключно першою дією (той самий замок, що й у видаленні чернетки), факти під
/// <c>UPDLOCK</c>, видалення, запис журналу безпеки <see cref="DeletedEventType"/> з причиною й підсумком.
/// </para>
/// </remarks>
public sealed class PurgeDocumentHandler(
    IDocumentPurgeStore purge,
    ISheetEditGate structureGate,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Право (спільне з видаленням проєкту з даними).</summary>
    public const string Permission = PurgeProjectHandler.Permission;

    /// <summary>Подія журналу безпеки.</summary>
    public const string DeletedEventType = "DocumentDeletedWithData";

    /// <summary>Найдовша причина.</summary>
    public const int MaxReasonLength = PurgeProjectHandler.MaxReasonLength;

    /// <summary>Ключ відмови «архів».</summary>
    public const string ArchivedKey = "err.ECR-DOC-0409.purgeArchived";

    /// <summary>Ключ відмови «є залежні».</summary>
    public const string DependantsKey = "err.ECR-DOC-0409.purgeHasDependants";

    /// <summary>P-1201-LIMITS: є залежні, зокрема невидимі викликачеві, — без кількості.</summary>
    public const string DependantsHiddenKey = "err.ECR-DOC-0409.purgeHasDependantsHidden";

    /// <summary>Ключ відмови «мапа подій джерела».</summary>
    public const string EventMapKey = "err.ECR-DOC-0409.purgeHasEventMap";

    /// <summary>Ключ відмови «документ змінився під час видалення» — 409, не 500.</summary>
    public const string ConcurrentChangeKey = "err.ECR-DOC-0409.purgeConcurrentChange";

    /// <summary>Попередній перегляд.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права.</exception>
    /// <exception cref="NotFoundException">Документа немає або він невидимий.</exception>
    public async Task<DocumentPurgePreviewDto> PreviewAsync(long documentId, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var facts = await purge.ReadFactsAsync(documentId, lockForDelete: false, ct).ConfigureAwait(false);
        if (facts is null || !ProjectVisibility.IsVisible(profile, facts.ProjectId))
        {
            throw NotFound(documentId);
        }

        // ✎ b27 (P-1201-LIMITS, AC-2): перегляд — за тим самим правилом, що й відмова: невидимих викликачеві залежних і
        // документів з мапами подій не названо й не пораховано; є невидимі — причина «приховані», без кількості.
        var dependants = await VisibleAsync(profile, facts.Dependants, ct).ConfigureAwait(false);
        var eventMaps = await VisibleAsync(profile, facts.EventMaps, ct).ConfigureAwait(false);
        var blocker = BlockerKey(facts);
        if (blocker == DependantsKey && dependants.Count < facts.Dependants.Count)
        {
            blocker = DependantsHiddenKey;
        }

        return new DocumentPurgePreviewDto(
            documentId,
            facts.ProjectId,
            facts.ProjectCode,
            facts.Code,
            facts.TemplateCode,
            facts.Counts,
            facts.DataMonths,
            facts.ArchivedPeriodKeys,
            dependants,
            eventMaps,
            facts.ApprovedMonths,
            blocker);
    }

    /// <summary>Видаляє документ з усіма даними.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="request">Ключ і причина.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права.</exception>
    /// <exception cref="NotFoundException">Документа немає або він невидимий.</exception>
    /// <exception cref="DomainException">422: ключ не збігся або причини немає.</exception>
    /// <exception cref="ConcurrencyConflictException">409: архів, мапа подій або залежні.</exception>
    public async Task HandleAsync(long documentId, PurgeDocumentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot delete a document.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length == 0 || reason.Length > MaxReasonLength)
        {
            throw new DomainException(
                ErrorCodes.DocumentCompositionInvalid,
                reason.Length == 0 ? "Причина видалення документа обов'язкова." : $"The reason is longer than {MaxReasonLength} characters.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0422.purgeReasonRequired",
                    ["maxLength"] = MaxReasonLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // The project before the structure, as in a move of the project. Until the structure is free (its wait has a limit), others who want
            // the project wait too, as they do for a move.
            await purge.LockProjectOfAsync(documentId, innerCt).ConfigureAwait(false);

            // ⛔ X8-05: структура документа — ВИНЯТКОВО й перед рештою (порядок `doc-structure` → решта, як у всіх писарів).
            if (await structureGate.EnterStructureAsync(documentId, exclusive: true, innerCt).ConfigureAwait(false) is null)
            {
                throw NotFound(documentId);
            }

            var facts = await purge.ReadFactsAsync(documentId, lockForDelete: true, innerCt).ConfigureAwait(false);
            if (facts is null || !ProjectVisibility.IsVisible(profile, facts.ProjectId))
            {
                throw NotFound(documentId);
            }

            // ⛔ Ключ — точний збіг (з урахуванням регістру): саме він стоїть у заголовку діалогу.
            if (!string.Equals(request.Code?.Trim(), facts.Code, StringComparison.Ordinal))
            {
                throw new DomainException(
                    ErrorCodes.DocumentCompositionInvalid,
                    $"Набраний код не збігається з ключем документа {facts.Code}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-DOC-0422.purgeCodeMismatch",
                        ["code"] = facts.Code,
                    });
            }

            Refuse(documentId, facts, await VisibleAsync(profile, facts.Dependants, innerCt).ConfigureAwait(false));

            var result = await purge.PurgeAsync(documentId, innerCt).ConfigureAwait(false);

            // ⛔ Журнал — у тій самій транзакції (F2-03): збій між видаленням і записом не лишає стирання без сліду.
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    DeletedEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        documentId,
                        projectId = facts.ProjectId,
                        projectCode = facts.ProjectCode,
                        businessKey = facts.Code,
                        templateCode = facts.TemplateCode,
                        reason,
                        cells = result.Cells,
                        counts = facts.Counts,
                        months = facts.DataMonths,
                        approvedMonthsDeletedWithoutReopen = facts.ApprovedMonths,
                        cancelledJobs = result.CancelledJobs,
                    }),
                    userId,
                    currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Ключ причини, чому видалити не можна; <c>null</c> — можна.</summary>
    /// <param name="facts">Факти.</param>
    public static string? BlockerKey(DocumentPurgeFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (facts.ProjectStatus == ProjectStatus.Archived || facts.ProjectIsArchiving || facts.ArchivedPeriodKeys.Count > 0)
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
    /// <param name="documentId">Документ.</param>
    /// <param name="facts">Факти.</param>
    /// <param name="visible">Залежні, яких викликач бачить.</param>
    public static void Refuse(long documentId, DocumentPurgeFacts facts, IReadOnlyList<ProjectPurgeDependant> visible)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var key = BlockerKey(facts);
        if (key is null)
        {
            return;
        }

        var id = documentId.ToString(CultureInfo.InvariantCulture);
        if (key == ArchivedKey)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.DocumentSubmitted,
                $"Документ {facts.Code}: дані в архіві (B69) — архів незмінний, видалення заборонене.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = ArchivedKey,
                    ["documentId"] = id,
                    ["code"] = facts.Code,
                    ["periods"] = string.Join(", ", facts.ArchivedPeriodKeys.Select(k => k.ToString(CultureInfo.InvariantCulture))),
                });
        }

        if (key == EventMapKey)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.DocumentSubmitted,
                $"Документ {facts.Code} має мапи подій джерела: спершу приберіть їх у Sources.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = EventMapKey,
                    ["documentId"] = id,
                    ["code"] = facts.Code,
                });
        }

        // P-1201-LIMITS: кількість — лише коли видно всіх залежних; інакше названо тільки видимих.
        var seesAll = visible.Count == facts.Dependants.Count;
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = seesAll ? DependantsKey : DependantsHiddenKey,
            ["documentId"] = id,
            ["code"] = facts.Code,
            ["dependants"] = visible.Count == 0 ? "—" : string.Join(", ", visible.Select(d => $"{d.ProjectCode}/{d.BusinessKey}")),
        };
        if (seesAll)
        {
            details["count"] = facts.Dependants.Count.ToString(CultureInfo.InvariantCulture);
        }

        throw new ConcurrencyConflictException(
            ErrorCodes.DocumentSubmitted, $"Document {facts.Code} is read by other documents: remove the dependency first.", details);
    }

    private static NotFoundException NotFound(long documentId)
        => new(
            ErrorCodes.DocumentNotFound,
            $"Document {documentId} not found.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-DOC-0404.document",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
            });
}
