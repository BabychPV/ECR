using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents.StandIns;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects;

/// <summary>Режим доступу до документів проєкту після зміни.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Mode">Режим.</param>
public sealed record ProjectDocumentAccessModeDto(int ProjectId, DocumentAccessMode Mode);

/// <summary>
/// ✎ P-1129-ACCESS (порція 4): перемикає режим доступу до документів проєкту
/// (<c>PUT /projects/{id}/document-access-mode</c>).
/// </summary>
/// <remarks>
/// ⛔ Обидва права разом: <c>Project.Manage</c> у проєкті (і грант <c>Manage</c>) та глобальне <c>Security.ManageRoles</c> —
/// режим змінює, КОМУ видно документи, тож це рішення про доступ, а не про календар.
/// <para>
/// ⛔ Увімкнення режиму власника відмовляє <c>409 ECR-PRJ-4091 accessModeBusy</c>, поки в проєкті є подані аркуші, надіслані
/// власникові й не погоджені передачі або діючі передачі від не-власника (B3: у режимі власника вони перестали б діяти).
/// Перелік причин — лише документи, видимі викликачеві; кількості — усі.
/// </para>
/// <para>
/// ⚠ Назад у <see cref="DocumentAccessMode.Legacy"/> — без цих перевірок: це шлях відкату (подане й надіслане там
/// обробляють маршрут і менеджер проєкту), а незнята перешкода не має тримати проєкт у режимі, з якого треба вийти.
/// </para>
/// <para>
/// ⚠ Діє з НАСТУПНОГО запиту кожного користувача на будь-якому вузлі: режим читається разом зі штампом безпеки і входить у
/// ключ кешу профілю (<c>AccessDecisionService.BuildProfileAsync</c>).
/// </para>
/// </remarks>
public sealed class ChangeDocumentAccessModeHandler(
    IDocumentAccessModeStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    IOwnerStandInStore standIns,
    OwnerStandInEnding standInEnding)
{
    /// <summary>Право керування проєктом.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Право керування доступом.</summary>
    public const string SecurityPermission = "Security.ManageRoles";

    /// <summary>Подія журналу безпеки.</summary>
    public const string EventType = "DocumentAccessModeChanged";

    /// <summary>Ключ відмови.</summary>
    public const string BusyKey = "err.ECR-PRJ-4091.accessModeBusy";

    /// <summary>Скільки причин найбільше називає відмова.</summary>
    internal const int MaxItems = 50;

    /// <summary>Змінює режим; той самий режим — без змін і без події.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="mode">Новий режим.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права чи гранта.</exception>
    /// <exception cref="NotFoundException"><c>ECR-PRJ-0404</c> — немає або невидимий.</exception>
    /// <exception cref="DomainException"><c>ECR-PRJ-4091</c> — є причини, що заважають; <c>ECR-PRD-0409</c> — архів.</exception>
    public async Task<ProjectDocumentAccessModeDto> HandleAsync(int projectId, DocumentAccessMode mode, CancellationToken ct)
    {
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);
        await PermissionCheck.RequireAsync(access, currentUser, SecurityPermission, ct).ConfigureAwait(false);

        // ✎ b25a M1 (fail-closed): назад у Legacy відкриває ВСІ документи проєкту менеджерам з грантом, тож це може зробити лише
        // той, хто їх бачить сам (ViewAll у проєкті або адміністратор усього); решті проєкт — `404`, як невидимий.
        // У Legacy (режим уже такий) видимість — «знаю проєкт за роллю», тож повтор того самого режиму не страждає.
        if (mode == DocumentAccessMode.Legacy)
        {
            ProjectVisibility.RequireVisible(profile, projectId);
        }

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // F384: the saves of people who work in place of the owners end first; the later ones see the new mode.
            await standIns.EnterAsync(projectId, ownerUserId: null, innerCt).ConfigureAwait(false);
            var project = await store.FindForUpdateAsync(projectId, innerCt).ConfigureAwait(false)
                          ?? throw ProjectVisibility.NotFound(projectId);

            if (project.DocumentAccessMode == mode)
            {
                return;
            }

            if (project.Status == ProjectStatus.Archived || project.IsArchiving)
            {
                throw new DomainException(
                    ErrorCodes.PeriodClosed,
                    $"Проєкт {projectId} заархівований: режим доступу не змінюється.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0409.projectArchivedAccessMode",
                        ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                    });
            }

            if (mode == DocumentAccessMode.OwnerScoped)
            {
                var busy = await store.ListBusyAsync(projectId, clock.UtcNow, innerCt).ConfigureAwait(false);
                if (busy.Count > 0)
                {
                    throw await BusyAsync(profile, projectId, busy, innerCt).ConfigureAwait(false);
                }
            }

            var before = project.DocumentAccessMode;
            project.ChangeDocumentAccessMode(mode);
            if (mode == DocumentAccessMode.Legacy)
            {
                // F384: nobody works in place of an owner here any more, also when the mode is set again.
                await standInEnding.EndAllAsync(
                    new StandInProject(project.Id, project.Code, mode, project.Status, project.IsArchiving, project.TimeZoneId),
                    profile.UserId, innerCt).ConfigureAwait(false);
            }

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow, EventType, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        projectId,
                        code = project.Code,
                        from = before.ToString(),
                        to = mode.ToString(),
                    }),
                    profile.UserId,
                    currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return new ProjectDocumentAccessModeDto(projectId, mode);
    }

    /// <summary>Відмова з причинами: кількості — усі, перелік — лише документи, видимі викликачеві.</summary>
    private async Task<DomainException> BusyAsync(
        AccessProfile profile, int projectId, IReadOnlyList<AccessModeBusyItem> busy, CancellationToken ct)
    {
        var readable = new Dictionary<long, bool>();
        var items = new List<AccessModeBusyItem>();
        foreach (var item in busy)
        {
            if (items.Count == MaxItems)
            {
                break;
            }

            if (!readable.TryGetValue(item.DocumentId, out var allowed))
            {
                allowed = (await access.CanReadDocumentAsync(profile, item.DocumentId, ct).ConfigureAwait(false)).IsAllowed;
                readable[item.DocumentId] = allowed;
            }

            if (allowed)
            {
                items.Add(item);
            }
        }

        // ✎ access-med AC-6: кількості — повні (перелік обрізаний стелею сховища), не «не більше 200».
        var totals = await store.CountBusyAsync(projectId, clock.UtcNow, ct).ConfigureAwait(false);

        int Number(string kind) => totals is not null && totals.TryGetValue(kind, out var full) ? full : busy.Count(b => b.Kind == kind);
        string Count(string kind) => Number(kind).ToString(CultureInfo.InvariantCulture);
        var all = Number(AccessModeBusyItem.Submitted) + Number(AccessModeBusyItem.Filled) + Number(AccessModeBusyItem.Foreign);

        return new DomainException(
            ErrorCodes.ProjectAccessModeBusy,
            $"Проєкт {projectId}: режим власника зараз не вмикається — є подане чи передане ({all}).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = BusyKey,
                ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                ["submittedCount"] = Count(AccessModeBusyItem.Submitted),
                ["filledCount"] = Count(AccessModeBusyItem.Filled),
                ["foreignCount"] = Count(AccessModeBusyItem.Foreign),
                ["items"] = items,
            });
    }
}
