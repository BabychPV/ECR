// src/Ecr.Infrastructure/Persistence/MyProjectTasksStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Реалізація <see cref="IMyProjectTasksStore"/> (✎ project-window, етап 6, §9 п.5): лише читання <c>doc.Project</c>,
/// <c>doc.ProjectRollover</c> і <c>calc.*</c>, кожен запит обмежений <c>Take</c>.
/// </summary>
public sealed class MyProjectTasksStore(EcrDbContext db) : IMyProjectTasksStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<MyTaskProject>> ListProjectsAsync(int take, CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => (p.Status == ProjectStatus.Draft || p.Status == ProjectStatus.Active) && !p.IsArchiving)
            .OrderByDescending(p => p.Id)
            .Take(take)
            .Select(p => new MyTaskProject(
                p.Id, p.Code, p.Status, p.PeriodStart, p.PeriodEnd, p.WindowOffsetDays, p.TimeZoneId, p.PredecessorProjectId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MyTaskMissingSource>> ListMissingYearSourcesAsync(
        IReadOnlyDictionary<int, short> projects, int take, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(projects);
        if (projects.Count == 0)
        {
            return [];
        }

        var ids = projects.Keys.ToList();

        // Активні потоки, прив'язані до проєктів, що читають документи-джерела (мають хоч один запис року).
        var bound = await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where ids.Contains(l.ProjectId)
                join s in db.CalcSubjects.AsNoTracking() on l.CalcSubjectId equals s.Id
                where s.IsActive && db.CalcSubjectSourceProjects.Any(x => x.CalcSubjectId == s.Id)
                orderby l.ProjectId, s.Id
                select new { l.ProjectId, SubjectId = s.Id, s.Code })
            .Take(take)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (bound.Count == 0)
        {
            return [];
        }

        var subjectIds = bound.Select(b => b.SubjectId).Distinct().ToList();
        var years = projects.Values.Distinct().ToList();
        var covered = (await db.CalcSubjectSourceProjects.AsNoTracking()
                .Where(x => subjectIds.Contains(x.CalcSubjectId) && years.Contains(x.Year))
                .Select(x => new { x.CalcSubjectId, x.Year })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(x => (x.CalcSubjectId, x.Year))
            .ToHashSet();

        return [.. bound
            .Where(b => !covered.Contains((b.SubjectId, projects[b.ProjectId])))
            .Select(b => new MyTaskMissingSource(b.ProjectId, b.SubjectId, b.Code))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MyTaskLastYearSource>> ListLastYearSourcesAsync(
        short fromYear, short toYear, int take, CancellationToken ct)
    {
        // ⚠ Один запит: останній рік потоку (немає запису пізнішого року), проєкт-джерело, його наступник (унікальний
        // фільтрований індекс — не більше одного) і рядок переходу року (ключ — попередник).
        var rows = await (
                from x in db.CalcSubjectSourceProjects.AsNoTracking()
                where x.Year >= fromYear && x.Year <= toYear
                      && !db.CalcSubjectSourceProjects.Any(n => n.CalcSubjectId == x.CalcSubjectId && n.Year > x.Year)
                join s in db.CalcSubjects.AsNoTracking() on x.CalcSubjectId equals s.Id
                where s.IsActive
                join p in db.Projects.AsNoTracking() on x.ProjectId equals p.Id
                orderby p.Id descending, s.Id
                select new
                {
                    SubjectId = s.Id,
                    s.Code,
                    x.Year,
                    ProjectId = p.Id,
                    ProjectCode = p.Code,
                    p.PeriodEnd,
                    p.TimeZoneId,
                    Rollover = db.ProjectRollovers.Any(r => r.PredecessorProjectId == p.Id),
                    SuccessorId = db.Projects
                        .Where(n => n.PredecessorProjectId == p.Id)
                        .Select(n => (int?)n.Id)
                        .FirstOrDefault(),
                })
            .Take(take)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => new MyTaskLastYearSource(
            r.SubjectId, r.Code, r.Year, r.ProjectId, r.ProjectCode, r.PeriodEnd, r.TimeZoneId, r.Rollover, r.SuccessorId))];
    }
}
