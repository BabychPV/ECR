// src/Ecr.Infrastructure/Notifications/SheetWorkflowMailStore.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Notifications;

/// <summary>
/// ✎ D-451: facts and candidate recipients of the "Sheet submitted" / "Sheet returned" emails over <see cref="EcrDbContext"/>.
/// </summary>
/// <remarks>
/// ⚠ Only a pre-filter: who of the candidates will actually receive the email is decided by <c>SheetWorkflowNotifier</c> by an
/// access decision for each (<see cref="ISheetWorkflowMailStore"/>). So there are neither role scopes nor denies here — only "who
/// can be a recipient at all", with a margin.
/// ✎ b27: assignment validity periods are ALREADY accounted for here (<c>RoleValidityCalendar</c>): a person whose role is not yet/no longer in effect is not
/// a recipient and does not take a place in the list.
/// ✎ fx-workflow-mail-silent (16.12): candidates are WITHOUT the mail filter; the address is checked only by <see cref="MailboxesAsync"/>.
/// Otherwise "no approver has an email" looked like "there are no approvers", and the log could not name the reason.
/// </remarks>
public sealed class SheetWorkflowMailStore(EcrDbContext db, IClock clock, IConfiguration configuration)
    : ISheetWorkflowMailStore
{
    /// <summary>Configuration key: the application's external address for links in emails (empty — a path without a host).</summary>
    public const string PublicBaseUrlKey = "Notifications:PublicBaseUrl";

    /// <inheritdoc />
    public async Task<SheetMailFacts?> GetFactsAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, int actorUserId, CancellationToken ct)
    {
        var document = await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Join(db.Projects.AsNoTracking(), d => d.ProjectId, p => p.Id,
                (d, p) => new { d.ProjectId, d.BusinessKey, d.NameL10n, d.CreatedByUserId, p.PeriodKind })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        var sheet = await db.SheetDefs.AsNoTracking()
            .Where(s => s.Id == sheetDefId)
            .Select(s => new { s.Code, s.NameL10n })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (sheet is null)
        {
            return null;
        }

        var period = await db.Periods.AsNoTracking()
            .Where(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == periodKey.Value)
            .Select(p => new { p.PeriodStart, p.PeriodEnd })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        // ⚠ The same period representation as in period event emails (`PeriodStateJob.NotifyAsync`).
        var label = period is null
            ? periodKey.ToString()
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{periodKey.Value} ({period.PeriodStart:yyyy-MM-dd} – {period.PeriodEnd:yyyy-MM-dd})");

        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == actorUserId)
            .Select(u => u.DisplayName)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return new SheetMailFacts(
            document.ProjectId,
            document.BusinessKey,
            document.NameL10n,
            sheet.Code,
            sheet.NameL10n,
            label,
            document.CreatedByUserId,
            actor ?? actorUserId.ToString(CultureInfo.InvariantCulture),
            document.PeriodKind.ToString());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> RoleHoldersAsync(int roleId, CancellationToken ct)
    {
        // ✎ b27 (role-dates-mail): an assignment that is not yet/no longer in effect does not yield a recipient — the same rule as in the access profile
        // (`RoleValidityCalendar`: a day in the project time zone of the scope, bounds inclusive). The rule is in memory: the time zone is not SQL.
        var rows = await (
                from a in db.RoleAssignments.AsNoTracking()
                join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                where a.RoleId == roleId && u.IsActive
                select new Holder(u.Id, a))
            .ToListAsync(ct).ConfigureAwait(false);

        return await EffectiveAsync(rows, null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ApproverRoleHoldersAsync(CancellationToken ct)
    {
        var approverRoles = db.ResourceGrants.AsNoTracking()
            .Where(g => !g.IsDeny && g.Level >= GrantLevel.Approve)
            .Select(g => g.RoleId);

        var rows = await (
                from a in db.RoleAssignments.AsNoTracking()
                join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                where approverRoles.Contains(a.RoleId) && u.IsActive
                select new Holder(u.Id, a))
            .ToListAsync(ct).ConfigureAwait(false);

        return await EffectiveAsync(rows, null, ct).ConfigureAwait(false);
    }

    private sealed record Holder(int UserId, RoleAssignment Assignment);

    /// <summary>Holders whose assignment is in effect now (in the project, if known); without repeats, by Id.</summary>
    private async Task<IReadOnlyList<int>> EffectiveAsync(IReadOnlyList<Holder> rows, int? projectId, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var calendar = await RoleValidityZones.LoadAsync(db, clock.UtcNow, ct).ConfigureAwait(false);

        return [.. rows
            .Where(r => calendar.IsEffectiveIn(r.Assignment, projectId))
            .Select(r => r.UserId).Distinct().Order()];
    }

    /// <inheritdoc />
    public async Task<int[]> OwnerModeApproversAsync(long documentId, CancellationToken ct)
    {
        var document = await (
                from d in db.Documents.AsNoTracking()
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where d.Id == documentId
                select new { d.CreatedByUserId, d.ProjectId, p.DocumentAccessMode })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (document is null || document.DocumentAccessMode != DocumentAccessMode.OwnerScoped)
        {
            return [];
        }

        var owner = document.CreatedByUserId;
        var supervisorRoles = db.RolePermissions.AsNoTracking()
            .Where(rp => rp.PermissionCode == Application.Security.AccessProfile.ApproveAnyPermission
                         && db.RolePermissions.Any(v => v.RoleId == rp.RoleId
                                                        && v.PermissionCode == Application.Security.AccessProfile.ViewAllPermission))
            .Select(rp => rp.RoleId);

        var ownerId = await db.Users.AsNoTracking()
            .Where(u => u.IsActive && u.Id == owner)
            .Select(u => (int?)u.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        // ✎ b27 (role-dates-mail): a superuser — only with an assignment in effect now in the document's project.
        var supervisors = await (
                from a in db.RoleAssignments.AsNoTracking()
                join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                where u.IsActive && supervisorRoles.Contains(a.RoleId)
                select new Holder(u.Id, a))
            .ToListAsync(ct).ConfigureAwait(false);

        var effective = await EffectiveAsync(supervisors, document.ProjectId, ct).ConfigureAwait(false);

        return [.. effective.Concat(ownerId is { } o ? [o] : []).Distinct().Order()];
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<int>> CurrentDeputiesAsync(long documentId, CancellationToken ct)
        => OwnerModeRoleHoldersAsync(documentId, "DocumentDeputy", ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<int>> CurrentSupervisorsAsync(long documentId, CancellationToken ct)
        => OwnerModeRoleHoldersAsync(documentId, "DocumentSupervisor", ct);

    /// <summary>Holders of the document's built-in role whose assignment is in effect now in the project; owner mode only.</summary>
    private async Task<IReadOnlyList<int>> OwnerModeRoleHoldersAsync(long documentId, string roleCode, CancellationToken ct)
    {
        var document = await (
                from d in db.Documents.AsNoTracking()
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where d.Id == documentId
                select new { d.ProjectId, p.DocumentAccessMode })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (document is null || document.DocumentAccessMode != DocumentAccessMode.OwnerScoped)
        {
            return [];
        }

        var rows = await (
                from a in db.RoleAssignments.AsNoTracking()
                join r in db.Roles.AsNoTracking() on a.RoleId equals r.Id
                join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                where r.Code == roleCode && u.IsActive
                select new Holder(u.Id, a))
            .ToListAsync(ct).ConfigureAwait(false);

        return await EffectiveAsync(rows, document.ProjectId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DocumentStandIn>> CurrentStandInsAsync(long documentId, CancellationToken ct)
        => await OwnerStandInQueries.OfDocumentsAsync(db, [documentId], clock.UtcNow, ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ParticipantsAsync(
        long documentId, string sheetCode, PeriodKey periodKey, IReadOnlyCollection<GrantLevel> levels,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(levels);
        if (levels.Count == 0)
        {
            return [];
        }

        var wanted = levels.Distinct().ToList();
        var now = clock.UtcNow;

        // ⚠ Scope: a grant on the document (no sheet set) or on THIS sheet (with or without a table), period not set
        // or matching; expired — not a candidate. The delegator and denies are a matter of the access decision.
        return await (
                from a in db.EditAssignments.AsNoTracking()
                join r in db.EditAssignmentRecipients.AsNoTracking() on a.Id equals r.AssignmentId
                where a.DocumentId == documentId
                      && wanted.Contains(a.Level)
                      && (a.SheetCode == null || a.SheetCode == sheetCode)
                      && (a.PeriodKeyValue == null || a.PeriodKeyValue == periodKey.Value)
                      && (a.ExpiresAt == null || a.ExpiresAt > now)
                select r.UserId)
            .Distinct().OrderBy(id => id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SheetMailbox>> MailboxesAsync(
        IReadOnlyCollection<int> userIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count == 0)
        {
            return [];
        }

        var ids = userIds.Distinct().ToList();
        var users = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id) && u.IsActive && u.Email != null)
            .OrderBy(u => u.Id)
            .Select(u => new { u.Id, Email = u.Email! })
            .ToListAsync(ct).ConfigureAwait(false);

        var withMail = users.Where(u => !string.IsNullOrWhiteSpace(u.Email)).ToList();
        var found = withMail.Select(u => u.Id).ToList();
        var prefs = await db.UserPreferences.AsNoTracking()
            .Where(p => p.Key == "language" && found.Contains(p.UserId))
            .ToDictionaryAsync(p => p.UserId, p => p.ValueJson, ct).ConfigureAwait(false);

        return
        [
            .. withMail.Select(u => new SheetMailbox(
                u.Id, u.Email.Trim(), SmtpChannelSender.LanguageOf(prefs.GetValueOrDefault(u.Id)))),
        ];
    }

    /// <inheritdoc />
    public string SheetLink(long documentId, PeriodKey periodKey, string sheetCode)
    {
        // ⚠ The same route as the approval queue link (`useApprovalQueue.ts`).
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"/documents/{documentId}?periodKey={periodKey.Value}&focusMonth={periodKey.Sequence}&sheet={Uri.EscapeDataString(sheetCode)}");

        var baseUrl = configuration[PublicBaseUrlKey];

        return string.IsNullOrWhiteSpace(baseUrl) ? path : baseUrl.Trim().TrimEnd('/') + path;
    }
}
