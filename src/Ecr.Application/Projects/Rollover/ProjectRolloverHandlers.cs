// src/Ecr.Application/Projects/Rollover/ProjectRolloverHandlers.cs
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
/// <param name="Message">
/// Пояснення (що не перенесено, чому не створено) — запасний англійський текст; мовою читача — за
/// <paramref name="MessageKey"/>. Старі рядки (до 15.12) — збережений текст як є.
/// </param>
/// <param name="RolloverEnabled">Автоматичний перехід на проєкті; <c>null</c> — «як у системі».</param>
/// <param name="RolloverLeadDays">Випередження на проєкті, днів; <c>null</c> — «як у системі».</param>
/// <param name="Eligible">Проєкт на один календарний рік (інакше наступник не створюється).</param>
/// <param name="SuggestedCode">Код, який отримає наступник за правилом; <c>null</c> — не вміщається в правило коду.</param>
/// <param name="CanCreate">Чернетку можна створити дією: проєкт підлягає переходу і наступника ще немає.</param>
/// <param name="EffectiveRolloverEnabled">Чинний перемикач: проєкту або, якщо не задано, системний.</param>
/// <param name="EffectiveRolloverLeadDays">Чинне випередження: проєкту або системне.</param>
/// <param name="ActivationWarnings">Попередження перед активацією чернетки (коди); не відмова.</param>
/// <param name="Copied">
/// Що перенесла дія «створити» — лише у відповіді на неї (<c>POST</c>); у читанні стану <c>null</c>. Скільки не перенесено
/// після — у <paramref name="Message"/>.
/// </param>
/// <param name="MessageKey">✎ 15.12: ключ каталогу пояснення; <c>null</c> — пояснення немає або воно старе (лише текст).</param>
/// <param name="MessageParams">Підстановки <c>{name}</c> для <paramref name="MessageKey"/>.</param>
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
    bool CanCreate,
    bool EffectiveRolloverEnabled,
    int EffectiveRolloverLeadDays,
    IReadOnlyList<string> ActivationWarnings,
    ProjectRolloverCopySummary? Copied = null,
    string? MessageKey = null,
    IReadOnlyDictionary<string, string>? MessageParams = null);

/// <summary>✎ §8.5: що перенесла дія «Створити проєкт наступного року» — лічильники для екрана результату.</summary>
/// <param name="Templates">Приєднано шаблонів.</param>
/// <param name="Routes">Маршрутів погодження проєкту.</param>
/// <param name="Grants">Доступів до проєкту (наданих і заборонених).</param>
/// <param name="RoleScopes">Областей дії ролей, куди додано новий проєкт.</param>
/// <param name="StreamBindings">Прив'язок потоків.</param>
/// <param name="StreamBindingsSkipped">Прив'язок потоків, НЕ перенесених (правило «один потік — один об'єкт»).</param>
/// <param name="SourceProjects">Записів «проєкт-джерело документів» на новий рік.</param>
/// <param name="SourceProjectsSkipped">Записів «проєкт-джерело», які вже були (не змінено).</param>
public sealed record ProjectRolloverCopySummary(
    int Templates,
    int Routes,
    int Grants,
    int RoleScopes,
    int StreamBindings,
    int StreamBindingsSkipped,
    int SourceProjects,
    int SourceProjectsSkipped);

/// <summary>Налаштування переходу року на проєкті; <c>null</c> — як у системі.</summary>
/// <param name="Enabled">Чи створювати чернетку наступного року саму.</param>
/// <param name="LeadDays">За скільки днів до кінця року.</param>
public sealed record SaveProjectRolloverSettingsRequest(bool? Enabled = null, int? LeadDays = null);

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
    ICurrentUser currentUser,
    IProjectWindowStore settings,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Операція журналу структурних змін: зміна налаштувань переходу року на проєкті.</summary>
    public const string SettingsAuditOperation = "ChangeRollover";

    /// <summary>Тип сутності журналу структурних змін (той самий, що в <see cref="ProjectSuccessorFactory.AuditEntityType"/>).</summary>
    public const string SettingsAuditEntityType = "Project";

    /// <summary>Попередження перед активацією: до проєкту не приєднано жодного шаблону.</summary>
    public const string WarningNoTemplates = "noTemplates";

    /// <summary>Попередження перед активацією: немає маршрутів погодження рівня проєкту.</summary>
    public const string WarningNoRoutes = "noRoutes";

    /// <summary>Попередження перед активацією: прив'язок потоків менше, ніж у попередника.</summary>
    public const string WarningStreamBindingsMissing = "streamBindingsMissing";

    /// <summary>Попередження перед активацією: немає запису «проєкт-джерело» на рік проєкту.</summary>
    public const string WarningYearSourcesMissing = "yearSourcesMissing";

    /// <summary>Попередження перед активацією (§8.4) — попередження, не відмова.</summary>
    /// <param name="facts">Факти про проєкт.</param>
    public static IReadOnlyList<string> ActivationWarnings(ProjectActivationFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var warnings = new List<string>();
        if (facts.Templates == 0)
        {
            warnings.Add(WarningNoTemplates);
        }

        if (facts.Routes == 0)
        {
            warnings.Add(WarningNoRoutes);
        }

        if (facts.StreamBindings < facts.PredecessorStreamBindings)
        {
            warnings.Add(WarningStreamBindingsMissing);
        }

        if (facts.YearSourcesMissing > 0)
        {
            warnings.Add(WarningYearSourcesMissing);
        }

        return warnings;
    }

    /// <summary>Зберігає налаштування переходу року на проєкті (<c>null</c> — як у системі).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="request">Нові значення.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectRolloverView> SaveSettingsAsync(
        int projectId, SaveProjectRolloverSettingsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);

        if (request.LeadDays is { } days && !ProjectRolloverSettings.InRange(days))
        {
            throw ProjectRolloverSettingsHandlers.OutOfRange("leadDays");
        }

        await uow.ExecuteInTransactionAsync(async token =>
        {
            var project = await periods.FindProjectAsync(projectId, token).ConfigureAwait(false)
                          ?? throw ProjectVisibility.NotFound(projectId);
            var (oldEnabled, oldDays) = (project.RolloverEnabled, project.RolloverLeadDays);
            project.ChangeRollover(request.Enabled, (short?)request.LeadDays);
            if (oldEnabled == project.RolloverEnabled && oldDays == project.RolloverLeadDays)
            {
                return;
            }

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow,
                    // ⚠ Нуль, як у зміні вікна: налаштування проєкту, не версії шаблону (B74).
                    TemplateVersionId: 0,
                    EntityType: SettingsAuditEntityType,
                    EntityId: project.Id,
                    ChangeClass: ChangeClass.Safe,
                    Operation: SettingsAuditOperation,
                    OldJson: JsonSerializer.Serialize(new { rolloverEnabled = oldEnabled, rolloverLeadDays = oldDays }),
                    NewJson: JsonSerializer.Serialize(new { rolloverEnabled = request.Enabled, rolloverLeadDays = request.LeadDays }),
                    ChangeReason: null,
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                token).ConfigureAwait(false);
            await uow.SaveChangesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await ReadAsync(profile, projectId, null, ct).ConfigureAwait(false);
    }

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
                "ECR-AUTH-0403", $"No Manage grant on project {projectId}.",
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
            case ProjectSuccessorOutcome.YearArchived:
                // ✎ project-window (етап 7, §10.6 п. 1): та сама відмова, що у створенні й клонуванні.
                throw new BusinessRuleException(
                    ErrorCodes.ProjectActivationInvalid,
                    $"Рік наступника проєкту {projectId} уже перенесено в архів.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRJ-0422.yearArchived",
                        ["projectId"] = id,
                    });
            case ProjectSuccessorOutcome.MonthColumnsNeedMonths:
                throw MonthColumnGuard.Refusal(result.Misfit!);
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
        var view = await ReadAsync(profile, projectId, result.SuccessorProjectId, ct).ConfigureAwait(false);
        return result.Copied is { } c
            ? view with
            {
                Copied = new ProjectRolloverCopySummary(
                    result.Templates, c.Routes, c.Grants, c.RoleScopes, c.StreamBindings, c.StreamBindingsSkipped,
                    c.SourceProjects, c.SourceProjectsSkipped),
            }
            : view;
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
        var defaults = await ProjectRolloverSettings.ReadAsync(settings, ct).ConfigureAwait(false);

        // Попередження мають сенс лише до активації: чернетці ще можна додати шаблони, маршрути й прив'язки.
        IReadOnlyList<string> warnings = project.Status == ProjectStatus.Draft
            ? ActivationWarnings(await rollovers.ActivationFactsAsync(project, ct).ConfigureAwait(false))
            : [];
        var message = ProjectRolloverMessage.Read(rollover?.Message);
        return new ProjectRolloverView(
            projectId,
            Neighbour(profile, predecessor, justCreatedId),
            Neighbour(profile, successor, justCreatedId),
            rollover?.Status,
            rollover is not null ? rollover.TargetYear : eligible ? project.PeriodStart.Year + 1 : null,
            CreatedAutomatically: rollover is { Status: ProjectRolloverStatus.Created, CreatedByUserId: null },
            rollover?.CreatedAt,
            rollover?.ActivatedAt,
            message.Text,
            project.RolloverEnabled,
            project.RolloverLeadDays,
            eligible,
            eligible ? ProjectRolloverNaming.SuggestCode(project) : null,

            // ⚠ За фактом наступника, а не за видимістю: невидимий читачеві наступник теж не дає створити другого.
            CanCreate: eligible && successor is null,
            EffectiveRolloverEnabled: project.RolloverEnabled ?? defaults.Enabled,
            EffectiveRolloverLeadDays: project.RolloverLeadDays ?? defaults.LeadDays,
            ActivationWarnings: warnings,
            MessageKey: message.Key,
            MessageParams: message.Params);
    }

    /// <summary>⛔ Сусіда, якого читач не бачить, відповідь не називає (існування чужого проєкту — не його факт).</summary>
    private static ProjectRolloverNeighbour? Neighbour(AccessProfile profile, ProjectRolloverLink? link, int? justCreatedId)
        => link is not null && (link.Id == justCreatedId || ProjectVisibility.IsVisible(profile, link.Id))
            ? new ProjectRolloverNeighbour(link.Id, link.Code, link.Status)
            : null;
}
