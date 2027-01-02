using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICampaignDocumentStore"/> (✎ campaign-attention, B1/B2).</summary>
/// <remarks>
/// ⛔ There is no grants boundary (<c>Q15-07</c>), as in <see cref="CampaignSummaryStore"/>; the sheet state rule is THE SAME
/// (a draft without a state row, <c>B144</c> "without approval" - approved, <c>B2 L1</c> composition and state of the period, §10.2 waived from
/// expectation). The number of database calls is constant, regardless of the number of documents and the page size.
/// </remarks>
public sealed class CampaignDocumentStore(EcrDbContext db, IClock clock) : ICampaignDocumentStore
{
    /// <summary>The maximum number of names per role per document that is returned.</summary>
    public const int MaxNames = 5;

    /// <summary>
    /// Sheet counters of each document of the period's projects; the same state expression as in
    /// <see cref="CampaignSummaryStore"/> (<c>ProjectStagesTemplate</c>), plus "returned" and the earliest submission.
    /// </summary>
    /// <remarks>
    /// ⚠ "Returned" - a draft with <c>ReopenedAt</c> (the sheet was returned for rework after submission; "blocks the archive").
    /// ⚠ The earliest submission - <c>wf.ApprovalState.SubmittedAt</c> of submitted (Status = 1) sheets.
    /// ⚠ The document template - its own <c>TemplateId</c> or the period version's template (<c>doc.fn_VersionOf</c>), as in
    /// <c>TemplateRuleFacts</c>; names are in the outer query (an aggregate over <c>nvarchar(max)</c> cannot be grouped).
    /// </remarks>
    private const string DocumentsTemplate = """
        SELECT x.DocumentId, dd.ProjectId,
               COALESCE(dd.TemplateId, (SELECT tv.TemplateId FROM cfg.TemplateVersion tv
                                         WHERE tv.Id = CASE WHEN dd.TemplateId IS NULL THEN doc.fn_VersionOf(dd.ProjectId, @periodKey)
                                                            ELSE doc.fn_TemplateVersionOf(dd.ProjectId, dd.TemplateId, @periodKey) END)) AS TemplateId,
               dd.BusinessKey, dd.NameL10n, dd.CreatedByUserId AS OwnerUserId,
               x.Sheets, x.Draft, x.Submitted, x.Approved, x.Rejected, x.Waived, x.Returned, x.OldestSubmittedAtUtc
        FROM (
            SELECT d.Id AS DocumentId,
                   COUNT(s.SheetDefId) AS Sheets,
                   COALESCE(SUM(CASE WHEN s.SheetDefId IS NOT NULL AND nv.Id IS NULL AND COALESCE(a.Status, 0) = 0 AND wv.Waived IS NULL THEN 1 ELSE 0 END), 0) AS Draft,
                   COALESCE(SUM(CASE WHEN nv.Id IS NULL AND a.Status = 1 THEN 1 ELSE 0 END), 0) AS Submitted,
                   COALESCE(SUM(CASE WHEN s.SheetDefId IS NOT NULL AND (nv.Id IS NOT NULL OR a.Status = 2) THEN 1 ELSE 0 END), 0) AS Approved,
                   COALESCE(SUM(CASE WHEN nv.Id IS NULL AND a.Status = 3 AND wv.Waived IS NULL THEN 1 ELSE 0 END), 0) AS Rejected,
                   COALESCE(SUM(CASE WHEN s.SheetDefId IS NOT NULL AND nv.Id IS NULL AND COALESCE(a.Status, 0) IN (0, 3) AND wv.Waived IS NOT NULL THEN 1 ELSE 0 END), 0) AS Waived,
                   COALESCE(SUM(CASE WHEN s.SheetDefId IS NOT NULL AND nv.Id IS NULL AND a.Status = 0 AND a.ReopenedAt IS NOT NULL AND wv.Waived IS NULL THEN 1 ELSE 0 END), 0) AS Returned,
                   MIN(CASE WHEN nv.Id IS NULL AND a.Status = 1 THEN a.SubmittedAt END) AS OldestSubmittedAtUtc
            FROM doc.Document d
            LEFT JOIN cfg.TemplateVersion nv   -- B144: версія документа за період без подання й затвердження (None) — аркуші фінальні
              ON nv.WorkflowMode = 1
             AND nv.Id = CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, @periodKey)
                              ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, @periodKey) END
            LEFT JOIN doc.DocumentSheet s
              ON s.DocumentId = d.Id AND s.IsIncluded = 1
             AND /*pss*/ IS NOT NULL   -- B2 L1: аркуш є у версії періоду
            LEFT JOIN wf.ApprovalState a
              ON a.DocumentId = s.DocumentId AND a.SheetDefId = /*pss*/ AND a.PeriodKey = @periodKey
             AND (a.SheetCopyId = s.Id OR (a.SheetCopyId IS NULL AND s.CopyOfId IS NULL))   -- RS: стан СВОГО рядка складу
            /*waiver*/   -- ✎ project-window §10.2: «не подається» — окремий лічильник
            WHERE d.ProjectId IN (SELECT p.ProjectId FROM doc.Period p WHERE p.PeriodKey = @periodKey)
            GROUP BY d.Id
        ) x
        JOIN doc.Document dd ON dd.Id = x.DocumentId
        """;

    private static readonly string DocumentsSql = DocumentsTemplate
        .Replace("/*pss*/", PeriodSheetScope.SqlStateSheetDefId("s", "d", "@periodKey"), StringComparison.Ordinal)
        .Replace("/*waiver*/", SheetWaiverSql.OuterApply("wv", "s", "d", "@periodKey"), StringComparison.Ordinal);

    /// <inheritdoc />
    public async Task<CampaignPeriodFacts> LoadAsync(int periodKey, CancellationToken ct)
    {
        // ⛔ The campaign - the projects in which this period EXISTS (as in the projects overview).
        var projects = await (
                from pe in db.Periods.AsNoTracking()
                where pe.PeriodKeyValue == periodKey
                join p in db.Projects.AsNoTracking() on pe.ProjectId equals p.Id
                orderby p.Code
                select new
                {
                    p.Id,
                    p.Code,
                    p.NameL10n,
                    p.TimeZoneId,
                    p.Status,
                    p.PeriodStart,
                    p.PeriodEnd,
                    p.WindowOffsetDays,
                    Start = pe.PeriodStart,
                    End = pe.PeriodEnd,
                    pe.ComputedGraceAt,
                    Owner = db.Users.Where(u => u.Id == p.OwnerUserId).Select(u => u.DisplayName).FirstOrDefault(),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var rules = await (
                from pt in db.ProjectTemplates.AsNoTracking()
                where db.Periods.Any(pe => pe.ProjectId == pt.ProjectId && pe.PeriodKeyValue == periodKey)
                from pp in db.PeriodPolicies.AsNoTracking().Where(pol => (int?)pol.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                select new CampaignTemplateRuleFact(
                    pt.ProjectId,
                    pt.TemplateId,
                    pt.RuleKind,
                    pt.WindowOffsetDays,
                    (int?)pp!.OpenOffsetDays,
                    (int?)pp!.GraceOffsetDays,
                    (int?)pp!.HardCloseOffsetDays))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var rows = await db.Database
            .SqlQueryRaw<DocumentRow>(DocumentsSql, new SqlParameter("@periodKey", periodKey))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Template names - one query by distinct Ids (there are a handful).
        var templateIds = rows.Where(r => r.TemplateId is not null).Select(r => r.TemplateId!.Value).Distinct().ToList();
        var templates = templateIds.Count == 0
            ? new Dictionary<int, LocalizedText>()
            : await db.Templates.AsNoTracking()
                .Where(t => templateIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.NameL10n, ct)
                .ConfigureAwait(false);

        return new CampaignPeriodFacts(
            projects.ConvertAll(p => new CampaignProjectFact(
                p.Id, p.Code, p.NameL10n, p.TimeZoneId, p.Status, p.PeriodStart, p.PeriodEnd, p.WindowOffsetDays,
                p.Start, p.End, Deadline(p.ComputedGraceAt), p.Owner)),
            rules,
            rows.ConvertAll(r => new CampaignDocumentFact(
                r.DocumentId, r.ProjectId, r.TemplateId,
                r.TemplateId is { } t ? templates.GetValueOrDefault(t) : null,
                r.BusinessKey,
                r.NameL10n is null ? null : LocalizedText.FromJson(r.NameL10n),
                r.OwnerUserId,
                r.Sheets, r.Draft, r.Submitted, r.Approved, r.Rejected, r.Waived, r.Returned,
                r.OldestSubmittedAtUtc is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ B2 (owner decision 16.12): PRE-FILTER of the document card (<see cref="StepApproverStore"/>), but as a batch per
    /// page:
    /// <list type="bullet">
    /// <item>Data entry - who submitted the rejected sheets, and the document author (the person responsible for the document).</item>
    /// <item>Approvers - the same rule as in <see cref="StepApproverStore"/> (shared expressions
    /// <see cref="ApproverCandidateQueries"/>): holders of the role of the CURRENT route step (<see cref="ApprovalRoute.Resolve"/>,
    /// the step by <c>CurrentStepId</c>; the general Approver on the template route, B155) with a grant of at least <c>Approve</c> on the
    /// PROJECT or on one of the SUBMITTED sheets of the document; without a route - any role with such a grant; plus document
    /// participants with an <c>Approve</c> grant (sheet slice, period, term); the owner mode - the document author and
    /// superusers (<c>ApproveAny</c> ∧ <c>ViewAll</c>). Assignments are valid today (a day in the project's time zone) and with a
    /// scope that covers the project.</item>
    /// </list>
    /// ⚠ ✎ campaign-approvers: before, only project grants were counted - an approver with a sheet grant or a document
    /// participant dropped out of the names. Calls are a constant number per PAGE (up to 9), not per document; the document card also
    /// confirms each candidate with a decision (<c>CanApproveManyAsync</c>) - not here: this is only a hint "whom to nudge",
    /// it does not affect the right to approve.
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, CampaignResponsible>> ResponsibleAsync(
        int periodKey, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        if (documentIds.Count == 0)
        {
            return new Dictionary<long, CampaignResponsible>();
        }

        var ids = documentIds.Distinct().ToList();

        // 1) Documents: project, author, project mode, period version.
        var docs = await (
                from d in db.Documents.AsNoTracking()
                where ids.Contains(d.Id)
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new
                {
                    d.Id,
                    d.ProjectId,
                    d.CreatedByUserId,
                    OwnerScoped = p.DocumentAccessMode == DocumentAccessMode.OwnerScoped,
                    VersionId = d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, periodKey)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey),
                    VersionTemplateId = db.TemplateVersions
                        .Where(v => v.Id == (d.TemplateId == null
                            ? EcrDbContext.VersionOf(d.ProjectId, periodKey)
                            : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey)))
                        .Select(v => (int?)v.TemplateId)
                        .FirstOrDefault(),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // 2) Submitted and rejected sheet states of the page for the period (+ the sheet code - for the slice of participant grants).
        var states = await (
                from s in db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db)
                where ids.Contains(s.DocumentId) && s.PeriodKey == periodKey
                      && (s.Status == DocumentStatus.Submitted || s.Status == DocumentStatus.Rejected)
                join sd in db.SheetDefs.AsNoTracking() on s.SheetDefId equals sd.Id
                select new { s.DocumentId, s.Status, s.CurrentStepId, s.SubmittedByUserId, s.SheetDefId, SheetCode = sd.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // 3) Routes - only when there are submitted sheets in projects without owner mode; all active ones in one query.
        var legacySubmitted = states
            .Where(s => s.Status == DocumentStatus.Submitted && docs.Exists(d => d.Id == s.DocumentId && !d.OwnerScoped))
            .ToList();
        var routes = legacySubmitted.Count == 0
            ? []
            : await db.ApprovalRoutes.AsNoTracking().Include(r => r.Steps).Where(r => r.IsActive)
                .ToListAsync(ct).ConfigureAwait(false);
        var general = routes.Exists(r => r.AllowsGeneralApprover)
            ? await GeneralApprover.RoleIdAsync(db, ct).ConfigureAwait(false)
            : null;

        // The step of each document - as in StepApproverStore: the step role of each submitted sheet (a sheet whose step has no role
        // drops out), the general Approver on the template route; without a route - any role with Approve.
        var plans = new Dictionary<long, ApproverPlan>();
        foreach (var group in legacySubmitted.GroupBy(s => s.DocumentId))
        {
            var d = docs.Find(x => x.Id == group.Key)!;
            var route = ApprovalRoute.Resolve(routes, d.ProjectId, d.VersionTemplateId, d.VersionId);
            var hasRoute = route is not null && route.Steps.Count > 0;
            var steps = group
                .Select(s => (s.SheetDefId, RoleId: hasRoute ? route!.StepAt(s.CurrentStepId)?.RoleId : null))
                .Where(s => !hasRoute || s.RoleId is not null)
                .ToList();
            if (steps.Count == 0)
            {
                continue;
            }

            var roles = steps.Where(s => s.RoleId is not null).Select(s => s.RoleId!.Value).ToHashSet();
            if (hasRoute && route!.AllowsGeneralApprover && general is { } generalRole)
            {
                roles.Add(generalRole);
            }

            plans[d.Id] = new ApproverPlan(
                d.ProjectId,
                roles,
                AnyRole: !hasRoute,
                [.. steps.Select(s => s.SheetDefId)],
                [.. group.Select(s => s.SheetCode)]);
        }

        // 4) Role holders with an Approve grant on the projects OR the submitted sheets of the page - in one query (a coarse date filter, the exact one
        // is below); document participants with an Approve grant - in one query.
        var now = clock.UtcNow;
        var (lastExpired, firstNotYet) = ApproverCandidateQueries.CoarseToday(now);
        var holders = new List<HolderRow>();
        var participants = new List<ParticipantRow>();
        if (plans.Count > 0)
        {
            var projectIds = plans.Values.Select(p => p.ProjectId).Distinct().ToList();
            var sheetIds = plans.Values.SelectMany(p => p.SheetIds).Distinct().ToList();
            var anyRole = plans.Values.Any(p => p.AnyRole);
            var roleIds = plans.Values.SelectMany(p => p.Roles).Distinct().ToList();
            var grants = ApproverCandidateQueries.ApproveGrants(db, projectIds, sheetIds);

            holders = (await (
                    from a in db.RoleAssignments.AsNoTracking()
                    join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                    from g in grants
                    where u.IsActive
                          && g.RoleId == a.RoleId
                          && (anyRole || roleIds.Contains(a.RoleId))
                          && (a.ValidFrom == null || a.ValidFrom < firstNotYet)
                          && (a.ValidTo == null || a.ValidTo > lastExpired)
                    select new { u.DisplayName, a.RoleId, g.ResourceKind, g.ResourceId, a.ScopeJson, a.ValidFrom, a.ValidTo })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
                .ConvertAll(h => new HolderRow(
                    h.DisplayName, h.RoleId, h.ResourceKind, h.ResourceId, h.ScopeJson, h.ValidFrom, h.ValidTo));

            var planDocIds = plans.Keys.ToList();
            participants = (await (
                    from ea in ApproverCandidateQueries.ApproveAssignments(db, planDocIds, periodKey, now)
                    join r in db.EditAssignmentRecipients.AsNoTracking() on ea.Id equals r.AssignmentId
                    join u in db.Users.AsNoTracking() on r.UserId equals u.Id
                    where u.IsActive
                    select new { ea.DocumentId, ea.SheetCode, u.DisplayName })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
                .ConvertAll(p => new ParticipantRow(p.DocumentId, p.SheetCode, p.DisplayName));
        }

        // Owner mode - superusers (ApproveAny ∧ ViewAll), only when the page has a submitted document of such a project.
        var ownerSubmitted = docs
            .Where(d => d.OwnerScoped && states.Exists(s => s.DocumentId == d.Id && s.Status == DocumentStatus.Submitted))
            .Select(d => d.Id)
            .ToHashSet();
        var supervisorRoles = ApproverCandidateQueries.SupervisorRoleIds(db);
        var supervisors = ownerSubmitted.Count == 0
            ? []
            : (await (
                    from a in db.RoleAssignments.AsNoTracking()
                    join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                    where u.IsActive && supervisorRoles.Contains(a.RoleId)
                          && (a.ValidFrom == null || a.ValidFrom < firstNotYet)
                          && (a.ValidTo == null || a.ValidTo > lastExpired)
                    select new { u.DisplayName, a.RoleId, a.ScopeJson, a.ValidFrom, a.ValidTo })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
                .ConvertAll(h => new HolderRow(
                    h.DisplayName, h.RoleId, ResourceKind.Project, 0, h.ScopeJson, h.ValidFrom, h.ValidTo));

        // The exact date rule (a day in the project's time zone) and the role scope: a role narrowed to other projects does not apply here.
        var calendar = holders.Count == 0 && supervisors.Count == 0
            ? null
            : await Security.RoleValidityZones.LoadAsync(db, now, ct).ConfigureAwait(false);
        bool EffectiveIn(HolderRow h, int projectId)
            => (RoleAssignment.ScopedProjectIdsOf(h.ScopeJson) is not { } scoped || scoped.Contains(projectId))
               && calendar!.IsEffectiveIn(h.ScopeJson, h.ValidFrom, h.ValidTo, projectId);

        var byResource = holders.ToLookup(h => (h.ResourceKind, h.ResourceId));
        var participantsByDoc = participants.ToLookup(p => p.DocumentId);

        // 5) Names of authors and submitters - in one query.
        var userIds = docs.Select(d => d.CreatedByUserId)
            .Concat(states.Where(s => s.Status == DocumentStatus.Rejected && s.SubmittedByUserId is not null)
                .Select(s => s.SubmittedByUserId!.Value))
            .Distinct()
            .ToList();
        var names = await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id) && u.IsActive)
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct)
            .ConfigureAwait(false);

        // Who works today in place of the owner enters the data as well, and approves where they may.
        var ownerScoped = docs.Where(d => d.OwnerScoped).Select(d => d.Id).ToList();
        var inPlace = (ownerScoped.Count == 0
                ? []
                : await OwnerStandInQueries.OfDocumentsAsync(db, ownerScoped, now, ct).ConfigureAwait(false))
            .ToLookup(s => s.DocumentId);

        var result = new Dictionary<long, CampaignResponsible>(docs.Count);
        foreach (var d in docs)
        {
            var entry = states
                .Where(s => s.DocumentId == d.Id && s.Status == DocumentStatus.Rejected && s.SubmittedByUserId is not null)
                .Select(s => s.SubmittedByUserId!.Value)
                .Append(d.CreatedByUserId)
                .Where(names.ContainsKey)
                .Select(id => names[id])
                .Concat(inPlace[d.Id].Select(s => s.DisplayName));

            IEnumerable<string> approvers = [];
            if (d.OwnerScoped)
            {
                // ✎ P-1129-ACCESS (3a): in owner mode the document owner and a superuser approve.
                if (ownerSubmitted.Contains(d.Id))
                {
                    approvers = supervisors.Where(h => EffectiveIn(h, d.ProjectId)).Select(h => h.DisplayName)
                        .Concat(names.TryGetValue(d.CreatedByUserId, out var owner) ? [owner] : [])
                        .Concat(inPlace[d.Id].Where(s => s.MayApprove).Select(s => s.DisplayName));
                }
            }
            else if (plans.TryGetValue(d.Id, out var plan))
            {
                var holderNames = byResource[(ResourceKind.Project, plan.ProjectId)]
                    .Concat(plan.SheetIds.SelectMany(id => byResource[(ResourceKind.Sheet, id)]))
                    .Where(h => (plan.AnyRole || plan.Roles.Contains(h.RoleId)) && EffectiveIn(h, plan.ProjectId))
                    .Select(h => h.DisplayName);
                var participantNames = participantsByDoc[d.Id]
                    .Where(p => p.SheetCode is null || plan.SheetCodes.Contains(p.SheetCode))
                    .Select(p => p.DisplayName);
                approvers = holderNames.Concat(participantNames);
            }

            var (dataEntry, entryCut) = Cap(entry);
            var (approverNames, approverCut) = Cap(approvers);
            result[d.Id] = new CampaignResponsible(dataEntry, approverNames, entryCut || approverCut);
        }

        return result;
    }

    /// <summary>Without repeats, by name (invariant culture), at most <see cref="MaxNames"/>.</summary>
    private static (IReadOnlyList<string> Names, bool Truncated) Cap(IEnumerable<string> names)
    {
        var all = names.Distinct(StringComparer.Ordinal).Order(StringComparer.InvariantCulture).ToList();
        return ([.. all.Take(MaxNames)], all.Count > MaxNames);
    }

    /// <summary>A term from the column; an unfilled bound means "not computed yet" (as in <see cref="CampaignSummaryStore"/>).</summary>
    private static DateTime? Deadline(DateTime value)
        => value == default ? null : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>Step of a submitted document: project, step roles (<paramref name="AnyRole"/> - there is no route), submitted sheets.</summary>
    private sealed record ApproverPlan(
        int ProjectId, HashSet<int> Roles, bool AnyRole, HashSet<int> SheetIds, HashSet<string> SheetCodes);

    /// <summary>Role holder × Approve grant (project or sheet), with dates and the assignment scope.</summary>
    private sealed record HolderRow(
        string DisplayName, int RoleId, ResourceKind ResourceKind, int ResourceId, string? ScopeJson,
        DateOnly? ValidFrom, DateOnly? ValidTo);

    /// <summary>Document participant with an Approve grant; <c>SheetCode</c> <c>null</c> - all sheets.</summary>
    private sealed record ParticipantRow(long DocumentId, string? SheetCode, string DisplayName);

    /// <summary>Row of the documents aggregate; column names are property names.</summary>
    public sealed record DocumentRow(
        long DocumentId,
        int ProjectId,
        int? TemplateId,
        string BusinessKey,
        string? NameL10n,
        int OwnerUserId,
        int Sheets,
        int Draft,
        int Submitted,
        int Approved,
        int Rejected,
        int Waived,
        int Returned,
        DateTime? OldestSubmittedAtUtc);
}
