// src/Ecr.Infrastructure/Persistence/ApprovalQueueStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IApprovalQueueStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class ApprovalQueueStore(EcrDbContext db) : IApprovalQueueStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ApprovalQueueProject>> ListProjectsAsync(CancellationToken ct)
        => await (
                from p in db.Projects.AsNoTracking()
                join v in db.TemplateVersions.AsNoTracking() on p.TemplateVersionId equals v.Id
                join t in db.Templates.AsNoTracking() on v.TemplateId equals t.Id
                where p.Status != ProjectStatus.Archived && !p.IsArchiving
                select new ApprovalQueueProject(
                    p.Id, p.Code, p.TemplateVersionId, t.Code, p.Status, p.IsArchiving,
                    // ✎ RPT-STABLE B2: проєкт має періоди на інших версіях (шкала) - тим самим запитом, без зайвого звернення.
                    db.ProjectTemplateVersions.Any(x => x.ProjectId == p.Id && x.TemplateVersionId != p.TemplateVersionId),
                    // ✎ B74 P3 (D-576): основний шаблон — документи інших шаблонів беруть версію своєї пари.
                    v.TemplateId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<ApprovalQueueRoutes> ListActiveRoutesAsync(CancellationToken ct)
    {
        var routes = await db.ApprovalRoutes
            .AsNoTracking()
            .Include(r => r.Steps)
            .Where(r => r.IsActive)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var roleIds = routes.SelectMany(r => r.Steps).Select(s => s.RoleId).Distinct().ToList();
        var codes = roleIds.Count == 0
            ? []
            : await db.Roles
                .AsNoTracking()
                .Where(r => roleIds.Contains(r.Id))
                .Select(r => new { r.Id, r.Code })
                .ToDictionaryAsync(r => r.Id, r => r.Code, ct)
                .ConfigureAwait(false);

        // ✎ B155: шаблон версії й загальний Approver потрібні лише маршрутам шаблону; немає жодного — без запитів.
        if (!routes.Exists(r => r.TemplateId is not null))
        {
            return new ApprovalQueueRoutes(routes, codes);
        }

        var templateIds = routes.Where(r => r.TemplateId is not null).Select(r => r.TemplateId!.Value).Distinct().ToList();
        var versionTemplates = await db.TemplateVersions
            .AsNoTracking()
            .Where(v => templateIds.Contains(v.TemplateId))
            .Select(v => new { v.Id, v.TemplateId })
            .ToDictionaryAsync(v => v.Id, v => v.TemplateId, ct)
            .ConfigureAwait(false);

        return new ApprovalQueueRoutes(routes, codes)
        {
            VersionTemplates = versionTemplates,
            GeneralApproverRoleId = await GeneralApprover.RoleIdAsync(db, ct).ConfigureAwait(false),
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<long>> ListRecalculatedAfterSubmissionAsync(
        IReadOnlyCollection<long> stateIds, CancellationToken ct)
        => await RecalculatedAfterSubmissionMark.StateIdsAsync(db, stateIds, ct).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ ОДИН запит на порцію (ім'я того, хто подав, — підзапитом у тому ж зверненні): без N+1. Порядок
    /// «момент подання, ключ стану» детермінований; курсор — keyset, а не зсув, тож нове подання не зсуває
    /// вже прочитане.
    /// </remarks>
    public Task<IReadOnlyList<ApprovalQueueCandidate>> ListSubmittedAsync(
        IReadOnlyCollection<int> projectIds, bool requireIncludedSheet, ApprovalQueueCursor? after, int take,
        IReadOnlyCollection<long> participatedDocumentIds, CancellationToken ct)
        => ListSubmittedCoreAsync(projectIds, requireIncludedSheet, after, take, participatedDocumentIds, owned: null, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<ApprovalQueueCandidate>> ListSubmittedAsync(
        IReadOnlyCollection<int> projectIds, bool requireIncludedSheet, ApprovalQueueCursor? after, int take,
        IReadOnlyCollection<long> participatedDocumentIds, OwnedDocumentsScope owned, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(owned);
        return ListSubmittedCoreAsync(projectIds, requireIncludedSheet, after, take, participatedDocumentIds, owned, ct);
    }

    private async Task<IReadOnlyList<ApprovalQueueCandidate>> ListSubmittedCoreAsync(
        IReadOnlyCollection<int> projectIds, bool requireIncludedSheet, ApprovalQueueCursor? after, int take,
        IReadOnlyCollection<long> participatedDocumentIds, OwnedDocumentsScope? owned, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        ArgumentNullException.ThrowIfNull(participatedDocumentIds);

        // Масив, а не інтерфейс: Contains над масивом EF перекладає в IN (...).
        var participated = participatedDocumentIds.ToArray();
        var ownedProjects = owned?.ProjectIds.ToArray() ?? [];
        var ownerUserId = owned?.UserId ?? 0;
        if (projectIds.Count == 0 && participated.Length == 0 && ownedProjects.Length == 0)
        {
            return [];
        }

        // ✎ B138: стан версії без погодження (старий Submitted після переносу версії) у черзі не з'являється.
        // ✎ B144 (замір): версії без погодження — заздалегідь; немає жодної — запит рівно той, що до B138.
        var noneVersionIds = await db.NoneVersionIdsAsync(ct).ConfigureAwait(false);
        var submitted =
            from a in db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db, noneVersionIds)
            join d in db.Documents.AsNoTracking() on a.DocumentId equals d.Id
            where a.Status == DocumentStatus.Submitted
            select new { a, d };

        // ✎ D-444 (AN-131): документи учасника — ДОДАТКОВО до проєктів; без надань — попередній предикат.
        // ✎ P-1129-ACCESS (3a, AC-12): власні документи в проєктах режиму власника — тим самим запитом. Без них (Legacy) —
        // рівно попередній предикат.
        if (ownedProjects.Length == 0)
        {
            submitted = participated.Length == 0
                ? submitted.Where(x => projectIds.Contains(x.d.ProjectId))
                : submitted.Where(x => projectIds.Contains(x.d.ProjectId) || participated.Contains(x.d.Id));
        }
        else
        {
            submitted = participated.Length == 0
                ? submitted.Where(x => projectIds.Contains(x.d.ProjectId)
                                       || (ownedProjects.Contains(x.d.ProjectId) && x.d.CreatedByUserId == ownerUserId))
                : submitted.Where(x => projectIds.Contains(x.d.ProjectId)
                                       || (ownedProjects.Contains(x.d.ProjectId) && x.d.CreatedByUserId == ownerUserId)
                                       || participated.Contains(x.d.Id));
        }

        var query = submitted.Select(x => new
        {
            x.a.Id,
            x.a.DocumentId,
            x.d.ProjectId,
            x.d.BusinessKey,
            x.a.SheetDefId,
            x.a.SheetCopyId,
            x.a.PeriodKey,
            DocumentTemplateId = x.d.TemplateId,
            SubmittedAt = x.a.SubmittedAt ?? DateTime.MinValue,
            x.a.SubmittedByUserId,
            x.a.CurrentStepId,
            OwnerUserId = x.d.CreatedByUserId,
            DocumentNameL10n = x.d.NameL10n,
        });

        // RS: у складі має бути САМЕ цей рядок — оригінал (без копій) або копія за її Id.
        // ✎ B2 (L5, дефект 1): склад після переносу «з місяця X» — на аркушах ЧИННОЇ версії для всіх періодів, а стани
        // періодів < X — на аркушах СТАРОЇ: рядок складу зіставляється зі станом за аркушем версії ПЕРІОДУ СТАНУ
        // (`PeriodSheetRule.StateOf`), а не за `s.SheetDefId`. Тим самим запитом (правило — підзапит у SQL), без звернень на рядок.
        if (requireIncludedSheet)
        {
            query = query.Where(x => db.DocumentSheets.Any(
                    s => s.DocumentId == x.DocumentId && PeriodSheetRule.StateOf(s, x.PeriodKey) == x.SheetDefId && s.IsIncluded
                         && ((x.SheetCopyId == null && s.CopyOfId == null) || s.Id == x.SheetCopyId)))
                .Expand(db);
        }

        if (after is not null)
        {
            var at = new DateTime(after.SubmittedAtTicks, DateTimeKind.Utc);
            var id = after.StateId;
            query = query.Where(x => x.SubmittedAt > at || (x.SubmittedAt == at && x.Id > id));
        }

        var page = await query
            .OrderBy(x => x.SubmittedAt)
            .ThenBy(x => x.Id)
            .Take(take)
            .Select(x => new
            {
                x.Id,
                x.DocumentId,
                x.ProjectId,
                x.BusinessKey,
                x.SheetDefId,
                x.SheetCopyId,
                x.PeriodKey,
                x.SubmittedAt,
                x.SubmittedByUserId,
                x.CurrentStepId,
                x.DocumentTemplateId,
                x.OwnerUserId,
                x.DocumentNameL10n,
                SubmittedByDisplayName = db.Users
                    .Where(u => u.Id == x.SubmittedByUserId)
                    .Select(u => u.DisplayName)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return
        [
            .. page.Select(x => new ApprovalQueueCandidate(
                x.Id,
                x.DocumentId,
                x.ProjectId,
                x.BusinessKey,
                x.SheetDefId,
                x.PeriodKey,
                DateTime.SpecifyKind(x.SubmittedAt, DateTimeKind.Utc),
                x.SubmittedByUserId,
                x.SubmittedByDisplayName,
                x.CurrentStepId)
            {
                SheetCopyId = x.SheetCopyId,
                DocumentTemplateId = x.DocumentTemplateId,
                DocumentOwnerUserId = x.OwnerUserId,
                DocumentNameL10n = x.DocumentNameL10n,
            }),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<Application.Security.ParticipationGrant>>> ListOwnWorkAsync(
        int userId, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        var ids = documentIds.ToArray();
        var rows = await (
                from r in db.EditAssignmentRecipients.AsNoTracking()
                join a in db.EditAssignments.AsNoTracking() on r.AssignmentId equals a.Id
                where r.UserId == userId && ids.Contains(a.DocumentId) && a.Level >= GrantLevel.Write
                orderby a.DocumentId, a.Id
                select new { a.DocumentId, a.Level, a.SheetCode, a.TableCode, a.PeriodKeyValue, a.MonthNumber })
            .Take(Domain.Entities.Documents.EditAssignment.MaxPerDocument * Math.Max(1, ids.Length))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.DocumentId)
            .ToDictionary(
                g => g.Key,
                IReadOnlyList<Application.Security.ParticipationGrant> (g) =>
                [
                    .. g.Select(r => new Application.Security.ParticipationGrant(
                        r.Level, r.SheetCode, r.TableCode, r.PeriodKeyValue is { } p ? new PeriodKey(p) : null, r.MonthNumber)),
                ]);
    }

    /// <inheritdoc />
    public async Task<int?> TemplateVersionOfAsync(int projectId, int templateId, int periodKey, CancellationToken ct)
        => await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => (int?)EcrDbContext.TemplateVersionOf(p.Id, templateId, periodKey))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ D-449. ⚠ ОДИН запит на порцію (ім'я того, хто повернув, — підзапитом у тому ж зверненні): без N+1.
    /// <para>
    /// Два види повернення (рішення координатора, узгоджено з поштовими подіями lane C):
    /// <list type="bullet">
    /// <item><c>Rejected</c> — відхилення погоджувачем: хто/коли — <c>ApprovedByUserId</c>/<c>ApprovedAt</c> (їх ставить
    /// <c>ApprovalState.Reject</c>), причина — <c>RejectedReason</c>;</item>
    /// <item><c>Draft</c>, чия ОСТАННЯ подія журналу (<c>wf.ApprovalEvent</c> аркуша й періоду) — <c>Reopen</c>: хто/коли/
    /// причина — <c>ReopenedByUserId</c>/<c>ReopenedAt</c>/<c>ReopenReason</c> стану. Це ті самі значення, що й у цій
    /// останній події: <c>ReopenDocumentHandler</c> пише їх обидва одним викликом в одній транзакції; поля стану дають
    /// keyset без підзапиту в порядку. Відкликання автором (<c>Recall</c>) теж веде в <c>Draft</c>, але останньою подією
    /// стає <c>Recall</c> — і рядок не потрапляє. Попередній фільтр <c>ReopenedAt != null</c> відсікає чернетки, яких
    /// ніколи не повертали, ще до підзапиту журналу.</item>
    /// </list>
    /// Повторне подання переводить стан у <c>Submitted</c> — рядок випадає з вибірки сам.
    /// </para>
    /// Порядок «момент повернення, ключ стану» детермінований; курсор — keyset.
    /// </remarks>
    public async Task<IReadOnlyList<ReturnedSheetCandidate>> ListReturnedAsync(
        int userId,
        IReadOnlyCollection<int> ownedProjectIds,
        bool requireIncludedSheet,
        ReturnedSheetsCursor? after,
        int take,
        IReadOnlyCollection<long> participatedDocumentIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ownedProjectIds);
        ArgumentNullException.ThrowIfNull(participatedDocumentIds);

        // Масиви, а не інтерфейси: `Contains` над масивом EF перекладає в `IN (...)`.
        var projects = ownedProjectIds.ToArray();
        var participated = participatedDocumentIds.ToArray();
        if (projects.Length == 0 && participated.Length == 0)
        {
            return [];
        }

        // ✎ B138: аркуш версії без погодження нікому не «повертається».
        // ✎ B144 (замір): версії без погодження — заздалегідь; немає жодної — запит рівно той, що до B138.
        var noneVersionIds = await db.NoneVersionIdsAsync(ct).ConfigureAwait(false);
        var returned =
            from a in db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db, noneVersionIds)
            join d in db.Documents.AsNoTracking() on a.DocumentId equals d.Id
            where a.Status == DocumentStatus.Rejected
                  || (a.Status == DocumentStatus.Draft
                      && a.ReopenedAt != null
                      && db.ApprovalEvents
                          .Where(e => e.DocumentId == a.DocumentId && e.SheetDefId == a.SheetDefId && e.PeriodKey == a.PeriodKey
                                      && e.SheetCopyId == a.SheetCopyId) // RS: журнал тієї самої копії
                          .OrderByDescending(e => e.At)
                          .ThenByDescending(e => e.Id)
                          .Select(e => (ApprovalAction?)e.Action)
                          .FirstOrDefault() == ApprovalAction.Reopen)
            select new { a, d };

        // Власник чи останній подавач — у видимих за ролями проєктах; учасник — у своїх документах.
        returned = participated.Length == 0
            ? returned.Where(x => (x.d.CreatedByUserId == userId || x.a.SubmittedByUserId == userId)
                                  && projects.Contains(x.d.ProjectId))
            : returned.Where(x => ((x.d.CreatedByUserId == userId || x.a.SubmittedByUserId == userId)
                                   && projects.Contains(x.d.ProjectId))
                                  || participated.Contains(x.d.Id));

        var query = returned.Select(x => new
        {
            x.a.Id,
            x.a.DocumentId,
            x.d.ProjectId,
            x.d.BusinessKey,
            x.d.NameL10n,
            x.d.CreatedByUserId,
            x.a.SubmittedByUserId,
            x.a.SheetDefId,
            x.a.SheetCopyId,
            x.a.PeriodKey,
            DocumentTemplateId = x.d.TemplateId,
            Reopened = x.a.Status == DocumentStatus.Draft,
            ReturnedAt = (x.a.Status == DocumentStatus.Rejected ? x.a.ApprovedAt : x.a.ReopenedAt) ?? DateTime.MinValue,
            ReturnedByUserId = x.a.Status == DocumentStatus.Rejected ? x.a.ApprovedByUserId : x.a.ReopenedByUserId,
            Reason = x.a.Status == DocumentStatus.Rejected ? x.a.RejectedReason : x.a.ReopenReason,
        });

        // ✎ B2 (L5, дефект 1): як у «На затвердження» — аркуш складу за версією періоду стану (`PeriodSheetRule.StateOf`).
        if (requireIncludedSheet)
        {
            query = query.Where(x => db.DocumentSheets.Any(
                    s => s.DocumentId == x.DocumentId && PeriodSheetRule.StateOf(s, x.PeriodKey) == x.SheetDefId && s.IsIncluded
                         && ((x.SheetCopyId == null && s.CopyOfId == null) || s.Id == x.SheetCopyId)))
                .Expand(db);
        }

        if (after is not null)
        {
            var at = new DateTime(after.ReturnedAtTicks, DateTimeKind.Utc);
            var id = after.StateId;
            query = query.Where(x => x.ReturnedAt > at || (x.ReturnedAt == at && x.Id > id));
        }

        var page = await query
            .OrderBy(x => x.ReturnedAt)
            .ThenBy(x => x.Id)
            .Take(take)
            .Select(x => new
            {
                x.Id,
                x.DocumentId,
                x.ProjectId,
                x.BusinessKey,
                x.NameL10n,
                x.CreatedByUserId,
                x.SubmittedByUserId,
                x.SheetDefId,
                x.SheetCopyId,
                x.PeriodKey,
                x.DocumentTemplateId,
                x.Reopened,
                x.ReturnedAt,
                x.ReturnedByUserId,
                x.Reason,
                ReturnedByDisplayName = db.Users
                    .Where(u => u.Id == x.ReturnedByUserId)
                    .Select(u => u.DisplayName)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return
        [
            .. page.Select(x => new ReturnedSheetCandidate(
                x.Id,
                x.DocumentId,
                x.ProjectId,
                x.BusinessKey,
                x.NameL10n,
                x.CreatedByUserId,
                x.SheetDefId,
                x.PeriodKey,
                DateTime.SpecifyKind(x.ReturnedAt, DateTimeKind.Utc),
                x.ReturnedByDisplayName,
                x.Reason ?? string.Empty)
            {
                SubmittedByUserId = x.SubmittedByUserId,
                ReturnedByUserId = x.ReturnedByUserId,
                Kind = x.Reopened ? ReturnKind.Reopened : ReturnKind.Rejected,
                SheetCopyId = x.SheetCopyId,
                DocumentTemplateId = x.DocumentTemplateId,
            }),
        ];
    }
}
