using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IDocumentAccessModeStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class DocumentAccessModeStore(EcrDbContext db) : IDocumentAccessModeStore
{
    /// <summary>Скільки причин кожного виду найбільше повертається (відмові досить перших; кількість — у відмові).</summary>
    internal const int MaxItemsPerKind = 200;

    /// <inheritdoc />
    public async Task<Project?> FindForUpdateAsync(int projectId, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "FindForUpdateAsync called outside a transaction: the project row lock would be released immediately.");

        return await db.Projects
            .FromSql($"SELECT * FROM doc.Project WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE Id = {projectId}")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, int>?> CountBusyAsync(int projectId, DateTime utcNow, CancellationToken ct)
    {
        var noneVersionIds = await db.NoneVersionIdsAsync(ct).ConfigureAwait(false);
        var submitted = await (
                from a in db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db, noneVersionIds)
                join d in db.Documents.AsNoTracking() on a.DocumentId equals d.Id
                where d.ProjectId == projectId && a.Status == DocumentStatus.Submitted
                select a.Id)
            .CountAsync(ct).ConfigureAwait(false);
        var filled = await (
                from a in db.EditAssignments.AsNoTracking()
                join d in db.Documents.AsNoTracking() on a.DocumentId equals d.Id
                where d.ProjectId == projectId
                      && a.Level == GrantLevel.Write
                      && a.ValidationStatus == EditAssignmentValidationStatus.NotValidated
                      && a.Recipients.Any(r => r.Status == EditAssignmentRecipientStatus.Filled)
                select a.Id)
            .CountAsync(ct).ConfigureAwait(false);
        var foreign = await (
                from a in db.EditAssignments.AsNoTracking()
                join d in db.Documents.AsNoTracking() on a.DocumentId equals d.Id
                where d.ProjectId == projectId
                      && a.DelegatedByUserId != d.CreatedByUserId && (a.ExpiresAt == null || a.ExpiresAt > utcNow)
                select a.Id)
            .CountAsync(ct).ConfigureAwait(false);
        return new Dictionary<string, int>
        {
            [AccessModeBusyItem.Submitted] = submitted,
            [AccessModeBusyItem.Filled] = filled,
            [AccessModeBusyItem.Foreign] = foreign,
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AccessModeBusyItem>> ListBusyAsync(int projectId, DateTime utcNow, CancellationToken ct)
    {
        // ✎ B138: стан версії без погодження (старий Submitted після переносу версії) перемиканню не заважає.
        var noneVersionIds = await db.NoneVersionIdsAsync(ct).ConfigureAwait(false);
        var submitted = await (
                from a in db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db, noneVersionIds)
                join d in db.Documents.AsNoTracking() on a.DocumentId equals d.Id
                join s in db.SheetDefs.AsNoTracking() on a.SheetDefId equals s.Id
                where d.ProjectId == projectId && a.Status == DocumentStatus.Submitted
                orderby d.Id, a.Id
                select new { d.Id, d.BusinessKey, s.Code, a.PeriodKey })
            .Take(MaxItemsPerKind)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var assignments = await (
                from a in db.EditAssignments.AsNoTracking()
                join d in db.Documents.AsNoTracking() on a.DocumentId equals d.Id
                where d.ProjectId == projectId
                let filled = a.Level == GrantLevel.Write
                             && a.ValidationStatus == EditAssignmentValidationStatus.NotValidated
                             && a.Recipients.Any(r => r.Status == EditAssignmentRecipientStatus.Filled)
                let foreign = a.DelegatedByUserId != d.CreatedByUserId && (a.ExpiresAt == null || a.ExpiresAt > utcNow)
                where filled || foreign
                orderby d.Id, a.Id
                select new
                {
                    d.Id,
                    d.BusinessKey,
                    a.SheetCode,
                    a.TableCode,
                    a.PeriodKeyValue,
                    a.MonthNumber,
                    AssignmentId = a.Id,
                    Filled = filled,
                    Foreign = foreign,
                    RecipientCount = a.Recipients.Count,
                })
            .Take(MaxItemsPerKind)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var items = submitted
            .Select(s => new AccessModeBusyItem(
                AccessModeBusyItem.Submitted, s.Id, s.BusinessKey, s.Code, null, s.PeriodKey, null, null, 0))
            .ToList();

        foreach (var a in assignments)
        {
            if (a.Filled)
            {
                items.Add(new AccessModeBusyItem(
                    AccessModeBusyItem.Filled, a.Id, a.BusinessKey, a.SheetCode, a.TableCode, a.PeriodKeyValue,
                    a.MonthNumber, a.AssignmentId, a.RecipientCount));
            }

            if (a.Foreign)
            {
                items.Add(new AccessModeBusyItem(
                    AccessModeBusyItem.Foreign, a.Id, a.BusinessKey, a.SheetCode, a.TableCode, a.PeriodKeyValue,
                    a.MonthNumber, a.AssignmentId, a.RecipientCount));
            }
        }

        return items;
    }
}
