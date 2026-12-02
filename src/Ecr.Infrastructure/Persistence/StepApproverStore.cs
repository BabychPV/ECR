// src/Ecr.Infrastructure/Persistence/StepApproverStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// AN-59 (варіант C, D-466): <see cref="IStepApproverStore"/> над <see cref="EcrDbContext"/> — три звернення до бази
/// на ВЕСЬ виклик, скільки б користувачів не мала роль кроку.
/// </summary>
/// <remarks>
/// ⚠ Лише передфільтр, як і <c>SheetWorkflowMailStore</c>: роль кроку + непорожній не-Deny грант рівня ≥ Approve
/// на проєкт (або на один із поданих аркушів), призначення, активний користувач; плюс учасники документа з
/// наданням Approve. Область ролі (ScopeJson) і заборони, вікна доступу — справа рішення про затвердження.
/// ✎ b27: строки дії призначення УЖЕ враховано тут (<c>RoleValidityCalendar</c> — доба в поясі проєкту, межі включні):
/// призначення, що ще/вже не діє, кандидата не дає й не займає місця в ліміті. Плата — ще одне звернення (пояси проєктів).
/// ⛔ Порядок кандидатів — за Id користувача (детермінований), ліміт — на рядки «користувач × роль».
/// </remarks>
public sealed class StepApproverStore(EcrDbContext db, IClock clock, IWorkflowStore workflow)
    : IStepApproverStore
{
    /// <inheritdoc />
    public async Task<StepApproverFacts?> LoadAsync(long documentId, int periodKey, int maxCandidates, CancellationToken ct)
    {
        // 1) Подані аркуші й копії документа за період + проєкт і версія шаблону ПЕРІОДУ (як у CurrentApprovalStepAsync).
        var states = await (
                from s in db.ApprovalStates.AsNoTracking()
                join d in db.Documents.AsNoTracking() on s.DocumentId equals d.Id
                join sd in db.SheetDefs.AsNoTracking() on s.SheetDefId equals sd.Id
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where s.DocumentId == documentId && s.PeriodKey == periodKey && s.Status == DocumentStatus.Submitted
                select new
                {
                    s.SheetDefId,
                    s.SheetCopyId,
                    s.CurrentStepId,
                    sd.Code,
                    d.ProjectId,
                    d.CreatedByUserId,
                    // ✎ P-1129-ACCESS (3a): режим проєкту — тим самим зверненням.
                    OwnerScoped = p.DocumentAccessMode == DocumentAccessMode.OwnerScoped,
                    // ✎ B74 P2: шкала шаблону документа напряму; NULL TemplateId — основний шаблон (як досі).
                    TemplateVersionId = d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, periodKey)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey),
                })
            .ToListAsync(ct).ConfigureAwait(false);
        if (states.Count == 0)
        {
            return null;
        }

        // 2) Маршрут — один на документ і період (версія періоду спільна для всіх його аркушів); крок кожного аркуша — за
        // його CurrentStepId доменним правилом (`StepAt`), без маршруту — роль не вимагається (одноетапне затвердження).
        var projectId = states[0].ProjectId;

        // ✎ P-1129-ACCESS (3a): у режимі власника маршрут не читається — погоджує власник документа і суперкористувач
        // (ApproveAny ∧ ViewAll); їх і пропонуємо рішенню (`CanApproveManyAsync`), учасників Approve — ні (R4).
        if (states[0].OwnerScoped)
        {
            return await OwnerModeAsync(
                [.. states.Select(s => new SubmittedStepRef(s.SheetDefId, s.SheetCopyId, null, null))],
                states[0].CreatedByUserId, projectId, maxCandidates, ct).ConfigureAwait(false);
        }

        var route = await workflow.FindRouteAsync(projectId, states[0].TemplateVersionId, ct).ConfigureAwait(false);
        var hasRoute = route is not null && route.Steps.Count > 0;

        // ✎ B155: крок маршруту ШАБЛОНУ задовольняє й загальний Approver — той самий вибір, що в рішенні.
        var alternative = hasRoute && route!.AllowsGeneralApprover
            ? await workflow.GeneralApproverRoleIdAsync(ct).ConfigureAwait(false)
            : null;

        var steps = states
            .Select(s => new SubmittedStepRef(
                s.SheetDefId, s.SheetCopyId, hasRoute ? route!.StepAt(s.CurrentStepId)?.RoleId : null, alternative))
            .Where(s => !hasRoute || s.RoleId is not null)
            .ToList();
        if (steps.Count == 0)
        {
            return new StepApproverFacts([], [], Capped: false);
        }

        var stepRoleIds = steps.Where(s => s.RoleId is not null).Select(s => s.RoleId!.Value)
            .Concat(alternative is { } general && hasRoute ? [general] : [])
            .Distinct().ToList();
        var anyOneStage = steps.Any(s => s.RoleId is null);
        var sheetIds = steps.Select(s => s.SheetDefId).Distinct().ToList();
        var sheetCodes = states.Select(s => s.Code).Distinct().ToList();
        var now = clock.UtcNow;

        // 3) Кандидати з іменами одним запитом: носії ролі кроку (або, без маршруту, будь-якої ролі з грантом Approve)
        // ∪ учасники документа з наданням Approve. Рядки «користувач × роль» (RoleId = null — учасник), ліміт + 1,
        // щоб побачити обрізання.
        var approveGrants = db.ResourceGrants.AsNoTracking()
            .Where(g => !g.IsDeny && g.Level >= GrantLevel.Approve
                        && ((g.ResourceKind == ResourceKind.Project && g.ResourceId == projectId)
                            || (g.ResourceKind == ResourceKind.Sheet && sheetIds.Contains(g.ResourceId))));

        var (lastExpired, firstNotYet) = CoarseToday(now);
        var holders =
            from a in db.RoleAssignments.AsNoTracking()
            join u in db.Users.AsNoTracking() on a.UserId equals u.Id
            where u.IsActive
                  && (stepRoleIds.Contains(a.RoleId) || anyOneStage)
                  && approveGrants.Any(g => g.RoleId == a.RoleId)
                  && (a.ValidFrom == null || a.ValidFrom < firstNotYet)
                  && (a.ValidTo == null || a.ValidTo > lastExpired)
            select new Row
            {
                UserId = u.Id, DisplayName = u.DisplayName, RoleId = (int?)a.RoleId,
                ScopeJson = a.ScopeJson, ValidFrom = a.ValidFrom, ValidTo = a.ValidTo,
            };

        var participants =
            from ea in db.EditAssignments.AsNoTracking()
            join r in db.EditAssignmentRecipients.AsNoTracking() on ea.Id equals r.AssignmentId
            join u in db.Users.AsNoTracking() on r.UserId equals u.Id
            where ea.DocumentId == documentId
                  && u.IsActive
                  && ea.Level == GrantLevel.Approve
                  && (ea.SheetCode == null || sheetCodes.Contains(ea.SheetCode))
                  && (ea.PeriodKeyValue == null || ea.PeriodKeyValue == periodKey)
                  && (ea.ExpiresAt == null || ea.ExpiresAt > now)
            select new Row
            {
                UserId = u.Id, DisplayName = u.DisplayName, RoleId = (int?)null,
                ScopeJson = (string?)null, ValidFrom = (DateOnly?)null, ValidTo = (DateOnly?)null,
            };

        var all = await holders.Union(participants)
            .OrderBy(x => x.UserId).ThenBy(x => x.RoleId)
            .ToListAsync(ct).ConfigureAwait(false);

        // ✎ b27 (role-dates-mail): носій, чия роль ще/вже не діє в проєкті документа, не кандидат і не займає місця в
        // ліміті — те саме правило, що в профілі доступу (`RoleValidityCalendar`). Учасники (RoleId = null) без дат.
        var rows = await EffectiveAsync(all, projectId, ct).ConfigureAwait(false);
        var capped = rows.Count > maxCandidates;

        return new StepApproverFacts(
            steps,
            [.. rows.Take(maxCandidates).Select(x => new StepApproverCandidate(x.UserId, x.DisplayName, x.RoleId))],
            capped);
    }

    /// <summary>
    /// ✎ b28 (огляд R3, AC-2): ГРУБИЙ фільтр дат у SQL — «сьогодні» в будь-якому поясі (UTC−12…UTC+14) лежить у
    /// [дата UTC − 1; дата UTC + 1]. Призначення, чий (включний) кінець не пізніше дати UTC − 2 або початок не раніше
    /// дати UTC + 2, не діє ніде й не переноситься з бази. Точне правило (доба в поясі проєкту, <c>RoleValidityCalendar</c>)
    /// — і далі в <see cref="EffectiveAsync"/>; ліміт — після нього.
    /// </summary>
    /// <param name="utcNow">Момент (UTC).</param>
    private static (DateOnly LastExpired, DateOnly FirstNotYet) CoarseToday(DateTime utcNow)
    {
        var today = DateOnly.FromDateTime(utcNow);
        return (today.AddDays(-2), today.AddDays(2));
    }

    /// <summary>Рядки, чиє призначення діє зараз у проєкті (учасники без ролі — завжди); ліміт — вище, на цьому списку.</summary>
    private async Task<List<Row>> EffectiveAsync(List<Row> rows, int projectId, CancellationToken ct)
    {
        if (!rows.Exists(r => r.RoleId is not null))
        {
            return rows;
        }

        var calendar = await Security.RoleValidityZones.LoadAsync(db, clock.UtcNow, ct).ConfigureAwait(false);

        // Дублів «користувач × роль» немає: унікальні індекси призначень (Q-222), а учасники (RoleId = null) вже різні в UNION.
        return rows.FindAll(
            r => r.RoleId is null || calendar.IsEffectiveIn(r.ScopeJson, r.ValidFrom, r.ValidTo, projectId));
    }

    /// <summary>Кандидати режиму власника: власник документа ∪ носії ролей з ApproveAny і ViewAll (активні).</summary>
    private async Task<StepApproverFacts> OwnerModeAsync(
        List<SubmittedStepRef> steps, int ownerUserId, int projectId, int maxCandidates, CancellationToken ct)
    {
        var supervisorRoles = db.RolePermissions.AsNoTracking()
            .Where(rp => rp.PermissionCode == Application.Security.AccessProfile.ApproveAnyPermission
                         && db.RolePermissions.Any(v => v.RoleId == rp.RoleId
                                                        && v.PermissionCode == Application.Security.AccessProfile.ViewAllPermission))
            .Select(rp => rp.RoleId);

        var owner =
            from u in db.Users.AsNoTracking()
            where u.IsActive && u.Id == ownerUserId
            select new Row
            {
                UserId = u.Id, DisplayName = u.DisplayName, RoleId = (int?)null,
                ScopeJson = (string?)null, ValidFrom = (DateOnly?)null, ValidTo = (DateOnly?)null,
            };

        var (lastExpired, firstNotYet) = CoarseToday(clock.UtcNow);
        var supervisors =
            from a in db.RoleAssignments.AsNoTracking()
            join u in db.Users.AsNoTracking() on a.UserId equals u.Id
            where u.IsActive && supervisorRoles.Contains(a.RoleId)
                  && (a.ValidFrom == null || a.ValidFrom < firstNotYet)
                  && (a.ValidTo == null || a.ValidTo > lastExpired)
            select new Row
            {
                UserId = u.Id, DisplayName = u.DisplayName, RoleId = (int?)a.RoleId,
                ScopeJson = a.ScopeJson, ValidFrom = a.ValidFrom, ValidTo = a.ValidTo,
            };

        // ✎ b27 (role-dates-mail): суперкористувач — лише з призначенням, що діє зараз у проєкті документа.
        var all = await owner.Union(supervisors)
            .OrderBy(x => x.UserId).ThenBy(x => x.RoleId)
            .ToListAsync(ct).ConfigureAwait(false);
        var rows = await EffectiveAsync(all, projectId, ct).ConfigureAwait(false);

        return new StepApproverFacts(
            steps,
            [.. rows.Take(maxCandidates).Select(x => new StepApproverCandidate(x.UserId, x.DisplayName, x.RoleId))],
            rows.Count > maxCandidates);
    }

    private sealed class Row
    {
        public int UserId { get; set; }

        public string DisplayName { get; set; } = string.Empty;

        public int? RoleId { get; set; }

        public string? ScopeJson { get; set; }

        public DateOnly? ValidFrom { get; set; }

        public DateOnly? ValidTo { get; set; }
    }
}
