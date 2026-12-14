// src/Ecr.Application/Projects/Rollover/ProjectRolloverSettingsHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects.Rollover;

/// <summary>Системні налаштування переходу року.</summary>
/// <param name="Enabled">Завдання створює чернетки наступного року саме.</param>
/// <param name="LeadDays">За скільки днів до кінця року проєкту (N).</param>
/// <param name="ReminderDays">За скільки днів до 1 січня нагадати про неактивовану чернетку (K).</param>
/// <param name="MinDays">Нижня межа N і K.</param>
/// <param name="MaxDays">Верхня межа N і K.</param>
public sealed record ProjectRolloverSettingsView(bool Enabled, int LeadDays, int ReminderDays, int MinDays, int MaxDays);

/// <summary>Нові системні налаштування переходу року.</summary>
/// <param name="Enabled">Перемикач.</param>
/// <param name="LeadDays">N.</param>
/// <param name="ReminderDays">K.</param>
public sealed record SaveProjectRolloverDefaultsRequest(bool Enabled, int LeadDays, int ReminderDays);

/// <summary>
/// ✎ project-window (етап 5b, §8.1): системні типові переходу року (<c>Projects.Rollover.*</c>). Право — глобальне
/// <c>Project.Manage</c>, як у системних налаштувань вікна (<see cref="ProjectWindowSettingsHandlers"/>): значення діє
/// на всі проєкти, що його успадковують.
/// </summary>
public sealed class ProjectRolloverSettingsHandlers(
    IProjectWindowStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Подія журналу безпеки про зміну.</summary>
    public const string UpdatedEventType = "ProjectRolloverSettingsUpdated";

    /// <summary>Читає налаштування.</summary>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectRolloverSettingsView> GetAsync(CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        return View(await ProjectRolloverSettings.ReadAsync(store, ct).ConfigureAwait(false));
    }

    /// <summary>Зберігає налаштування.</summary>
    /// <param name="request">Нові значення.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectRolloverSettingsView> SaveAsync(SaveProjectRolloverDefaultsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        if (!ProjectRolloverSettings.InRange(request.LeadDays))
        {
            throw OutOfRange("leadDays");
        }

        if (!ProjectRolloverSettings.InRange(request.ReminderDays))
        {
            throw OutOfRange("reminderDays");
        }

        await uow.ExecuteInTransactionAsync(async token =>
        {
            var now = clock.UtcNow;
            var previous = await ProjectRolloverSettings.ReadAsync(store, token).ConfigureAwait(false);
            await store.WriteSettingAsync(
                ProjectRolloverSettings.EnabledKey, request.Enabled ? "1" : "0",
                "Create next-year project drafts automatically (1/0)", profile.UserId, now, token).ConfigureAwait(false);
            await store.WriteSettingAsync(
                ProjectRolloverSettings.LeadDaysKey, request.LeadDays.ToString(CultureInfo.InvariantCulture),
                "Days before the project year end when the next-year draft is created", profile.UserId, now, token)
                .ConfigureAwait(false);
            await store.WriteSettingAsync(
                ProjectRolloverSettings.ReminderDaysKey, request.ReminderDays.ToString(CultureInfo.InvariantCulture),
                "Days before January 1 when a reminder about a draft that is not activated is raised", profile.UserId, now, token)
                .ConfigureAwait(false);

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, UpdatedEventType, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        enabled = request.Enabled,
                        leadDays = request.LeadDays,
                        reminderDays = request.ReminderDays,
                        previousEnabled = previous.Enabled,
                        previousLeadDays = previous.LeadDays,
                        previousReminderDays = previous.ReminderDays,
                    }),
                    profile.UserId, currentUser.CorrelationId),
                token).ConfigureAwait(false);
            await uow.SaveChangesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return View(new ProjectRolloverDefaults(request.Enabled, request.LeadDays, request.ReminderDays));
    }

    /// <summary>Відмова: число днів поза межами.</summary>
    /// <param name="field">Поле запиту.</param>
    public static BusinessRuleException OutOfRange(string field)
        => new(
            ErrorCodes.RequestInvalid,
            $"Число днів переходу року — від {ProjectRolloverSettings.MinDays} до {ProjectRolloverSettings.MaxDays}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REQ-0422.rolloverDaysOutOfRange",
                ["field"] = field,
                ["min"] = ProjectRolloverSettings.MinDays.ToString(CultureInfo.InvariantCulture),
                ["max"] = ProjectRolloverSettings.MaxDays.ToString(CultureInfo.InvariantCulture),
            });

    private static ProjectRolloverSettingsView View(ProjectRolloverDefaults defaults)
        => new(defaults.Enabled, defaults.LeadDays, defaults.ReminderDays, ProjectRolloverSettings.MinDays, ProjectRolloverSettings.MaxDays);
}
