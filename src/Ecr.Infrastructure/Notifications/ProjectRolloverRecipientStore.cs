// src/Ecr.Infrastructure/Notifications/ProjectRolloverRecipientStore.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Notifications;

/// <summary>
/// ✎ project-window (етап 6): перелік отримувачів переходу року над <c>sys_ecr.ProjectRolloverRecipient</c> (таблиця поза
/// моделлю EF, <c>08-system-tables.sql</c>) і факти для розв'язувача над <see cref="EcrDbContext"/>.
/// </summary>
/// <remarks>
/// ⚠ Сирий SQL іде через <c>EcrDbContext.Database</c>: у транзакції викликача, якщо вона відкрита
/// (<c>IUnitOfWork.ExecuteInTransactionAsync</c>). Власного коміту немає.
/// </remarks>
public sealed class ProjectRolloverRecipientStore(EcrDbContext db, IClock clock, IConfiguration configuration)
    : IProjectRolloverRecipientStore
{
    /// <summary>Найбільше рядків переліку, що читаються (запис обмежено 100).</summary>
    private const int MaxRows = 1000;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectRolloverRecipientEntry>> ListAsync(int? projectId, CancellationToken ct)
    {
        var rows = await (projectId is { } id
                ? db.Database.SqlQuery<Row>(
                    $"SELECT UserId, RoleId, Email, MyTasks FROM sys_ecr.ProjectRolloverRecipient WHERE ProjectId = {id}")
                : db.Database.SqlQuery<Row>(
                    $"SELECT UserId, RoleId, Email, MyTasks FROM sys_ecr.ProjectRolloverRecipient WHERE ProjectId IS NULL"))
            // Перелік обмежено на записі (100 рядків); межа тут — запобіжник від рядків, вставлених повз застосунок.
            .OrderBy(r => r.UserId).ThenBy(r => r.RoleId)
            .Take(MaxRows)
            .ToListAsync(ct).ConfigureAwait(false);

        // FK на користувача й роль немає (08-system-tables.sql): рядок зниклого — пропускається.
        var userIds = rows.Where(r => r.UserId is not null).Select(r => r.UserId!.Value).Distinct().ToList();
        var roleIds = rows.Where(r => r.RoleId is not null).Select(r => r.RoleId!.Value).Distinct().ToList();
        var users = userIds.Count == 0
            ? []
            : (await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).Select(u => u.Id).ToListAsync(ct)
                .ConfigureAwait(false)).ToHashSet();
        var roles = roleIds.Count == 0
            ? []
            : (await db.Roles.AsNoTracking().Where(r => roleIds.Contains(r.Id)).Select(r => r.Id).ToListAsync(ct)
                .ConfigureAwait(false)).ToHashSet();

        return [.. rows
            .Where(r => r.UserId is { } u ? users.Contains(u) : r.RoleId is { } ro && roles.Contains(ro))
            .OrderBy(r => r.UserId is null ? 1 : 0)
            .ThenBy(r => r.UserId ?? r.RoleId)
            .Select(r => new ProjectRolloverRecipientEntry(r.UserId, r.RoleId, r.Email, r.MyTasks))];
    }

    /// <inheritdoc />
    public async Task ReplaceAsync(
        int? projectId, IReadOnlyList<ProjectRolloverRecipientEntry> entries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (projectId is { } id)
        {
            await db.Database
                .ExecuteSqlAsync($"DELETE FROM sys_ecr.ProjectRolloverRecipient WHERE ProjectId = {id}", ct)
                .ConfigureAwait(false);
        }
        else
        {
            await db.Database
                .ExecuteSqlAsync($"DELETE FROM sys_ecr.ProjectRolloverRecipient WHERE ProjectId IS NULL", ct)
                .ConfigureAwait(false);
        }

        foreach (var entry in entries)
        {
            await db.Database.ExecuteSqlAsync(
                    $"""
                     INSERT sys_ecr.ProjectRolloverRecipient (ProjectId, UserId, RoleId, Email, MyTasks)
                     VALUES ({projectId}, {entry.UserId}, {entry.RoleId}, {entry.Email}, {entry.MyTasks})
                     """,
                    ct)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<int> CopyAsync(int fromProjectId, int toProjectId, CancellationToken ct)
        => db.Database.ExecuteSqlAsync(
            $"""
             INSERT sys_ecr.ProjectRolloverRecipient (ProjectId, UserId, RoleId, Email, MyTasks)
             SELECT {toProjectId}, s.UserId, s.RoleId, s.Email, s.MyTasks
               FROM sys_ecr.ProjectRolloverRecipient s
              WHERE s.ProjectId = {fromProjectId}
                AND NOT EXISTS (SELECT 1 FROM sys_ecr.ProjectRolloverRecipient t WHERE t.ProjectId = {toProjectId})
             """,
            ct);

    /// <inheritdoc />
    public Task<int?> OwnerAsync(int projectId, CancellationToken ct)
        => db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.OwnerUserId).FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectRolloverUserCard>> UsersAsync(
        IReadOnlyCollection<int> userIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count == 0)
        {
            return [];
        }

        var ids = userIds.Distinct().ToList();
        return await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .OrderBy(u => u.Id)
            .Select(u => new ProjectRolloverUserCard(u.Id, u.UserName, u.DisplayName, u.Email, u.IsActive))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectRolloverRoleCard>> RolesAsync(
        IReadOnlyCollection<int> roleIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(roleIds);
        if (roleIds.Count == 0)
        {
            return [];
        }

        var ids = roleIds.Distinct().ToList();
        return await db.Roles.AsNoTracking()
            .Where(r => ids.Contains(r.Id))
            .OrderBy(r => r.Id)
            .Select(r => new ProjectRolloverRoleCard(r.Id, r.Code, r.IsActive))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> RoleHoldersAsync(
        IReadOnlyCollection<int> roleIds, int projectId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(roleIds);
        if (roleIds.Count == 0)
        {
            return [];
        }

        var ids = roleIds.Distinct().ToList();
        var rows = await (
                from a in db.RoleAssignments.AsNoTracking()
                join r in db.Roles.AsNoTracking() on a.RoleId equals r.Id
                join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                where ids.Contains(a.RoleId) && r.IsActive && u.IsActive
                select new { UserId = u.Id, Assignment = a })
            .ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        // ⚠ Строки дії — у поясі проєкту (той самий календар, що профіль доступу); область — призначення без
        // переліку проєктів діє скрізь, з переліком — лише в них.
        var calendar = await RoleValidityZones.LoadAsync(db, clock.UtcNow, ct).ConfigureAwait(false);
        return [.. rows
            .Where(r => RoleAssignment.ScopedProjectIdsOf(r.Assignment.ScopeJson) is not { Count: > 0 } scoped
                        || scoped.Contains(projectId))
            .Where(r => calendar.IsEffectiveIn(r.Assignment, projectId))
            .Select(r => r.UserId).Distinct().Order()];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> RolesWithPermissionAsync(string permissionCode, CancellationToken ct)
        => await (
                from rp in db.RolePermissions.AsNoTracking()
                join r in db.Roles.AsNoTracking() on rp.RoleId equals r.Id
                where rp.PermissionCode == permissionCode && r.IsActive
                orderby r.Id
                select r.Id)
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> TemplatesWithNewerVersionAsync(int projectId, CancellationToken ct)
        => await (
                from pt in db.ProjectTemplates.AsNoTracking()
                join t in db.Templates.AsNoTracking() on pt.TemplateId equals t.Id
                where pt.ProjectId == projectId
                      && db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                                      && v.Status == TemplateVersionStatus.Published
                                                      && v.Id > pt.CurrentTemplateVersionId)
                orderby t.Code
                select t.Code)
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public string ProjectLink(int projectId)
    {
        // ⚠ Вкладка життєвого циклу проєкту (`projectTabPath(id, 'lifecycle')`, клієнт).
        var path = string.Create(CultureInfo.InvariantCulture, $"/projects/{projectId}/lifecycle");
        var baseUrl = configuration[SheetWorkflowMailStore.PublicBaseUrlKey];
        return string.IsNullOrWhiteSpace(baseUrl) ? path : baseUrl.Trim().TrimEnd('/') + path;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectRolloverUserCard>> SearchUsersAsync(
        string? text, int limit, bool matchEmail, CancellationToken ct)
    {
        var query = db.Users.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(text))
        {
            var needle = text.Trim();
            query = matchEmail
                ? query.Where(u => u.UserName.Contains(needle)
                                   || u.DisplayName.Contains(needle)
                                   || (u.Email != null && u.Email.Contains(needle)))
                : query.Where(u => u.UserName.Contains(needle) || u.DisplayName.Contains(needle));
        }

        return await query
            .OrderByDescending(u => u.IsActive)
            .ThenBy(u => u.DisplayName)
            .ThenBy(u => u.Id)
            .Take(limit)
            .Select(u => new ProjectRolloverUserCard(u.Id, u.UserName, u.DisplayName, u.Email, u.IsActive))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Рядок таблиці (для <c>SqlQuery</c>).</summary>
    private sealed class Row
    {
        public int? UserId { get; set; }

        public int? RoleId { get; set; }

        public bool Email { get; set; }

        public bool MyTasks { get; set; }
    }
}
