// src/Ecr.Infrastructure/Persistence/ProjectRolloverStore.cs
using System.Globalization;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ project-window (план 12.12, етап 5, §8.2): реалізація <see cref="IProjectRolloverStore"/> над
/// <see cref="EcrDbContext"/>.
/// </summary>
public sealed class ProjectRolloverStore(EcrDbContext db) : IProjectRolloverStore
{
    /// <inheritdoc />
    public async Task<bool> LockPredecessorAsync(int projectId, CancellationToken ct)
    {
        // ⚠ UPDLOCK + HOLDLOCK на рядок проєкту — до кінця транзакції викликача (той самий прийом, що в
        // PeriodStore.LockProjectCalendarAsync).
        await db.Database.ExecuteSqlAsync(
            $"""
            DECLARE @locked int;
            SELECT @locked = Id FROM doc.Project WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE Id = {projectId};
            """,
            ct).ConfigureAwait(false);

        return await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ProjectRollover?> FindAsync(int predecessorProjectId, CancellationToken ct)
        => await db.ProjectRollovers
            .FirstOrDefaultAsync(r => r.PredecessorProjectId == predecessorProjectId, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(ProjectRollover rollover) => db.ProjectRollovers.Add(rollover);

    /// <inheritdoc />
    public async Task<ProjectRolloverLink?> FindSuccessorAsync(int predecessorProjectId, CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.PredecessorProjectId == predecessorProjectId)
            .Select(p => new ProjectRolloverLink(p.Id, p.Code, p.Status))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<ProjectRolloverLink?> FindLinkAsync(int projectId, CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new ProjectRolloverLink(p.Id, p.Code, p.Status))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> CodeExistsAsync(string code, CancellationToken ct)
        => await db.Projects.AsNoTracking().AnyAsync(p => p.Code == code, ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<ProjectRolloverCopy> CopyBoundSettingsAsync(Project source, Project successor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(successor);

        var routes = await CopyRoutesAsync(source, successor, ct).ConfigureAwait(false);
        var grants = await CopyGrantsAsync(source.Id, successor.Id, ct).ConfigureAwait(false);
        var scopes = await ExtendRoleScopesAsync(source.Id, successor.Id, ct).ConfigureAwait(false);
        var (bindings, bindingsSkipped) = await CopyStreamBindingsAsync(source, successor, ct).ConfigureAwait(false);
        var (sources, sourcesSkipped) = await CopySourceProjectsAsync(source.Id, successor, ct).ConfigureAwait(false);

        return new ProjectRolloverCopy(routes, grants, scopes.Count, bindings, bindingsSkipped, sources, sourcesSkipped)
        {
            RoleScopeChanges = scopes,
        };
    }

    /// <summary>
    /// Маршрути погодження рівня проєкту — з кроками. Код: маршрут області (<c>PRJ_{id}…</c>) отримує код області
    /// наступника; решта — <c>&lt;код&gt;_РРРР</c> (<c>UQ_ApprovalRoute</c>).
    /// </summary>
    private async Task<int> CopyRoutesAsync(Project source, Project successor, CancellationToken ct)
    {
        var routes = await db.ApprovalRoutes
            .Include(r => r.Steps)
            .Where(r => r.ProjectId == source.Id)
            .OrderBy(r => r.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var year = successor.PeriodStart.Year.ToString("D4", CultureInfo.InvariantCulture);
        foreach (var route in routes)
        {
            var oldScopeCode = ApprovalRoute.ScopeCode(source.Id, route.TemplateId);
            var scoped = route.TemplateVersionId is null && string.Equals(route.Code, oldScopeCode, StringComparison.Ordinal);
            var newScopeCode = ApprovalRoute.ScopeCode(successor.Id, route.TemplateId);
            var code = scoped ? newScopeCode : $"{route.Code}_{year}";

            // ⚠ Код зайнятий або задовгий — запасний, унікальний за Id наступника (у межах 64 символів).
            if (!EcrCode.TryCreate(code, out var ecrCode)
                || await db.ApprovalRoutes.AnyAsync(r => r.Code == code, ct).ConfigureAwait(false))
            {
                ecrCode = EcrCode.Create($"{newScopeCode}_R{route.Id.ToString(CultureInfo.InvariantCulture)}");
            }

            // Назва маршруту області — її ж код (так її створює екран); решта назв переноситься як є.
            var name = scoped
                ? new LocalizedText(route.NameL10n.Values.ToDictionary(
                    v => v.Key,
                    v => string.Equals(v.Value, oldScopeCode, StringComparison.Ordinal) ? newScopeCode : v.Value,
                    StringComparer.OrdinalIgnoreCase))
                : route.NameL10n;

            var copy = new ApprovalRoute(ecrCode, name, successor.Id, route.TemplateVersionId, route.TemplateId);
            db.ApprovalRoutes.Add(copy);
            foreach (var step in route.Steps.OrderBy(s => s.Ordinal))
            {
                copy.AddStep(step.RoleId, step.IsOptional);
            }
        }

        return routes.Count;
    }

    /// <summary>Доступи <c>Project</c> — надані й заборонені — тим самим ролям на наступника (рішення 21-A).</summary>
    private async Task<int> CopyGrantsAsync(int sourceId, int successorId, CancellationToken ct)
    {
        var grants = await db.ResourceGrants.AsNoTracking()
            .Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == sourceId)
            .OrderBy(g => g.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var grant in grants)
        {
            db.ResourceGrants.Add(new ResourceGrant(grant.RoleId, ResourceKind.Project, successorId, grant.Level, grant.IsDeny));
        }

        return grants.Count;
    }

    /// <summary>
    /// Області дії ролей: наступник додається всюди, де був попередник (21-A). Аркуші не змінюються; зіпсована область
    /// (не розбирається) лишається як є.
    /// </summary>
    /// <remarks>
    /// ⛔ Рішення власника 14.12, варіант B. Рядок призначення лишається один (<c>UQ_RoleAssignment_User/_Sid</c>, Q-222),
    /// а межі періодів — окремі на проєкт: межі попередника (спільні чи власні) НЕ змінюються, наступник дістає ВЛАСНІ
    /// межі в <c>projectPeriods</c> — межі попередника, зсунуті на рік (202601–202612 → 202701–202712). Область без меж —
    /// наступник просто додається. Повторний перехід нічого не зсуває: область, де наступник уже є, пропускається —
    /// так само й рядки, які встиг змінити попередній варіант (спільна верхня межа +1 рік, наступник уже в переліку).
    /// </remarks>
    private async Task<List<ProjectRolloverScopeChange>> ExtendRoleScopesAsync(int sourceId, int successorId, CancellationToken ct)
    {
        var needle = sourceId.ToString(CultureInfo.InvariantCulture);
        var candidates = await db.RoleAssignments
            .Where(a => a.ScopeJson != null && a.ScopeJson.Contains(needle))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var extended = new List<ProjectRolloverScopeChange>();
        foreach (var assignment in candidates)
        {
            if (RoleAssignmentScope.TryParse(assignment.ScopeJson!) is not { } scope
                || !scope.Includes(sourceId)
                || scope.Includes(successorId))
            {
                continue;
            }

            RoleAssignmentScope widened;
            try
            {
                widened = scope.WithSuccessor(sourceId, successorId);
            }
            catch (Domain.Abstractions.DomainException)
            {
                // Зсунута на рік межа — не ключ періоду: область лишається як є (наступника додасть адміністратор).
                continue;
            }

            assignment.SetScope(widened);
            var bounds = widened.PeriodsFor(successorId);
            extended.Add(new ProjectRolloverScopeChange(
                assignment.Id, assignment.RoleId, assignment.UserId, assignment.PrincipalSid, bounds.From?.Value, bounds.To?.Value));
        }

        return extended;
    }

    /// <summary>
    /// Прив'язки потоків зі зміщеннями читання. Прив'язка, що з наступником порушила б правило «один потік — один
    /// об'єкт» (<see cref="StreamBindingRule"/>), не переноситься — її додає адміністратор вручну. Довідкові потоки
    /// правилу не підлягають.
    /// </summary>
    private async Task<(int Copied, int Skipped)> CopyStreamBindingsAsync(Project source, Project successor, CancellationToken ct)
    {
        var links = await db.CalcSubjectProjects.AsNoTracking()
            .Where(l => l.ProjectId == source.Id)
            .OrderBy(l => l.CalcSubjectId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (links.Count == 0)
        {
            return (0, 0);
        }

        var subjectIds = links.Select(l => l.CalcSubjectId).ToList();
        var bound = await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where subjectIds.Contains(l.CalcSubjectId)
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                select new { l.CalcSubjectId, p.Id, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.StreamEnforcement })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Довідковий потік (без методології потоку й без методології в правилах рядка) правилу не підлягає — переноситься
        // завжди (рішення людини 13.12; те саме визначення, що в CalcSubjectStreamService.EnsureOneObjectAsync).
        var computed = await db.CalcSubjects.AsNoTracking()
            .Where(s => subjectIds.Contains(s.Id)
                        && (s.MethodologyId != null
                            || db.CalcSubjectMethodologyRules.Any(r => r.CalcSubjectId == s.Id)))
            .Select(s => s.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var candidate = new StreamBindingProject(
            successor.Id, successor.Code, successor.PeriodStart, successor.PeriodEnd, successor.TimeZoneId,
            successor.StreamEnforcement == StreamEnforcement.Enforced);

        var copied = 0;
        var skipped = 0;
        foreach (var link in links)
        {
            var projects = bound
                .Where(b => b.CalcSubjectId == link.CalcSubjectId)
                .Select(b => new StreamBindingProject(
                    b.Id, b.Code, b.PeriodStart, b.PeriodEnd, b.TimeZoneId, b.StreamEnforcement == StreamEnforcement.Enforced))
                .Append(candidate)
                .ToList();
            if (computed.Contains(link.CalcSubjectId) && StreamBindingRule.FirstViolation(projects) is not null)
            {
                skipped++;
                continue;
            }

            db.CalcSubjectProjects.Add(
                new CalcSubjectProject(link.CalcSubjectId, successor.Id, link.OffsetBeforeDays, link.OffsetAfterDays));
            copied++;
        }

        return (copied, skipped);
    }

    /// <summary>
    /// Проєкт-джерело документів на рік наступника (§7.7): де джерелом був попередник — на новий рік джерелом стає
    /// наступник. Запис на той рік уже є — не змінюється.
    /// </summary>
    private async Task<(int Copied, int Skipped)> CopySourceProjectsAsync(int sourceId, Project successor, CancellationToken ct)
    {
        var year = (short)successor.PeriodStart.Year;
        var subjectIds = await db.CalcSubjectSourceProjects.AsNoTracking()
            .Where(s => s.ProjectId == sourceId)
            .Select(s => s.CalcSubjectId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (subjectIds.Count == 0)
        {
            return (0, 0);
        }

        var taken = await db.CalcSubjectSourceProjects.AsNoTracking()
            .Where(s => s.Year == year && subjectIds.Contains(s.CalcSubjectId))
            .Select(s => s.CalcSubjectId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var copied = 0;
        foreach (var subjectId in subjectIds.Except(taken).Order())
        {
            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subjectId, year, successor.Id));
            copied++;
        }

        return (copied, taken.Count);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectRolloverCandidate>> ListCandidatesAsync(CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.Status == ProjectStatus.Active
                        && !db.ProjectRollovers.Any(r => r.PredecessorProjectId == p.Id))
            .OrderBy(p => p.Id)
            .Select(p => new ProjectRolloverCandidate(
                p.Id, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.RolloverEnabled, p.RolloverLeadDays))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectRolloverPending>> ListPendingAsync(CancellationToken ct)
    {
        var rows = await (
                from r in db.ProjectRollovers.AsNoTracking()
                where r.ActivatedAt == null
                join p in db.Projects.AsNoTracking() on r.PredecessorProjectId equals p.Id
                orderby r.PredecessorProjectId
                select new { r.PredecessorProjectId, p.Code, p.TimeZoneId, r.TargetYear, r.Status, r.RemindedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(r => r.PredecessorProjectId).ToList();
        var successors = await db.Projects.AsNoTracking()
            .Where(p => p.PredecessorProjectId != null && ids.Contains(p.PredecessorProjectId.Value))
            .Select(p => new { Predecessor = p.PredecessorProjectId!.Value, p.Id, p.Code, p.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var byPredecessor = successors.ToDictionary(s => s.Predecessor, s => new ProjectRolloverLink(s.Id, s.Code, s.Status));

        return [.. rows.Select(r => new ProjectRolloverPending(
            r.PredecessorProjectId, r.Code, r.TimeZoneId, r.TargetYear, r.Status, r.RemindedAt,
            byPredecessor.GetValueOrDefault(r.PredecessorProjectId)))];
    }

    /// <inheritdoc />
    public async Task<int> CountUnownedStreamRowsAsync(int predecessorProjectId, int year, CancellationToken ct)
    {
        var (from, to) = ((year * 100) + 1, (year * 100) + 12);
        var (first, last) = (new DateOnly(year, 1, 1), new DateOnly(year, 12, 31));

        // Розрахунковий потік (є методологія потоку чи правило рядка) попередника; власник місяця — АКТИВНИЙ проєкт
        // прив'язки, у дати якого потрапляє рік (проєкти на календарний рік, тож рік цілком).
        return await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.ProjectId == predecessorProjectId
                join s in db.CalcSubjects.AsNoTracking() on l.CalcSubjectId equals s.Id
                where s.MethodologyId != null || db.CalcSubjectMethodologyRules.Any(r => r.CalcSubjectId == s.Id)
                where !db.CalcSubjectProjects.Any(o =>
                    o.CalcSubjectId == l.CalcSubjectId
                    && db.Projects.Any(p =>
                        p.Id == o.ProjectId && p.Status == ProjectStatus.Active && p.PeriodStart <= first && p.PeriodEnd >= last))
                join row in db.CalcSubjectSourceRows.AsNoTracking() on l.CalcSubjectId equals row.CalcSubjectId
                where row.PeriodKey >= @from && row.PeriodKey <= to
                select row.RowKey)
            .CountAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool?> HasPartitionBoundaryAsync(int periodKey, CancellationToken ct)
    {
        // ⚠ Той самий запит, що в PartitionCheckJob: межі pf_ByPeriodKey; немає функції — запасу як поняття немає.
        var max = await db.Database
            .SqlQuery<int?>($"""
                SELECT MAX(CAST(rv.value AS int)) AS Value
                FROM sys.partition_functions pf
                LEFT JOIN sys.partition_range_values rv ON rv.function_id = pf.function_id
                WHERE pf.name = N'pf_ByPeriodKey'
                GROUP BY pf.function_id
                """)
            .OrderBy(v => v)
            .Take(1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return max.Count == 0 ? null : max[0] >= periodKey;
    }

    /// <inheritdoc />
    public async Task<ProjectActivationFacts> ActivationFactsAsync(Project project, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        var id = project.Id;
        var templates = await db.ProjectTemplates.CountAsync(t => t.ProjectId == id, ct).ConfigureAwait(false);
        var routes = await db.ApprovalRoutes.CountAsync(r => r.ProjectId == id, ct).ConfigureAwait(false);
        var bindings = await db.CalcSubjectProjects.CountAsync(l => l.ProjectId == id, ct).ConfigureAwait(false);
        if (project.PredecessorProjectId is not { } predecessorId)
        {
            return new ProjectActivationFacts(templates, routes, bindings, 0, 0);
        }

        var previous = await db.CalcSubjectProjects.CountAsync(l => l.ProjectId == predecessorId, ct).ConfigureAwait(false);
        var year = (short)project.PeriodStart.Year;
        var missing = await db.CalcSubjectSourceProjects
            .CountAsync(
                s => s.ProjectId == predecessorId
                     && !db.CalcSubjectSourceProjects.Any(n => n.CalcSubjectId == s.CalcSubjectId && n.Year == year),
                ct)
            .ConfigureAwait(false);

        return new ProjectActivationFacts(templates, routes, bindings, previous, missing);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListBoundStreamIdsAsync(int projectId, CancellationToken ct)
        => await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.ProjectId == projectId
                join s in db.CalcSubjects.AsNoTracking() on l.CalcSubjectId equals s.Id
                where s.IsActive
                orderby s.Id
                select s.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public void DiscardChanges() => db.ChangeTracker.Clear();
}
