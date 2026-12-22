// src/Ecr.Infrastructure/Jobs/UnlockedMonthRecalculation.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Implementation of <see cref="IUnlockedMonthRecalculation"/>: two set-based statements, no query per month or row.</summary>
public sealed partial class UnlockedMonthRecalculation(
    EcrDbContext db,
    ICalculationTrigger trigger,
    ILogger<UnlockedMonthRecalculation>? logger = null) : IUnlockedMonthRecalculation
{
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalculationTarget>> MarkAsync(UnlockedMonths scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var migrated = await db.Database
            .SqlQuery<MonthRow>($"""
                SELECT d.Id AS DocumentId, p.PeriodKey AS PeriodKey
                  FROM doc.Period AS p
                  JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
                  OUTER APPLY (SELECT MAX(r.StartedAt) AS StartedAt
                                 FROM calc.CalculationRun AS r
                                WHERE r.Status = 'Current' AND r.ProjectId = d.ProjectId AND r.PeriodKey = p.PeriodKey
                                  AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)) AS run
                 WHERE p.ProjectId = {scope.ProjectId}
                   AND ({scope.PeriodKey} IS NULL OR p.PeriodKey = {scope.PeriodKey})
                   AND ({scope.DocumentId} IS NULL OR d.Id = {scope.DocumentId})
                   AND EXISTS (SELECT 1 FROM doc.TableInstance AS ti
                                WHERE ti.PeriodKey = p.PeriodKey AND ti.DocumentId = d.Id
                                  AND ti.ModifiedAt > ti.CreatedAt
                                  AND (run.StartedAt IS NULL OR ti.ModifiedAt > run.StartedAt
                                       OR ti.ModifiedAt > {scope.CalculatedNotAfter}))
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (migrated.Count == 0)
        {
            return [];
        }

        var targets = await trigger
            .FilterRecalculableAsync([.. migrated.Select(m => new CalculationTarget(m.DocumentId, new PeriodKey(m.PeriodKey)))], ct)
            .ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return [];
        }

        // Rows added by the migrations since the last run: template rows, never filled in, newer than the instance and the run, and
        // not journalled since the run. The entry has the time of the opening - from now on the row counts for this month.
        var months = JsonSerializer.Serialize(targets.Select(t => new { d = t.DocumentId, p = t.PeriodKey.Value }));
        var journalled = await db.Database
            .ExecuteSqlAsync(
                $"""
                INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                      Action, ChangedByUserId, Origin, CorrelationId)
                SELECT SYSUTCDATETIME(), ti.DocumentId, r.PeriodKey, ti.Id, ti.TableDefId, r.Id, r.RowKey,
                       1, 0, {CellChangeOrigins.VersionMigration}, NULL
                  FROM OPENJSON({months}) WITH (d bigint, p int) AS m
                  JOIN doc.Document AS d ON d.Id = m.d
                  JOIN doc.TableInstance AS ti ON ti.PeriodKey = m.p AND ti.DocumentId = m.d
                  JOIN doc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id
                  OUTER APPLY (SELECT MAX(c.StartedAt) AS StartedAt
                                 FROM calc.CalculationRun AS c
                                WHERE c.Status = 'Current' AND c.ProjectId = d.ProjectId AND c.PeriodKey = m.p
                                  AND (c.DocumentId = d.Id OR c.DocumentId IS NULL)) AS run
                 WHERE ti.ModifiedAt > ti.CreatedAt
                   AND r.RowDefId IS NOT NULL AND r.IsDeleted = 0
                   AND r.ModifiedAt > ti.CreatedAt
                   AND (run.StartedAt IS NULL OR r.ModifiedAt > run.StartedAt OR r.ModifiedAt > {scope.CalculatedNotAfter})
                   AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS cv WHERE cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id)
                   AND NOT EXISTS (SELECT 1 FROM aud.RowChange AS rc
                                    WHERE rc.DocumentId = m.d AND rc.PeriodKey = m.p AND rc.TableRowId = r.Id
                                      AND (run.StartedAt IS NULL OR rc.ChangedAt > run.StartedAt))
                """,
                ct)
            .ConfigureAwait(false);
        if (journalled > 0)
        {
            StaleCountsEpoch.Find(db)?.MarkDirty(db, targets.Select(t => (t.PeriodKey.Value, t.DocumentId)));
        }

        // The queue in the database commits the job together with the opening: submit and approve never see the open month without
        // it, and a failure to queue rolls the opening back. The in-memory queue is asked after the commit (EnqueueAsync).
        if (trigger.EnlistsInCallerTransaction)
        {
            var queued = await trigger.RequestManyAsync(targets, ct).ConfigureAwait(false);
            LogQueued(_logger, targets.Count, queued.Count);
            return [];
        }

        return targets;
    }

    /// <inheritdoc />
    public async Task EnqueueAsync(IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
        {
            return;
        }

        try
        {
            var queued = await trigger.RequestManyAsync(targets, ct).ConfigureAwait(false);
            LogQueued(_logger, targets.Count, queued.Count);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            LogFailed(_logger, ex, targets.Count);
        }
    }

    private sealed record MonthRow(long DocumentId, int PeriodKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Months opened after a version migration: {Targets}; {Queued} recalculations enqueued.")]
    private static partial void LogQueued(ILogger logger, int targets, int queued);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Months opened after a version migration: {Targets}; the recalculation was not enqueued. Months with added rows stay marked out of date.")]
    private static partial void LogFailed(ILogger logger, Exception ex, int targets);
}
