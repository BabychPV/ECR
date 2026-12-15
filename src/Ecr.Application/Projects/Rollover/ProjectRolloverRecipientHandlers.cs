// src/Ecr.Application/Projects/Rollover/ProjectRolloverRecipientHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects.Rollover;

/// <summary>Рядок переліку отримувачів для екрана.</summary>
/// <param name="UserId">Користувач; <c>null</c> — рядок ролі.</param>
/// <param name="RoleId">Роль; <c>null</c> — рядок користувача.</param>
/// <param name="Name">Ім'я користувача або код ролі.</param>
/// <param name="Email">Канал «пошта».</param>
/// <param name="MyTasks">Канал «Мої завдання».</param>
/// <param name="IsActive">Користувач / роль активні (неактивні сповіщень не отримують).</param>
/// <param name="HasEmail">Для користувача — чи задано адресу пошти; для ролі — <c>null</c>.</param>
public sealed record ProjectRolloverRecipientView(
    int? UserId, int? RoleId, string Name, bool Email, bool MyTasks, bool IsActive, bool? HasEmail);

/// <summary>Хто отримає сповіщення зараз.</summary>
/// <param name="UserId">Користувач.</param>
/// <param name="DisplayName">Ім'я.</param>
/// <param name="Email">Отримає лист.</param>
/// <param name="MyTasks">Отримає завдання.</param>
/// <param name="HasEmail">Чи задано адресу пошти (без неї лист не піде).</param>
public sealed record ProjectRolloverEffectiveRecipientView(int UserId, string DisplayName, bool Email, bool MyTasks, bool HasEmail);

/// <summary>Отримувачі сповіщень переходу року.</summary>
/// <param name="ProjectId">Проєкт; <c>null</c> — системні типові.</param>
/// <param name="Recipients">Перелік (порожній у проєкту — «як у системі»).</param>
/// <param name="EffectiveSource">Звідки взято чинних отримувачів; <c>null</c> для системних типових.</param>
/// <param name="Effective">Хто отримає сповіщення зараз (для системних типових — порожньо).</param>
/// <param name="MailConfigured">Чи налаштовано пошту: ні — листи чекають у черзі.</param>
public sealed record ProjectRolloverRecipientsView(
    int? ProjectId,
    IReadOnlyList<ProjectRolloverRecipientView> Recipients,
    ProjectRolloverRecipientSource? EffectiveSource,
    IReadOnlyList<ProjectRolloverEffectiveRecipientView> Effective,
    bool MailConfigured);

/// <summary>Рядок нового переліку: рівно одне з <paramref name="UserId"/> / <paramref name="RoleId"/>, хоча б один канал.</summary>
/// <param name="UserId">Користувач.</param>
/// <param name="RoleId">Роль.</param>
/// <param name="Email">Пошта.</param>
/// <param name="MyTasks">«Мої завдання».</param>
public sealed record ProjectRolloverRecipientInput(int? UserId = null, int? RoleId = null, bool Email = true, bool MyTasks = true);

/// <summary>Новий перелік отримувачів (порожній — «як у системі» / без системних типових).</summary>
/// <param name="Recipients">Рядки.</param>
public sealed record SaveProjectRolloverRecipientsRequest(IReadOnlyList<ProjectRolloverRecipientInput>? Recipients);

/// <summary>
/// ✎ project-window (етап 6, §9 п.1, п.7 серверна частина): перелік отримувачів сповіщень переходу року — проєкту і
/// системні типові. Права — наявні: проєкт — <c>Project.Manage</c> у проєкті і грант Manage (як налаштування переходу
/// року проєкту); системні — глобальне <c>Project.Manage</c> (як системні налаштування переходу року).
/// </summary>
public sealed class ProjectRolloverRecipientHandlers(
    IProjectRolloverRecipientStore store,
    ProjectRolloverRecipientResolver resolver,
    IPeriodStore periods,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    INotificationSender sender,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Стеля рядків переліку.</summary>
    public const int MaxRecipients = 100;

    /// <summary>Операція журналу структурних змін: перелік отримувачів проєкту.</summary>
    public const string AuditOperation = "ChangeRolloverRecipients";

    /// <summary>Подія журналу безпеки: системні типові отримувачі.</summary>
    public const string DefaultsUpdatedEventType = "ProjectRolloverRecipientsUpdated";

    /// <summary>Перелік проєкту й чинні отримувачі.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectRolloverRecipientsView> GetAsync(int projectId, CancellationToken ct)
    {
        await RequireProjectAsync(projectId, ct).ConfigureAwait(false);
        return await ViewAsync(projectId, ct).ConfigureAwait(false);
    }

    /// <summary>Замінює перелік проєкту.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="request">Новий перелік.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectRolloverRecipientsView> SaveAsync(
        int projectId, SaveProjectRolloverRecipientsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await RequireProjectAsync(projectId, ct).ConfigureAwait(false);
        var entries = await ValidateAsync(request, ct).ConfigureAwait(false);

        await uow.ExecuteInTransactionAsync(async token =>
        {
            var previous = await store.ListAsync(projectId, token).ConfigureAwait(false);
            if (previous.SequenceEqual(entries))
            {
                return;
            }

            await store.ReplaceAsync(projectId, entries, token).ConfigureAwait(false);
            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow,
                    // ⚠ Нуль, як у налаштуваннях переходу року: налаштування проєкту, не версії шаблону (B74).
                    TemplateVersionId: 0,
                    EntityType: ProjectRolloverHandlers.SettingsAuditEntityType,
                    EntityId: projectId,
                    ChangeClass: ChangeClass.Safe,
                    Operation: AuditOperation,
                    OldJson: JsonSerializer.Serialize(new { recipients = previous }),
                    NewJson: JsonSerializer.Serialize(new { recipients = entries }),
                    ChangeReason: null,
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                token).ConfigureAwait(false);
            await uow.SaveChangesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await ViewAsync(projectId, ct).ConfigureAwait(false);
    }

    /// <summary>Системні типові отримувачі.</summary>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectRolloverRecipientsView> GetDefaultsAsync(CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        return await ViewAsync(null, ct).ConfigureAwait(false);
    }

    /// <summary>Замінює системні типові отримувачі.</summary>
    /// <param name="request">Новий перелік.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectRolloverRecipientsView> SaveDefaultsAsync(
        SaveProjectRolloverRecipientsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var entries = await ValidateAsync(request, ct).ConfigureAwait(false);

        await uow.ExecuteInTransactionAsync(async token =>
        {
            var previous = await store.ListAsync(null, token).ConfigureAwait(false);
            if (previous.SequenceEqual(entries))
            {
                return;
            }

            await store.ReplaceAsync(null, entries, token).ConfigureAwait(false);
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow, DefaultsUpdatedEventType, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new { recipients = entries, previous }),
                    profile.UserId, currentUser.CorrelationId),
                token).ConfigureAwait(false);
            await uow.SaveChangesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await ViewAsync(null, ct).ConfigureAwait(false);
    }

    private async Task<AccessProfile> RequireProjectAsync(int projectId, CancellationToken ct)
    {
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);
        _ = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false) ?? throw ProjectVisibility.NotFound(projectId);
        return profile;
    }

    /// <summary>Перевіряє перелік і зводить повтори (канали — «або»), порядок — користувачі, потім ролі, за Id.</summary>
    private async Task<IReadOnlyList<ProjectRolloverRecipientEntry>> ValidateAsync(
        SaveProjectRolloverRecipientsRequest request, CancellationToken ct)
    {
        var rows = request.Recipients ?? [];
        if (rows.Count > MaxRecipients)
        {
            throw Invalid(
                "err.ECR-REQ-0422.rolloverRecipientsTooMany", $"Отримувачів не більше {MaxRecipients}.",
                ("max", MaxRecipients.ToString(CultureInfo.InvariantCulture)));
        }

        var merged = new Dictionary<(int? UserId, int? RoleId), (bool Email, bool MyTasks)>();
        foreach (var row in rows)
        {
            if (row is null || (row.UserId is null) == (row.RoleId is null))
            {
                throw Invalid("err.ECR-REQ-0422.rolloverRecipientInvalid", "Рядок отримувача — рівно користувач або роль.");
            }

            if (!row.Email && !row.MyTasks)
            {
                throw Invalid("err.ECR-REQ-0422.rolloverRecipientNoChannel", "Оберіть хоча б один канал отримувача.");
            }

            var key = (row.UserId, row.RoleId);
            var current = merged.GetValueOrDefault(key);
            merged[key] = (current.Email || row.Email, current.MyTasks || row.MyTasks);
        }

        var userIds = merged.Keys.Where(k => k.UserId is not null).Select(k => k.UserId!.Value).ToList();
        var known = (await store.UsersAsync(userIds, ct).ConfigureAwait(false)).Select(u => u.Id).ToHashSet();
        var roleIds = merged.Keys.Where(k => k.RoleId is not null).Select(k => k.RoleId!.Value).ToList();
        var knownRoles = (await store.RolesAsync(roleIds, ct).ConfigureAwait(false)).Select(r => r.Id).ToHashSet();
        var unknown = userIds.Where(id => !known.Contains(id)).Select(id => "user " + id.ToString(CultureInfo.InvariantCulture))
            .Concat(roleIds.Where(id => !knownRoles.Contains(id)).Select(id => "role " + id.ToString(CultureInfo.InvariantCulture)))
            .FirstOrDefault();
        if (unknown is not null)
        {
            throw Invalid(
                "err.ECR-REQ-0422.rolloverRecipientUnknown", $"Отримувача {unknown} немає.", ("recipient", unknown));
        }

        return [.. merged
            .OrderBy(m => m.Key.UserId is null ? 1 : 0)
            .ThenBy(m => m.Key.UserId ?? m.Key.RoleId)
            .Select(m => new ProjectRolloverRecipientEntry(m.Key.UserId, m.Key.RoleId, m.Value.Email, m.Value.MyTasks))];
    }

    private static BusinessRuleException Invalid(string messageKey, string message, params (string Key, string Value)[] args)
    {
        var details = new Dictionary<string, object?> { ["messageKey"] = messageKey };
        foreach (var (key, value) in args)
        {
            details[key] = value;
        }

        return new BusinessRuleException(ErrorCodes.RequestInvalid, message, details);
    }

    private async Task<ProjectRolloverRecipientsView> ViewAsync(int? projectId, CancellationToken ct)
    {
        var entries = await store.ListAsync(projectId, ct).ConfigureAwait(false);
        var users = (await store
                .UsersAsync([.. entries.Where(e => e.UserId is not null).Select(e => e.UserId!.Value)], ct)
                .ConfigureAwait(false))
            .ToDictionary(u => u.Id);
        var roles = (await store
                .RolesAsync([.. entries.Where(e => e.RoleId is not null).Select(e => e.RoleId!.Value)], ct)
                .ConfigureAwait(false))
            .ToDictionary(r => r.Id);

        var rows = new List<ProjectRolloverRecipientView>();
        foreach (var entry in entries)
        {
            if (entry.UserId is { } userId && users.TryGetValue(userId, out var user))
            {
                rows.Add(new ProjectRolloverRecipientView(
                    userId, null, user.DisplayName, entry.Email, entry.MyTasks, user.IsActive,
                    !string.IsNullOrWhiteSpace(user.Email)));
            }
            else if (entry.RoleId is { } roleId && roles.TryGetValue(roleId, out var role))
            {
                rows.Add(new ProjectRolloverRecipientView(null, roleId, role.Code, entry.Email, entry.MyTasks, role.IsActive, null));
            }
        }

        ProjectRolloverRecipientSource? source = null;
        IReadOnlyList<ProjectRolloverEffectiveRecipientView> effective = [];
        if (projectId is { } id)
        {
            var resolved = await resolver.ResolveAsync(id, ct).ConfigureAwait(false);
            source = resolved.Source;
            var cards = (await store.UsersAsync([.. resolved.Users.Select(u => u.UserId)], ct).ConfigureAwait(false))
                .ToDictionary(u => u.Id);
            effective = [.. resolved.Users
                .Where(u => cards.ContainsKey(u.UserId))
                .Select(u => new ProjectRolloverEffectiveRecipientView(
                    u.UserId, cards[u.UserId].DisplayName, u.Email, u.MyTasks,
                    !string.IsNullOrWhiteSpace(cards[u.UserId].Email)))];
        }

        return new ProjectRolloverRecipientsView(projectId, rows, source, effective, sender.IsConfigured);
    }
}
