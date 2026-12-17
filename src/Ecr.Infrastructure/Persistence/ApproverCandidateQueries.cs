// src/Ecr.Infrastructure/Persistence/ApproverCandidateQueries.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Спільні частини передфільтра «хто може затвердити поданий аркуш»: картка документа (<see cref="StepApproverStore"/>,
/// один документ) і кампанія (<see cref="CampaignDocumentStore"/>, сторінка документів) складають кандидатів з тих
/// самих виразів, тож правило одне.
/// </summary>
/// <remarks>
/// ⛔ Носій ролі кроку — грант не нижче <c>Approve</c>, не Deny, на ПРОЄКТ документа АБО на один із поданих аркушів
/// (<see cref="ResourceKind.Sheet"/>); учасник документа — надання рівня <c>Approve</c> (зріз аркуша, період, строк);
/// режим власника — ролі з <c>ApproveAny</c> і <c>ViewAll</c>. Область ролі, заборони й вікна доступу — справа рішення.
/// </remarks>
internal static class ApproverCandidateQueries
{
    /// <summary>Не-Deny гранти рівня ≥ Approve на будь-який із проєктів або аркушів.</summary>
    public static IQueryable<ResourceGrant> ApproveGrants(
        EcrDbContext db, IReadOnlyCollection<int> projectIds, IReadOnlyCollection<int> sheetIds)
        => db.ResourceGrants.AsNoTracking()
            .Where(g => !g.IsDeny && g.Level >= GrantLevel.Approve
                        && ((g.ResourceKind == ResourceKind.Project && projectIds.Contains(g.ResourceId))
                            || (g.ResourceKind == ResourceKind.Sheet && sheetIds.Contains(g.ResourceId))));

    /// <summary>
    /// Надання учасникам рівня Approve на документи, чинні в періоді й зараз. Зріз аркуша (<c>SheetCode</c>: <c>null</c> —
    /// усі аркуші, інакше — код ПОДАНОГО аркуша) звіряє викликач.
    /// </summary>
    public static IQueryable<EditAssignment> ApproveAssignments(
        EcrDbContext db, IReadOnlyCollection<long> documentIds, int periodKey, DateTime utcNow)
        => db.EditAssignments.AsNoTracking()
            .Where(ea => documentIds.Contains(ea.DocumentId)
                         && ea.Level == GrantLevel.Approve
                         && (ea.PeriodKeyValue == null || ea.PeriodKeyValue == periodKey)
                         && (ea.ExpiresAt == null || ea.ExpiresAt > utcNow));

    /// <summary>Ролі суперкористувача режиму власника: <c>ApproveAny</c> ∧ <c>ViewAll</c>.</summary>
    public static IQueryable<int> SupervisorRoleIds(EcrDbContext db)
        => db.RolePermissions.AsNoTracking()
            .Where(rp => rp.PermissionCode == Application.Security.AccessProfile.ApproveAnyPermission
                         && db.RolePermissions.Any(v => v.RoleId == rp.RoleId
                                                        && v.PermissionCode == Application.Security.AccessProfile.ViewAllPermission))
            .Select(rp => rp.RoleId);

    /// <summary>
    /// ✎ b28 (огляд R3, AC-2): ГРУБИЙ фільтр дат у SQL — «сьогодні» в будь-якому поясі (UTC−12…UTC+14) лежить у
    /// [дата UTC − 1; дата UTC + 1]. Призначення, чий (включний) кінець не пізніше дати UTC − 2 або початок не раніше
    /// дати UTC + 2, не діє ніде й не переноситься з бази. Точне правило (доба в поясі проєкту, <c>RoleValidityCalendar</c>)
    /// — у викликача.
    /// </summary>
    /// <param name="utcNow">Момент (UTC).</param>
    public static (DateOnly LastExpired, DateOnly FirstNotYet) CoarseToday(DateTime utcNow)
    {
        var today = DateOnly.FromDateTime(utcNow);
        return (today.AddDays(-2), today.AddDays(2));
    }
}
