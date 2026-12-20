// src/Ecr.Infrastructure/Persistence/ApproverCandidateQueries.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Shared parts of the "who can approve a submitted sheet" pre-filter: the document card (<see cref="StepApproverStore"/>,
/// one document) and the campaign (<see cref="CampaignDocumentStore"/>, the documents page) assemble candidates from the same
/// expressions, so there is one rule.
/// </summary>
/// <remarks>
/// ⛔ A step role holder — a grant of at least <c>Approve</c>, not Deny, on the document's PROJECT OR on one of the submitted sheets
/// (<see cref="ResourceKind.Sheet"/>); a document participant — an <c>Approve</c>-level grant (sheet slice, period, term);
/// owner mode — roles with <c>ApproveAny</c> and <c>ViewAll</c>. The role scope, denies and access windows are a matter of the decision.
/// </remarks>
internal static class ApproverCandidateQueries
{
    /// <summary>Non-Deny grants of level ≥ Approve on any of the projects or sheets.</summary>
    public static IQueryable<ResourceGrant> ApproveGrants(
        EcrDbContext db, IReadOnlyCollection<int> projectIds, IReadOnlyCollection<int> sheetIds)
        => db.ResourceGrants.AsNoTracking()
            .Where(g => !g.IsDeny && g.Level >= GrantLevel.Approve
                        && ((g.ResourceKind == ResourceKind.Project && projectIds.Contains(g.ResourceId))
                            || (g.ResourceKind == ResourceKind.Sheet && sheetIds.Contains(g.ResourceId))));

    /// <summary>
    /// Grants to participants of the Approve level on documents, valid in the period and now. The sheet slice (<c>SheetCode</c>: <c>null</c> —
    /// all sheets, otherwise — the code of the SUBMITTED sheet) is matched by the caller.
    /// </summary>
    public static IQueryable<EditAssignment> ApproveAssignments(
        EcrDbContext db, IReadOnlyCollection<long> documentIds, int periodKey, DateTime utcNow)
        => db.EditAssignments.AsNoTracking()
            .Where(ea => documentIds.Contains(ea.DocumentId)
                         && ea.Level == GrantLevel.Approve
                         && (ea.PeriodKeyValue == null || ea.PeriodKeyValue == periodKey)
                         && (ea.ExpiresAt == null || ea.ExpiresAt > utcNow));

    /// <summary>Owner-mode superuser roles: <c>ApproveAny</c> ∧ <c>ViewAll</c>.</summary>
    public static IQueryable<int> SupervisorRoleIds(EcrDbContext db)
        => db.RolePermissions.AsNoTracking()
            .Where(rp => rp.PermissionCode == Application.Security.AccessProfile.ApproveAnyPermission
                         && db.RolePermissions.Any(v => v.RoleId == rp.RoleId
                                                        && v.PermissionCode == Application.Security.AccessProfile.ViewAllPermission))
            .Select(rp => rp.RoleId);

    /// <summary>
    /// ✎ b28 (review R3, AC-2): a COARSE date filter in SQL — "today" in any time zone (UTC−12…UTC+14) lies in
    /// [UTC date − 1; UTC date + 1]. An assignment whose (inclusive) end is no later than UTC date − 2 or start no earlier than
    /// UTC date + 2 is in effect nowhere and is not carried over from the database. The exact rule (a day in the project time zone, <c>RoleValidityCalendar</c>)
    /// — is the caller's.
    /// </summary>
    /// <param name="utcNow">The moment (UTC).</param>
    public static (DateOnly LastExpired, DateOnly FirstNotYet) CoarseToday(DateTime utcNow)
    {
        var today = DateOnly.FromDateTime(utcNow);
        return (today.AddDays(-2), today.AddDays(2));
    }
}
