// src/Ecr.Application/Projects/Rollover/ProjectRolloverHandlers.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects.Rollover;

/// <summary>Сусідній рік проєкту.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Code">Код.</param>
/// <param name="Status">Стан.</param>
public sealed record ProjectRolloverNeighbour(int ProjectId, string Code, ProjectStatus Status);

/// <summary>Стан переходу проєкту на наступний рік — для вкладки життєвого циклу.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Predecessor">Проєкт попереднього року; <c>null</c> — немає або його не видно читачеві.</param>
/// <param name="Successor">Проєкт наступного року; <c>null</c> — немає або його не видно читачеві.</param>
/// <param name="Status">Стан переходу; <c>null</c> — рішення ще не було.</param>
/// <param name="TargetYear">Рік наступника.</param>
/// <param name="CreatedAutomatically">Чернетку створило завдання, а не людина.</param>
/// <param name="CreatedAt">Момент останнього рішення про створення (UTC).</param>
/// <param name="ActivatedAt">Момент активації наступника (UTC).</param>
/// <param name="Message">Пояснення (що не перенесено, чому не створено).</param>
/// <param name="RolloverEnabled">Автоматичний перехід на проєкті; <c>null</c> — «як у системі».</param>
/// <param name="RolloverLeadDays">Випередження на проєкті, днів; <c>null</c> — «як у системі».</param>
/// <param name="Eligible">Проєкт на один календарний рік (інакше наступник не створюється).</param>
/// <param name="SuggestedCode">Код, який отримає наступник за правилом; <c>null</c> — не вміщається в правило коду.</param>
/// <param name="CanCreate">Чернетку можна створити дією: проєкт підлягає переходу і наступника ще немає.</param>
public sealed record ProjectRolloverView(
    int ProjectId,
    ProjectRolloverNeighbour? Predecessor,
    ProjectRolloverNeighbour? Successor,
    ProjectRolloverStatus? Status,
    int? TargetYear,
    bool CreatedAutomatically,
    DateTime? CreatedAt,
    DateTime? ActivatedAt,
    string? Message,
    bool? RolloverEnabled,
    int? RolloverLeadDays,
    bool Eligible,
    string? SuggestedCode,
    bool CanCreate);

/// <summary>Запит створення чернетки наступного року.</summary>
/// <param name="Code">Код наступника; <c>null</c> — за правилом (рік у коді замінюється, інакше суфікс <c>_РРРР</c>).</param>
public sealed record CreateNextYearProjectRequest(string? Code = null);

/// <summary>
/// ✎ project-window (план 12.12, етап 5, §8.3, §8.5): стан переходу року проєкту і дія «Створити чернетку наступного
/// року». Читання — <c>Project.Manage</c> у проєкті і грант Manage на нього (як вікно й власник); створення — глобальне
/// <c>Project.Manage</c> і грант Manage на попередника (як клон).
/// </summary>
/// <remarks>
/// Дія — те саме, що зробить завдання переходу року (спільна <see cref="ProjectSuccessorFactory"/>), але від імені
/// людини і в будь-який день; видалену чернетку відновлює лише вона (рішення 20-A).
/// </remarks>
public sealed class ProjectRolloverHandlers(
    IPeriodStore periods,
    IProjectRolloverStore rollovers,
    ProjectSuccessorFactory factory,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Стан переходу року проєкту.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectRolloverView> GetAsync(int projectId, CancellationToken ct)
    {
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);

        return await ReadAsync(profile, projectId, null, ct).ConfigureAwait(false);
    }

    /// <summary>Створює чернетку наступного року.</summary>
    /// <param name="projectId">Попередник.</param>
    /// <param name="request">Код наступника (необов'язковий).</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectRolloverView> CreateAsync(int projectId, CreateNextYearProjectRequest? request, CancellationToken ct)
    {
        // ⛔ Як у клоні: наступник — НОВИЙ проєкт, тож право глобальне (роль з областю його не дає), а грант Manage —
        // на попередника: дія читає й переносить повний склад його налаштувань і доступів.
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        ProjectVisibility.RequireKnownByRole(profile, projectId);
        if (profile.LevelFor(ResourceKind.Project, projectId) < GrantLevel.Manage)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Немає гранта Manage на проєкт {projectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectManageGrant",
                    ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                });
        }

        var result = await factory
            .CreateAsync(projectId, request?.Code, new ProjectRolloverActor(profile.UserId, currentUser.CorrelationId), ct)
            .ConfigureAwait(false);

        var id = projectId.ToString(CultureInfo.InvariantCulture);
        switch (result.Outcome)
        {
            case ProjectSuccessorOutcome.Created:
                break;
            case ProjectSuccessorOutcome.NotFound:
                throw ProjectVisibility.NotFound(projectId);
            case ProjectSuccessorOutcome.NotSingleYear:
                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    $"Проєкт {projectId} не на один календарний рік: проєкт наступного року для нього не створюється.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0409.rolloverNotSingleYear",
                        ["projectId"] = id,
                    });
            case ProjectSuccessorOutcome.SuccessorExists:
                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    $"Проєкт наступного року для проєкту {projectId} уже є.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0409.rolloverSuccessorExists",
                        ["projectId"] = id,
                    });
            case ProjectSuccessorOutcome.CodeTaken:
                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    $"Код {result.Code} зайнятий: задайте інший код проєкту наступного року.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0409.rolloverCodeTaken",
                        ["code"] = result.Code,
                    });
            default:
                throw new BusinessRuleException(
                    ErrorCodes.RequestInvalid,
                    $"Код {result.Code} не відповідає правилу коду проєкту.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-REQ-0422.rolloverCodeInvalid",
                        ["code"] = result.Code,
                    });
        }

        // ⚠ Профіль читача знято ДО створення: щойно створеного наступника він ще не містить, а автор його знає.
        return await ReadAsync(profile, projectId, result.SuccessorProjectId, ct).ConfigureAwait(false);
    }

    private async Task<ProjectRolloverView> ReadAsync(
        AccessProfile profile, int projectId, int? justCreatedId, CancellationToken ct)
    {
        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw ProjectVisibility.NotFound(projectId);

        var rollover = await rollovers.FindAsync(projectId, ct).ConfigureAwait(false);
        var successor = await rollovers.FindSuccessorAsync(projectId, ct).ConfigureAwait(false);
        var predecessor = project.PredecessorProjectId is { } previous
            ? await rollovers.FindLinkAsync(previous, ct).ConfigureAwait(false)
            : null;

        var eligible = ProjectRolloverNaming.IsSingleCalendarYear(project.PeriodStart, project.PeriodEnd);
        return new ProjectRolloverView(
            projectId,
            Neighbour(profile, predecessor, justCreatedId),
            Neighbour(profile, successor, justCreatedId),
            rollover?.Status,
            rollover is not null ? rollover.TargetYear : eligible ? project.PeriodStart.Year + 1 : null,
            CreatedAutomatically: rollover is { Status: ProjectRolloverStatus.Created, CreatedByUserId: null },
            rollover?.CreatedAt,
            rollover?.ActivatedAt,
            rollover?.Message,
            project.RolloverEnabled,
            project.RolloverLeadDays,
            eligible,
            eligible ? ProjectRolloverNaming.SuggestCode(project) : null,

            // ⚠ За фактом наступника, а не за видимістю: невидимий читачеві наступник теж не дає створити другого.
            CanCreate: eligible && successor is null);
    }

    /// <summary>⛔ Сусіда, якого читач не бачить, відповідь не називає (існування чужого проєкту — не його факт).</summary>
    private static ProjectRolloverNeighbour? Neighbour(AccessProfile profile, ProjectRolloverLink? link, int? justCreatedId)
        => link is not null && (link.Id == justCreatedId || ProjectVisibility.IsVisible(profile, link.Id))
            ? new ProjectRolloverNeighbour(link.Id, link.Code, link.Status)
            : null;
}
