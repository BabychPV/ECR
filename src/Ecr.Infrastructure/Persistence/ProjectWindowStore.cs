// src/Ecr.Infrastructure/Persistence/ProjectWindowStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IProjectWindowStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class ProjectWindowStore(EcrDbContext db) : IProjectWindowStore
{
    /// <inheritdoc />
    public void AddChange(ProjectWindowChange change) => db.ProjectWindowChanges.Add(change);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Project>> ListInheritingProjectsAsync(CancellationToken ct)
        => await db.Projects
            .Where(p => p.WindowOffsetDays == null)
            .OrderBy(p => p.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectTemplateWindowRow>> ListInheritingTemplateOffsetsAsync(CancellationToken ct)
        => await (
                from pt in db.ProjectTemplates.AsNoTracking()
                where pt.WindowOffsetDays != null
                join p in db.Projects.AsNoTracking() on pt.ProjectId equals p.Id
                where p.WindowOffsetDays == null && p.Status != ProjectStatus.Archived
                join t in db.Templates.AsNoTracking() on pt.TemplateId equals t.Id
                orderby pt.ProjectId, pt.Id
                select new ProjectTemplateWindowRow(pt.ProjectId, pt.Id, pt.TemplateId, t.Code, pt.WindowOffsetDays!.Value))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<string?> ReadSettingAsync(string key, CancellationToken ct)
        => await db.Database
            .SqlQuery<string?>($"SELECT Value AS [Value] FROM sys_ecr.SystemSetting WHERE [Key] = {key}")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task WriteSettingAsync(
        string key, string value, string description, int byUserId, DateTime at, CancellationToken ct)
    {
        // ⚠ Як у SessionSettingsStore: UPDATE, за відсутності рядка — INSERT, під UPDLOCK/HOLDLOCK.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE sys_ecr.SystemSetting WITH (UPDLOCK, HOLDLOCK)
               SET Value = {value}, ModifiedAt = {at}, ModifiedByUserId = {byUserId}
             WHERE [Key] = {key};
            IF @@ROWCOUNT = 0
                INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId)
                VALUES ({key}, {value}, {description}, {at}, {byUserId});
            """,
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ProjectWindowFacts?> FindFactsAsync(int projectId, CancellationToken ct)
    {
        var row = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.PeriodStart, p.PeriodEnd, p.WindowOffsetDays, p.TimeZoneId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return row is null ? null : new ProjectWindowFacts(row.PeriodStart, row.PeriodEnd, row.WindowOffsetDays, row.TimeZoneId);
    }

    /// <inheritdoc />
    public async Task<string?> FindUserDisplayNameAsync(int userId, CancellationToken ct)
        => await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.DisplayName)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
}
