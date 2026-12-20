// src/Ecr.Application/Periods/SetCurrentPeriodHandler.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Periods;

/// <summary>
/// Поточний період проєкту: `Auto` або `Pinned` (ФВ-1.13, D-77).
/// </summary>
/// <remarks>
/// ⚠ Використовується **лише як значення за замовчуванням** — які період
/// підставити в документ, розклад чи параметр звіту. **На рішення про доступ
/// не впливає ніколи** (ФВ-1.14): інакше `Pinned` став би способом обійти
/// закриття періоду.
/// </remarks>
public sealed class SetCurrentPeriodHandler(
    IPeriodStore periods,
    IUnitOfWork uow,
    IAuditWriter audit,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    Domain.Services.PeriodStateCalculator? calculator = null,
    // ✎ project-window (етап 2): системне типове зміщення вікна й резолвер; `null` (тести) — 45 і вбудований.
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null)
{
    /// <summary>Право на налаштування періодів (`02-contracts.md` §9).</summary>
    public const string Permission = "Period.Configure";

    /// <summary>Причина переходів стану в журналі (UAT 08.11, сценарій e).</summary>
    public const string CatchUpReason = "Current period setting changed";

    /// <summary>Фіксує поточний період або повертає автоматичний режим.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="pinnedPeriodId">Період; <c>null</c> — режим <c>Auto</c>.</param>
    /// <param name="reason">Причина фіксації; обов'язкова при <c>Pinned</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task HandleAsync(int projectId, int? pinnedPeriodId, string? reason, CancellationToken ct)
    {
        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot change the current period.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        // ⛔ S17: невидимий проєкт — та сама відповідь, що й неіснуючий
        // (`ECR-PRJ-0404`, `ProjectVisibility`). Доти існування перевірялося
        // ДО гранта, і різниця 404/403 розповідала, які id проєктів існують.
        Projects.ProjectVisibility.RequireKnownByRole(profile, projectId);

        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw Projects.ProjectVisibility.NotFound(projectId);

        // ⛔ Q-246: `Period.Configure` — глобальне право «координатор періодів»,
        // не грант на КОЖЕН проєкт. Без цієї перевірки будь-хто з цим правом
        // міг закріпити/відкріпити поточний період БУДЬ-ЯКОГО чужого проєкту —
        // запис у `Project.CurrentPeriodId`/`CurrentPeriodMode` і в
        // структурний журнал аудиту під власним ім'ям. Рівень `Manage`, той
        // самий, що вимагають `Activate`/`Archive`/`ChangeTimeZone` для того ж
        // `Project` (`ProjectQueryHandlers.cs`), — бо це так само структурна
        // зміна проєкту, не читання.
        if (profile.LevelFor(ResourceKind.Project, projectId) < GrantLevel.Manage)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No Manage grant on project {projectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectManageGrant",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // ⛔ ФВ-6.14: право — у ЦЬОМУ проєкті.
        Security.PermissionCheck.RequireIn(profile, Permission, projectId);

        var now = clock.UtcNow;
        var before = project.CurrentPeriodId;

        // ⛔ UAT 08.11 (e): поточний період обирають серед ЕФЕКТИВНИХ станів — збережені доганяють їх тут же, з
        // аудитом (той самий шлях, що F-08 в архівації), а не наступним прогоном задачі станів.
        await PeriodStateCatchUp
            .ApplyAsync(project, now, audit, userId, CatchUpReason, currentUser.CorrelationId, ct, windowDefaults, windowResolver)
            .ConfigureAwait(false);

        if (pinnedPeriodId is { } periodId)
        {
            // Причину вимагає домен; належність періоду проєкту — теж.
            project.PinCurrentPeriod(periodId, reason ?? string.Empty, userId, now);
        }
        else
        {
            project.UnpinCurrentPeriod(userId, now);

            // ✎ 2026-11-07 Period clarity (п. c): «Повернути автоматичний» — поточний період одразу за правилом
            // `PeriodStateJob` (найраніший `Open`, інакше найпізніший `Grace`), а не через годину (D-77 без змін).
            if (calculator is not null)
            {
                project.SetCurrentPeriodAutomatically(calculator.SelectCurrentPeriod(
                    project.Periods, now, Domain.ValueObjects.SiteTimeZone.Create(project.TimeZoneId).ToTimeZoneInfo())?.Id, now);
            }
        }

        // ⛔ Жодних перевірок доступу на основі цього значення — ані тут, ані
        // деінде (ФВ-1.14). Тому в CellAccessContext поля CurrentPeriod немає
        // за побудовою: забути правило неможливо, бо його нічим виразити.
        await audit.WriteStructureChangeAsync(
            new StructureChangeRecord(
                now,
                TemplateVersionId: project.TemplateVersionId,
                EntityType: "Project.CurrentPeriod",
                EntityId: project.Id,
                ChangeClass: ChangeClass.Presentation,
                Operation: pinnedPeriodId is null ? "Unpin" : "Pin",
                OldJson: JsonSerializer.Serialize(new { currentPeriodId = before }),
                NewJson: JsonSerializer.Serialize(new { currentPeriodId = project.CurrentPeriodId }),
                ChangeReason: reason,
                ChangedByUserId: userId,
                CorrelationId: currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
