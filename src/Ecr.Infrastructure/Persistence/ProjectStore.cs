using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IProjectStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class ProjectStore(
    EcrDbContext db, IProjectWindowDefaults? windowDefaults = null, IProjectWindowResolver? windowResolver = null)
    : IProjectStore
{
    /// <summary>
    /// Рядок переліку: підсумок, JSON-маркер незавершеного видалення (✎ b29 AC-5) і поля вікна та власника
    /// (✎ project-window, етап 2).
    /// </summary>
    private sealed record ListRow(
        ProjectSummary Summary, string? PurgeJson, DateOnly PeriodStart, DateOnly PeriodEnd, int? WindowOffsetDays,
        int? OwnerUserId, string? OwnerDisplayName, Ecr.Domain.Enums.StreamEnforcement StreamEnforcement);

    /// <inheritdoc />
    public Task<PagedResult<ProjectSummary>> ListAsync(
        CursorRequest page, IReadOnlyCollection<int> visibleIds, CancellationToken ct)
        => ListAsync(page, visibleIds, [], userId: 0, ct);

    /// <inheritdoc />
    public Task<PagedResult<ProjectSummary>> ListAsync(
        CursorRequest page, IReadOnlyCollection<int> visibleIds, IReadOnlyCollection<int> ownOnlyIds, int userId, CancellationToken ct)
        => ListAsync(page, visibleIds, ownOnlyIds, userId, [], ct);

    /// <inheritdoc />
    public async Task<PagedResult<ProjectSummary>> ListAsync(
        CursorRequest page, IReadOnlyCollection<int> visibleIds, IReadOnlyCollection<int> ownOnlyIds, int userId,
        IReadOnlyCollection<long> alsoDocumentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(visibleIds);
        ArgumentNullException.ThrowIfNull(ownOnlyIds);

        if (visibleIds.Count == 0)
        {
            return new PagedResult<ProjectSummary>([], null, TotalCount: null);
        }

        var after = Cursor.Decode(page.Cursor);

        // Періоди не завантажуються — рахується лише їхня кількість. Повний
        // граф на сотні проєктів дав би сотні тисяч рядків заради двох колонок
        // на екрані.
        var rows = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id > after && visibleIds.Contains(p.Id))
            .OrderBy(p => p.Id)
            .Take(page.Limit + 1)
            .Select(p => new ListRow(
                new ProjectSummary(
                    p.Id,
                    p.Code,
                    p.Status,
                    p.TimeZoneId,
                    p.PeriodKind,
                    p.CurrentPeriodId,
                    db.Periods.Count(period => period.ProjectId == p.Id),
                    db.Documents.Count(document => document.ProjectId == p.Id
                                                   && (!ownOnlyIds.Contains(p.Id) || document.CreatedByUserId == userId || alsoDocumentIds.Contains(document.Id))),
                    p.DocumentAccessMode),

                // ✎ b29 AC-5: JSON тягнеться лише коли в ньому є маркер «видалення не завершено».
                p.ExternalSettingsJson != null && p.ExternalSettingsJson.Contains(ProjectPurgeProgress.MarkerProperty)
                    ? p.ExternalSettingsJson
                    : null,
                p.PeriodStart,
                p.PeriodEnd,
                p.WindowOffsetDays,
                p.OwnerUserId,
                db.Users.Where(u => u.Id == p.OwnerUserId).Select(u => u.DisplayName).FirstOrDefault(),
                p.StreamEnforcement))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var hasMore = rows.Count > page.Limit;
        var items = new List<ProjectSummary>(Math.Min(rows.Count, page.Limit));
        foreach (var r in rows.Take(page.Limit))
        {
            // ✎ project-window (етап 2): чинне вікно — тим самим резолвером, що й стани періодів.
            var window = await windowResolver
                .ResolveAsync(
                    windowDefaults,
                    new ProjectWindowFacts(r.PeriodStart, r.PeriodEnd, r.WindowOffsetDays, r.Summary.TimeZoneId),
                    ct)
                .ConfigureAwait(false);
            items.Add(r.Summary with
            {
                PurgeIncomplete = ProjectPurgeProgress.Parse(r.PurgeJson),
                OwnerUserId = r.OwnerUserId,
                OwnerDisplayName = r.OwnerDisplayName,
                WindowOffsetDays = r.WindowOffsetDays,
                WindowOffsetSource = window.Source,
                EffectiveWindowOffsetDays = window.OffsetDays,
                WindowEndsAtUtc = window.EndsAtUtc,
                StreamEnforcement = r.StreamEnforcement,
            });
        }

        return new PagedResult<ProjectSummary>(
            items, hasMore ? Cursor.Encode(items[^1].Id) : null, TotalCount: null);
    }

    /// <summary>Рядок фактів видалення (сирий SQL: історія лежить у таблицях без сутностей у цьому контексті).</summary>
    private sealed class DeletionRow
    {
        public string Code { get; set; } = string.Empty;

        public int Status { get; set; }

        public int TemplateVersionId { get; set; }

        public int DocumentCount { get; set; }

        public int HistoryCount { get; set; }
    }

    /// <inheritdoc />
    public async Task<ProjectDeletionFacts?> GetDeletionFactsAsync(int projectId, CancellationToken ct)
    {
        var row = await db.Database
            .SqlQuery<DeletionRow>(
                $"""
                 SELECT p.Code AS Code,
                        CAST(p.Status AS int) AS Status,
                        p.TemplateVersionId AS TemplateVersionId,
                        (SELECT COUNT(*) FROM doc.Document d WHERE d.ProjectId = p.Id) AS DocumentCount,
                        (SELECT COUNT(*) FROM calc.CalculationRun r WHERE r.ProjectId = p.Id)
                      + (SELECT COUNT(*) FROM itg.ArchiveRun a WHERE a.ProjectId = p.Id)
                      + (SELECT COUNT(*) FROM calc.RecalculationApproval ra WHERE ra.ProjectId = p.Id) AS HistoryCount
                   FROM doc.Project p
                  WHERE p.Id = {projectId}
                 """)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return row is null
            ? null
            : new ProjectDeletionFacts(
                row.Code, (Domain.Enums.ProjectStatus)row.Status, row.TemplateVersionId, row.DocumentCount, row.HistoryCount);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Порядок — за зовнішніми ключами (усі <c>NO ACTION</c>): спершу посилання проєкту на поточний період, далі
    /// кроки маршруту → маршрут, прив'язки версій, журнал змін вікна, періоди, гранти на проєкт, сам проєкт. Транзакцію відкриває
    /// викликач (разом із записом журналу).
    /// ✎ project-window (етап 5, §8.3): разом із проєктом ідуть його прив'язки потоків і записи «проєкт-джерело на рік»
    /// (чернетка наступного року отримує їх при створенні); рядок переходу попередника стає <c>DeletedByUser</c> —
    /// завдання таку чернетку не відновлює (рішення 20-A); власний рядок переходу й посилання наступника знімаються.
    /// </remarks>
    public async Task DeleteAsync(int projectId, CancellationToken ct)
    {
        await db.Database
            .ExecuteSqlAsync(
                $"""
                 UPDATE doc.Project SET CurrentPeriodId = NULL WHERE Id = {projectId};
                 DELETE st FROM wf.ApprovalStep st
                   JOIN wf.ApprovalRoute r ON r.Id = st.ApprovalRouteId
                  WHERE r.ProjectId = {projectId};
                 DELETE FROM wf.ApprovalRoute WHERE ProjectId = {projectId};
                 DELETE FROM doc.ProjectTemplateVersion WHERE ProjectId = {projectId};
                 DELETE FROM doc.ProjectTemplate WHERE ProjectId = {projectId};
                 DELETE FROM doc.ProjectWindowChange WHERE ProjectId = {projectId};
                 DELETE d FROM doc.OwnerStandInDocument d
                   JOIN doc.OwnerStandIn s ON s.Id = d.StandInId
                  WHERE s.ProjectId = {projectId};
                 DELETE FROM doc.OwnerStandIn WHERE ProjectId = {projectId};
                 DELETE FROM calc.CalcSubjectProjectFilter WHERE ProjectId = {projectId};
                 DELETE FROM calc.CalcSubjectProject WHERE ProjectId = {projectId};
                 DELETE FROM calc.CalcSubjectSourceProject WHERE ProjectId = {projectId};
                 UPDATE doc.ProjectRollover
                    SET SuccessorProjectId = NULL, Status = {(byte)Domain.Enums.ProjectRolloverStatus.DeletedByUser},
                        ActivatedAt = NULL, RemindedAt = NULL, Message = NULL
                  WHERE SuccessorProjectId = {projectId};
                 DELETE FROM doc.ProjectRollover WHERE PredecessorProjectId = {projectId};
                 UPDATE doc.Project SET PredecessorProjectId = NULL WHERE PredecessorProjectId = {projectId};
                 DELETE FROM doc.Period WHERE ProjectId = {projectId};
                 DELETE FROM sec.ResourceGrant WHERE ResourceKind = {(int)Domain.Enums.ResourceKind.Project} AND ResourceId = {projectId};
                 DELETE FROM doc.Project WHERE Id = {projectId};
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectRoleScopeRemoval>> RemoveFromRoleScopesAsync(int projectId, CancellationToken ct)
    {
        // Груба вибірка за входженням числа в JSON; точну належність вирішує розбір області.
        var needle = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var candidates = await db.RoleAssignments
            .Where(a => a.ScopeJson != null && a.ScopeJson.Contains(needle))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var changes = new List<ProjectRoleScopeRemoval>();
        foreach (var assignment in candidates)
        {
            if (Domain.Entities.Security.RoleAssignmentScope.TryParse(assignment.ScopeJson!) is not { } scope
                || !scope.Includes(projectId))
            {
                continue;
            }

            var before = assignment.ScopeJson!;
            var rest = scope.Without(projectId);
            if (rest is null)
            {
                // ⛔ Єдиний проєкт області: зняти область — роль діяла б скрізь. Призначення видаляється.
                db.RoleAssignments.Remove(assignment);
            }
            else
            {
                assignment.SetScope(rest);
            }

            changes.Add(new ProjectRoleScopeRemoval(
                assignment.Id, assignment.RoleId, assignment.UserId, assignment.PrincipalSid, rest is null, before));
        }

        return changes;
    }
}
