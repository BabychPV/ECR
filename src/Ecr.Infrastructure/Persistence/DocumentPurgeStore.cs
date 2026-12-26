using System.Globalization;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ 29.11 (document-purge): видалення ОДНОГО документа з усіма даними (<see cref="IDocumentPurgeStore"/>,
/// <c>PurgeDocumentHandler</c>) — дзеркало <see cref="ProjectPurgeStore"/> для документа.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Видалення йде НАЯВНИМ сховищем, а не другою копією переліку таблиць: робочі дані документа —
/// <see cref="IDocumentDeletionStore.DeleteAsync"/> (той самий метод, що видаляє чернетку). Тут — лише те, чого в
/// чернетки бути не може: історія погодження (<c>wf.ApprovalEvent</c>, <c>calc.SubmissionSnapshot</c>) і скасування задач
/// документа. Проєкт, його періоди, прогони рівня проєкту й сусідні документи лишаються.
/// </para>
/// <para>
/// ⚠ Журнали аудиту (<c>aud.*</c>) і архів (<c>arc.*</c>) НЕ видаляються: аудит незмінний, а документ з архівом сюди не
/// доходить (B69, відмова в обробнику). Історія темпоральних таблиць — як у видаленні проєкту: SQL Server веде її сам.
/// </para>
/// </remarks>
public sealed class DocumentPurgeStore(
    EcrDbContext db,
    IDocumentDeletionStore documents,
    IDependencyGraphProvider graph) : IDocumentPurgeStore
{
    /// <inheritdoc />
    public Task LockProjectOfAsync(long documentId, CancellationToken ct)
        => db.Database.SqlQuery<int>($"""
            SELECT p.Id AS Value
              FROM doc.Project AS p WITH (UPDLOCK, ROWLOCK)
             WHERE p.Id = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = {documentId})
            """).ToListAsync(ct);

    /// <inheritdoc />
    public async Task<DocumentPurgeFacts?> ReadFactsAsync(long documentId, bool lockForDelete, CancellationToken ct)
    {
        if (lockForDelete)
        {
            // ⚠ UPDLOCK у транзакції видалення: паралельна архівація проєкту чи зміна документа чекають кінця видалення.
            await db.Database.SqlQuery<int>($"""
                SELECT p.Id AS Value
                  FROM doc.Document AS d WITH (UPDLOCK, ROWLOCK)
                  JOIN doc.Project AS p WITH (UPDLOCK, ROWLOCK) ON p.Id = d.ProjectId
                 WHERE d.Id = {documentId}
                """).ToListAsync(ct).ConfigureAwait(false);
        }

        var row = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                join t in db.Templates.AsNoTracking() on d.TemplateId equals (int?)t.Id into tj
                from t in tj.DefaultIfEmpty()
                select new
                {
                    d.ProjectId,
                    d.BusinessKey,
                    ProjectCode = p.Code,
                    p.ExcludeFromSources,
                    p.Status,
                    p.IsArchiving,
                    TemplateCode = t == null ? null : t.Code,
                })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var docIds = new List<long> { documentId };

        var runIds = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == documentId)
            .Select(r => r.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var counts = new DocumentPurgeCounts(
            Cells: await CellCountAsync(documentId, ct).ConfigureAwait(false),
            CalculationResults: await db.CalculationResults.AsNoTracking()
                .LongCountAsync(r => r.DocumentId == documentId || runIds.Contains(r.CalculationRunId), ct).ConfigureAwait(false),
            CalculationRuns: runIds.Count,
            CalculationIssues: await db.CalculationIssues.AsNoTracking()
                .LongCountAsync(i => i.DocumentId == documentId || runIds.Contains(i.CalculationRunId), ct).ConfigureAwait(false),
            ApprovalEvents: await db.ApprovalEvents.AsNoTracking()
                .LongCountAsync(e => e.DocumentId == documentId, ct).ConfigureAwait(false),
            ApprovalStates: await db.ApprovalStates.AsNoTracking()
                .LongCountAsync(s => s.DocumentId == documentId, ct).ConfigureAwait(false),
            SubmissionSnapshots: await db.SubmissionSnapshots.AsNoTracking()
                .LongCountAsync(s => s.DocumentId == documentId, ct).ConfigureAwait(false),
            ChatMessages: await db.TableDiscussionMessages.AsNoTracking()
                .LongCountAsync(m => m.DocumentId == documentId, ct).ConfigureAwait(false));

        var months = await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == documentId)
            .Select(i => i.PeriodKeyValue)
            .Distinct()
            .OrderBy(k => k)
            .ToListAsync(ct).ConfigureAwait(false);

        // B69: дані документа в архіві (копії аркушів теж — архівний екземпляр несе SheetCopyId) — архів незмінний.
        var archived = await db.Database.SqlQuery<int>($"""
            SELECT DISTINCT a.PeriodKey AS Value
              FROM arc.TableInstance AS a
             WHERE a.DocumentId = {documentId}
            """).OrderBy(k => k).ToListAsync(ct).ConfigureAwait(false);

        var eventMaps = await ProjectPurgeStore.EventMapDependantsAsync(db, row.ProjectCode, docIds, ct).ConfigureAwait(false);

        // B80: читачі — будь-який ІНШИЙ документ, зокрема того самого проєкту (проєкт лишається, тож і його споживачі).
        var dependants = await ProjectPurgeStore
            .SourceDependantsAsync(db, graph, excludeProjectId: null, row.ExcludeFromSources, docIds, ct).ConfigureAwait(false);

        var approvedMonths = await db.ApprovalStates.AsNoTracking()
            .Where(s => s.DocumentId == documentId && s.Status == Domain.Enums.DocumentStatus.Approved)
            .Select(s => s.PeriodKey)
            .Distinct()
            .OrderBy(k => k)
            .ToListAsync(ct).ConfigureAwait(false);

        return new DocumentPurgeFacts(
            row.ProjectId,
            row.ProjectCode,
            row.Status,
            row.IsArchiving,
            row.BusinessKey,
            row.TemplateCode,
            counts,
            months,
            archived,
            dependants,
            eventMaps,
            approvedMonths);
    }

    /// <inheritdoc />
    public async Task<ProjectPurgeResult> PurgeAsync(long documentId, CancellationToken ct)
    {
        try
        {
            return await PurgeCoreAsync(documentId, ct).ConfigureAwait(false);
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 547)
        {
            // Під час видалення з'явився рядок, якого немає у фактах (нова мапа подій, передача тощо): DELETE падає на FK.
            // Транзакція викликача відкочується — нічого не видалено; людині 409 з причиною, не 500.
            throw new Application.Errors.ConcurrencyConflictException(
                Domain.Errors.ErrorCodes.DocumentSubmitted,
                $"Документ {documentId} змінився під час видалення (FK: {ex.Message}). Нічого не видалено — повторіть.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0409.purgeConcurrentChange",
                    ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    private async Task<ProjectPurgeResult> PurgeCoreAsync(long documentId, CancellationToken ct)
    {
        // Задачі документа — та сама семантика, що «Скасувати» в черзі (як у ProjectPurgeStore): у черзі — Cancelled
        // одразу, виконувана — CancelRequestedAt. Рядки задач лишаються історією (itg.JobProgress без FK на документ).
        var cancelledJobs = await db.Database.ExecuteSqlAsync($"""
            UPDATE itg.JobProgress
               SET [State] = CASE WHEN [State] = 'Queued' THEN 'Cancelled' ELSE [State] END,
                   CancelRequestedAt = CASE WHEN [State] = 'Running'
                       THEN ISNULL(CancelRequestedAt, SYSUTCDATETIME()) ELSE CancelRequestedAt END,
                   UpdatedAt = SYSUTCDATETIME()
             WHERE [State] IN ('Queued', 'Running')
               AND DocumentId = {documentId}
            """, ct).ConfigureAwait(false);

        // Історія погодження — FK на документ без каскаду; у чернетки її немає, тому DocumentDeletionStore її не чіпає.
        // ⚠ Рівність за PeriodKey (відсічка партицій): ключі — з самих рядків документа.
        foreach (var key in await db.ApprovalEvents.AsNoTracking().Where(e => e.DocumentId == documentId)
                     .Select(e => e.PeriodKey).Distinct().ToListAsync(ct).ConfigureAwait(false))
        {
            await db.ApprovalEvents.Where(e => e.PeriodKey == key && e.DocumentId == documentId)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        foreach (var key in await db.SubmissionSnapshots.AsNoTracking().Where(s => s.DocumentId == documentId)
                     .Select(s => s.PeriodKey).Distinct().ToListAsync(ct).ConfigureAwait(false))
        {
            await db.SubmissionSnapshots.Where(s => s.PeriodKey == key && s.DocumentId == documentId)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        var cells = await documents.DeleteAsync(documentId, ct).ConfigureAwait(false);
        return new ProjectPurgeResult(cells, cancelledJobs);
    }

    private Task<long> CellCountAsync(long documentId, CancellationToken ct)
    {
        var instances = db.TableInstances.Where(i => i.DocumentId == documentId);
        var rows = db.TableRows.Where(r => instances.Any(i => i.Id == r.TableInstanceId && i.PeriodKeyValue == r.PeriodKeyValue));
        return db.CellValues.AsNoTracking()
            .LongCountAsync(c => rows.Any(r => r.Id == c.TableRowId && r.PeriodKeyValue == c.PeriodKeyValue), ct);
    }
}
