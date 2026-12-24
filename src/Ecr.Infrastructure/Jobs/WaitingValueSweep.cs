// src/Ecr.Infrastructure/Jobs/WaitingValueSweep.cs
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Result of <see cref="WaitingValueSweep"/>.</summary>
/// <param name="Deleted">Values whose cell or mapping is gone.</param>
/// <param name="Queued">Sheets and months of documents whose sources were asked again.</param>
public sealed record WaitingSweepResult(int Deleted, int Queued);

/// <summary>
/// The nightly check of <c>ext.WaitingCellValue</c>. The return of a month asks the sources again at once; this finds the rest: a month
/// that stopped blocking in another way (the sheet left the document, a formula no longer reads the value), a job that was lost, a
/// cell or a mapping that is gone.
/// </summary>
/// <remarks>It never decides that a value no longer waits: it only queues the ordinary jobs, as the return of the sheet does.</remarks>
public sealed partial class WaitingValueSweep(
    EcrDbContext db, IMaterializationScheduler scheduler, IClock clock, ILogger<WaitingValueSweep> logger)
{
    private const int DocumentsPerQuery = 500;

    /// <summary>Values with nowhere to go: no instance, no column, a deleted row, or a mapping or binding that is deleted or switched off.</summary>
    public const string DeleteGoneSql = """
        DELETE w
          FROM ext.WaitingCellValue AS w
         WHERE NOT EXISTS (SELECT 1 FROM doc.TableInstance AS i WHERE i.PeriodKey = w.PeriodKey AND i.Id = w.TableInstanceId)
            OR NOT EXISTS (SELECT 1 FROM cfg.ColumnDef AS c WHERE c.Id = w.ColumnDefId AND c.IsDeleted = 0)
            OR (EXISTS (SELECT 1 FROM doc.TableRow AS r
                         WHERE r.PeriodKey = w.PeriodKey AND r.TableInstanceId = w.TableInstanceId AND r.RowKey = w.RowKey AND r.IsDeleted = 1)
                AND NOT EXISTS (SELECT 1 FROM doc.TableRow AS r
                                 WHERE r.PeriodKey = w.PeriodKey AND r.TableInstanceId = w.TableInstanceId AND r.RowKey = w.RowKey
                                   AND r.IsDeleted = 0))
            OR (w.Origin = 1
                AND NOT EXISTS (SELECT 1 FROM ext.EntityFieldMap AS m
                                 WHERE m.Id = w.MapId AND m.IsActive = 1
                                   AND (m.TargetRowKey = w.RowKey
                                        OR EXISTS (SELECT 1 FROM ext.CellSourceBinding AS b
                                                    WHERE b.EntityFieldMapId = m.Id AND b.RowKey = w.RowKey AND b.ColumnDefId = w.ColumnDefId
                                                      AND b.IsActive = 1))))
            OR (w.Origin = 2 AND NOT EXISTS (SELECT 1 FROM ext.SourceEventMap AS m WHERE m.Id = w.MapId AND m.IsActive = 1))
            OR (w.Origin = 3 AND NOT EXISTS (SELECT 1 FROM ext.RowWindowMap AS m WHERE m.Id = w.MapId AND m.IsActive = 1));
        """;

    /// <summary>
    /// Ends the decisions to leave an approved value that are over: the value is another, whatever changed it, or no month holds it back and
    /// it has not come in time after the reopening. The list of documents counts only values nobody has decided about.
    /// </summary>
    public const string EndDecisionsSql = $"""
        UPDATE w
           SET LeftAt = NULL, LeftByUserId = NULL, LeftApproved = NULL
          FROM ext.WaitingCellValue AS w
         WHERE w.LeftAt IS NOT NULL
           AND (NOT {WaitingValueStore.StillLeft}
                OR NOT EXISTS (
                    SELECT 1
                      FROM OPENJSON(w.BlockersJson) WITH (s int '$.sheetDefId', c bigint '$.copyId', periods nvarchar(max) '$.periods' AS JSON) AS b
                     CROSS APPLY OPENJSON(b.periods) AS q
                      JOIN wf.ApprovalState AS a
                        ON a.DocumentId = w.DocumentId AND a.SheetDefId = b.s AND a.PeriodKey = CAST(q.value AS int)
                       AND ISNULL(a.SheetCopyId, 0) = ISNULL(b.c, 0)
                     WHERE a.Status = 2 OR a.ReopenedAt >= DATEADD(SECOND, -@within, @now)));
        """;

    /// <summary>One pass.</summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<WaitingSweepResult> RunAsync(CancellationToken ct)
    {
        var deleted = await db.Database.ExecuteSqlRawAsync(DeleteGoneSql, ct).ConfigureAwait(false);

        _ = await db.Database
            .ExecuteSqlRawAsync(
                EndDecisionsSql,
                [
                    new SqlParameter("@within", (int)WaitingBlockers.WriteWithin.TotalSeconds),
                    new SqlParameter("@now", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = clock.UtcNow },
                ],
                ct)
            .ConfigureAwait(false);

        _ = await db.Database.ExecuteSqlRawAsync(WaitingValueStore.ForgetSetsSql, ct).ConfigureAwait(false);

        // States that hold a value back by either rule: of the cell's own month, or of a month that reads a shared value.
        List<DocumentStatus> keeping = [.. Enum.GetValues<DocumentStatus>().Where(s => SourceMonthRule.Keeps(s) || DependentMonthsRule.Blocks(s))];
        var now = clock.UtcNow;
        var queued = 0;
        var noneVersions = await db.NoneVersionIdsAsync(ct).ConfigureAwait(false);
        var after = 0L;
        while (await NextDocumentsAsync(after, ct).ConfigureAwait(false) is { Count: > 0 } ids)
        {
            after = ids[^1];

            // One line per sheet, month and set of blockers: ten thousand cells that wait for the same month are one question.
            var groups = await (
                    from w in db.WaitingCellValues.AsNoTracking()
                    where ids.Contains(w.DocumentId)
                    join t in db.TableDefs.AsNoTracking() on w.TableDefId equals t.Id
                    group w by new { w.DocumentId, t.SheetDefId, w.PeriodKey, w.BlockersJson } into g
                    select new { g.Key.DocumentId, g.Key.SheetDefId, g.Key.PeriodKey, g.Key.BlockersJson, LastSeenAt = g.Min(w => w.LastSeenAt) })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var states = (await db.ApprovalStates
                    .AsNoTracking()
                    .ExceptWorkflowNone(db, noneVersions)
                    .Where(a => ids.Contains(a.DocumentId) && keeping.Contains(a.Status))
                    .Select(a => new { a.DocumentId, a.SheetDefId, a.SheetCopyId, a.PeriodKey, a.Status })
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .ToDictionary(a => (a.DocumentId, a.SheetDefId, a.SheetCopyId, a.PeriodKey), a => a.Status);

            foreach (var target in groups
                         .Where(g => WaitingSweep.Of(
                             g.LastSeenAt,
                             exists: true,
                             WaitingBlockers.StillBlocking(
                                 WaitingBlockers.Parse(g.BlockersJson),
                                 (sheet, copy, period) => states.TryGetValue((g.DocumentId, sheet, copy, period), out var s) ? s : null),
                             now) == WaitingSweepAction.Queue)
                         .Select(g => (g.DocumentId, g.SheetDefId, g.PeriodKey))
                         .Distinct()
                         .Order())
            {
                try
                {
                    await scheduler
                        .EnqueueAfterSheetReturnAsync(target.DocumentId, target.SheetDefId, target.PeriodKey, ct)
                        .ConfigureAwait(false);
                    queued++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One document must not keep the others from being asked; the next night tries again.
                    LogNotQueued(logger, ex, target.DocumentId, target.SheetDefId, target.PeriodKey);
                }
            }
        }

        if (deleted > 0 || queued > 0)
        {
            LogSwept(logger, deleted, queued);
        }

        return new WaitingSweepResult(deleted, queued);
    }

    /// <summary>The next documents with waiting values, by number; empty at the end.</summary>
    private Task<List<long>> NextDocumentsAsync(long after, CancellationToken ct)
        => db.WaitingCellValues
            .AsNoTracking()
            .Where(w => w.DocumentId > after)
            .Select(w => w.DocumentId)
            .Distinct()
            .OrderBy(id => id)
            .Take(DocumentsPerQuery)
            .ToListAsync(ct);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Values waiting for the return of an approved month: {Deleted} had no cell or mapping any more; sources asked again for {Queued} sheets and months.")]
    private static partial void LogSwept(ILogger logger, int deleted, int queued);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Values waiting for the return of an approved month: the sources of document {DocumentId}, sheet {SheetDefId}, period {PeriodKey} were not asked again.")]
    private static partial void LogNotQueued(ILogger logger, Exception exception, long documentId, int sheetDefId, int periodKey);
}
