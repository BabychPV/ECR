using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="ICampaignDocumentStore"/> (✎ campaign-attention, B1/B2).</summary>
/// <remarks>
/// ⛔ Межі грантів немає (<c>Q15-07</c>), як і в <see cref="CampaignSummaryStore"/>; правило станів аркушів — ТЕ САМЕ
/// (чернетка без рядка стану, <c>B144</c> «без погодження» — затверджено, <c>B2 L1</c> склад і стан періоду, §10.2 знято з
/// очікування). Звернень до бази — стала кількість, незалежно від числа документів і розміру сторінки.
/// </remarks>
public sealed class CampaignDocumentStore(EcrDbContext db, IClock clock) : ICampaignDocumentStore
{
    /// <summary>Скільки імен на роль на документ віддається найбільше.</summary>
    public const int MaxNames = 5;

    /// <summary>
    /// Лічильники аркушів кожного документа проєктів періоду; той самий вираз станів, що в
    /// <see cref="CampaignSummaryStore"/> (<c>ProjectStagesTemplate</c>), плюс «повернуто» і найдавніше подання.
    /// </summary>
    /// <remarks>
    /// ⚠ «Повернуто» — чернетка з <c>ReopenedAt</c> (аркуш повернули на доопрацювання після подання; «блокує архів»).
    /// ⚠ Найдавніше подання — <c>wf.ApprovalState.SubmittedAt</c> поданих (Status = 1) аркушів.
    /// ⚠ Шаблон документа — власний <c>TemplateId</c> або шаблон версії періоду (<c>doc.fn_VersionOf</c>), як у
    /// <c>TemplateRuleFacts</c>; назви — у зовнішньому запиті (агрегат за <c>nvarchar(max)</c> не групується).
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
        // ⛔ Кампанія — проєкти, у яких цей період Є (як в огляді по проєктах).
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

        // Назви шаблонів — одним запитом за різними Id (їх одиниці).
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
    /// ✎ B2 (рішення власника 16.12): ПЕРЕДФІЛЬТР, як у <see cref="StepApproverStore"/>, але пакетом на сторінку:
    /// <list type="bullet">
    /// <item>Введення даних — хто подавав відхилені аркуші, і автор документа (відповідальний за документ).</item>
    /// <item>Погоджувачі — носії ролі ПОТОЧНОГО кроку маршруту (<see cref="ApprovalRoute.Resolve"/>, крок за
    /// <c>CurrentStepId</c>; загальний Approver на маршруті шаблону, B155) з грантом не нижче <c>Approve</c> на ПРОЄКТ, дійсні
    /// сьогодні й з областю, що охоплює проєкт; без маршруту — будь-яка роль з таким грантом; режим власника — автор
    /// документа.</item>
    /// </list>
    /// ⚠ Свідомо дешевше за картку документа (<c>StepApproversResolver</c>: кожного кандидата підтверджує
    /// <c>CanApproveManyAsync</c>) — там 3+ звернення на ДОКУМЕНТ, тут 4–6 на СТОРІНКУ. Тому не враховано гранти рівня
    /// аркуша, звуження ролі аркушами, надання учасника й супервізорів режиму власника; точний список — у картці документа.
    /// Право затвердити це не зачіпає: це лише підказка «кого підганяти».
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

        // 1) Документи: проєкт, автор, режим проєкту, версія періоду.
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

        // 2) Подані й відхилені стани аркушів сторінки за період.
        var states = await db.ApprovalStates.AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(s => ids.Contains(s.DocumentId) && s.PeriodKey == periodKey
                        && (s.Status == DocumentStatus.Submitted || s.Status == DocumentStatus.Rejected))
            .Select(s => new { s.DocumentId, s.Status, s.CurrentStepId, s.SubmittedByUserId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // 3) Маршрути — лише коли є подані аркуші в проєктах без режиму власника; одним запитом усі активні.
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

        // Ролі кроку кожного документа: null у множині — «маршруту немає, будь-яка роль з Approve».
        var stepRoles = new Dictionary<long, HashSet<int?>>();
        foreach (var s in legacySubmitted)
        {
            var d = docs.Find(x => x.Id == s.DocumentId)!;
            var route = ApprovalRoute.Resolve(routes, d.ProjectId, d.VersionTemplateId, d.VersionId);
            var roles = stepRoles.TryGetValue(d.Id, out var set) ? set : stepRoles[d.Id] = [];
            if (route is null || route.Steps.Count == 0)
            {
                roles.Add(null);
                continue;
            }

            if (route.StepAt(s.CurrentStepId)?.RoleId is { } roleId)
            {
                roles.Add(roleId);
            }

            if (route.AllowsGeneralApprover && general is { } generalRole)
            {
                roles.Add(generalRole);
            }
        }

        // 4) Носії ролей з грантом Approve на проєкти сторінки — одним запитом (грубий фільтр дат, точний — нижче).
        var projectIds = docs.Where(d => stepRoles.ContainsKey(d.Id)).Select(d => d.ProjectId).Distinct().ToList();
        var now = clock.UtcNow;
        var today = DateOnly.FromDateTime(now);
        var (lastExpired, firstNotYet) = (today.AddDays(-2), today.AddDays(2));
        var holders = projectIds.Count == 0
            ? []
            : await (
                    from a in db.RoleAssignments.AsNoTracking()
                    join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                    from g in db.ResourceGrants.AsNoTracking()
                    where u.IsActive
                          && g.RoleId == a.RoleId && !g.IsDeny && g.Level >= GrantLevel.Approve
                          && g.ResourceKind == ResourceKind.Project && projectIds.Contains(g.ResourceId)
                          && (a.ValidFrom == null || a.ValidFrom < firstNotYet)
                          && (a.ValidTo == null || a.ValidTo > lastExpired)
                    select new { u.DisplayName, a.RoleId, ProjectId = g.ResourceId, a.ScopeJson, a.ValidFrom, a.ValidTo })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false);

        // Точне правило дат (доба в поясі проєкту) і область ролі: роль, звужена іншими проєктами, тут не діє.
        var calendar = holders.Count == 0
            ? null
            : await Security.RoleValidityZones.LoadAsync(db, now, ct).ConfigureAwait(false);
        var effective = holders
            .Where(h => RoleAssignment.ScopedProjectIdsOf(h.ScopeJson) is not { } scoped || scoped.Contains(h.ProjectId))
            .Where(h => calendar!.IsEffectiveIn(h.ScopeJson, h.ValidFrom, h.ValidTo, h.ProjectId))
            .ToList();

        // 5) Імена авторів і подавачів — одним запитом.
        var userIds = docs.Select(d => d.CreatedByUserId)
            .Concat(states.Where(s => s.Status == DocumentStatus.Rejected && s.SubmittedByUserId is not null)
                .Select(s => s.SubmittedByUserId!.Value))
            .Distinct()
            .ToList();
        var names = await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id) && u.IsActive)
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct)
            .ConfigureAwait(false);

        var result = new Dictionary<long, CampaignResponsible>(docs.Count);
        foreach (var d in docs)
        {
            var entry = states
                .Where(s => s.DocumentId == d.Id && s.Status == DocumentStatus.Rejected && s.SubmittedByUserId is not null)
                .Select(s => s.SubmittedByUserId!.Value)
                .Append(d.CreatedByUserId)
                .Where(names.ContainsKey)
                .Select(id => names[id]);

            IEnumerable<string> approvers = [];
            if (d.OwnerScoped)
            {
                // ✎ P-1129-ACCESS (3a): у режимі власника погоджує власник документа.
                approvers = states.Exists(s => s.DocumentId == d.Id && s.Status == DocumentStatus.Submitted)
                            && names.TryGetValue(d.CreatedByUserId, out var owner)
                    ? [owner]
                    : [];
            }
            else if (stepRoles.TryGetValue(d.Id, out var roles))
            {
                approvers = effective
                    .Where(h => h.ProjectId == d.ProjectId && (roles.Contains(null) || roles.Contains(h.RoleId)))
                    .Select(h => h.DisplayName);
            }

            var (dataEntry, entryCut) = Cap(entry);
            var (approverNames, approverCut) = Cap(approvers);
            result[d.Id] = new CampaignResponsible(dataEntry, approverNames, entryCut || approverCut);
        }

        return result;
    }

    /// <summary>Без повторів, за іменем (інваріантна культура), не більше <see cref="MaxNames"/>.</summary>
    private static (IReadOnlyList<string> Names, bool Truncated) Cap(IEnumerable<string> names)
    {
        var all = names.Distinct(StringComparer.Ordinal).Order(StringComparer.InvariantCulture).ToList();
        return ([.. all.Take(MaxNames)], all.Count > MaxNames);
    }

    /// <summary>Строк із колонки; незаповнена межа — «ще не пораховано» (як у <see cref="CampaignSummaryStore"/>).</summary>
    private static DateTime? Deadline(DateTime value)
        => value == default ? null : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>Рядок агрегату документів; імена колонок — імена властивостей.</summary>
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
