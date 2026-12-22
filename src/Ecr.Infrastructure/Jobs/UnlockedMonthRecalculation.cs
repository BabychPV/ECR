// src/Ecr.Infrastructure/Jobs/UnlockedMonthRecalculation.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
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
    IBackgroundJobScheduler jobs,
    IClock clock,
    ILogger<UnlockedMonthRecalculation>? logger = null) : IUnlockedMonthRecalculation
{
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalculationTarget>> MarkAsync(UnlockedMonths scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        // The last calculation of the month is the last full one (FullCalculation); see the port for the rest.
        var periods = scope.PeriodKeys is null ? null : JsonSerializer.Serialize(scope.PeriodKeys);
        var returnedSheet = scope.Returned?.SheetDefId;
        var approvedAt = scope.Returned?.ApprovedAt;
        var migrated = await db.Database
            .SqlQuery<MonthRow>(FormattableStringFactory.Create($$"""
                SELECT d.Id AS DocumentId, p.PeriodKey AS PeriodKey,
                       CONVERT(nvarchar(30), run.CalculatedAt, 126) AS CalculatedAt,
                       CONVERT(nvarchar(30), run.LastRunAt, 126) AS LastRunAt
                  FROM doc.Period AS p
                  JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
                  OUTER APPLY (SELECT MAX(r.StartedAt) AS LastRunAt,
                                      MAX({{FullCalculation.Since("r")}}) AS CalculatedAt
                                 FROM calc.CalculationRun AS r
                                WHERE r.Status = 'Current' AND r.ProjectId = d.ProjectId AND r.PeriodKey = p.PeriodKey
                                  AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)) AS run
                 WHERE p.ProjectId = {0}
                   AND ({1} IS NULL OR p.PeriodKey IN (SELECT CAST(k.[value] AS int) FROM OPENJSON({1}) AS k))
                   AND ({2} IS NULL OR d.Id = {2})
                   AND EXISTS (SELECT 1 FROM doc.TableInstance AS ti
                                WHERE ti.PeriodKey = p.PeriodKey AND ti.DocumentId = d.Id
                                  AND ti.ModifiedAt > ti.CreatedAt
                                  AND (run.CalculatedAt IS NULL OR ti.ModifiedAt > run.CalculatedAt
                                       OR (ti.ModifiedAt > {3} AND ti.TableDefId IN
                                             (SELECT t.Id FROM cfg.TableDef AS t WHERE t.SheetDefId = {4}))))
                """, scope.ProjectId, periods, scope.DocumentId, approvedAt, returnedSheet))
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

        // Rows added by the migrations since the last calculation: template rows, never filled in, newer than the instance and that
        // calculation (in a returned sheet - than its approval). A row already journalled after the last run of any scope is seen by
        // the staleness predicate, which compares with that run. The entry has the time of the opening - from now on the row counts
        // for this month - by the clock that also gives the start of a run.
        var open = targets.Select(t => (t.DocumentId, t.PeriodKey.Value)).ToHashSet();
        var months = JsonSerializer.Serialize(migrated
            .Where(m => open.Contains((m.DocumentId, m.PeriodKey)))
            .Select(m => new { d = m.DocumentId, p = m.PeriodKey, c = m.CalculatedAt, l = m.LastRunAt }));
        var now = clock.UtcNow;
        var journalled = await db.Database
            .ExecuteSqlAsync(
                $"""
                INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                      Action, ChangedByUserId, Origin, CorrelationId)
                SELECT {now}, ti.DocumentId, r.PeriodKey, ti.Id, ti.TableDefId, r.Id, r.RowKey,
                       1, 0, {CellChangeOrigins.VersionMigration}, NULL
                  FROM OPENJSON({months}) WITH (d bigint, p int, c datetime2(3), l datetime2(3)) AS m
                  JOIN doc.TableInstance AS ti ON ti.PeriodKey = m.p AND ti.DocumentId = m.d
                  JOIN doc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id
                 WHERE ti.ModifiedAt > ti.CreatedAt
                   AND r.RowDefId IS NOT NULL AND r.IsDeleted = 0
                   AND r.ModifiedAt > ti.CreatedAt
                   AND (m.c IS NULL OR r.ModifiedAt > m.c
                        OR (r.ModifiedAt > {approvedAt}
                            AND ti.TableDefId IN (SELECT t.Id FROM cfg.TableDef AS t WHERE t.SheetDefId = {returnedSheet})))
                   AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS cv WHERE cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id)
                   AND NOT EXISTS (SELECT 1 FROM aud.RowChange AS rc
                                    WHERE rc.DocumentId = m.d AND rc.PeriodKey = m.p AND rc.TableRowId = r.Id
                                      AND (m.l IS NULL OR rc.ChangedAt > m.l))
                """,
                ct)
            .ConfigureAwait(false);
        if (journalled > 0)
        {
            StaleCountsEpoch.Find(db)?.MarkDirty(db, targets.Select(t => (t.PeriodKey.Value, t.DocumentId)));
        }

        // The queue in the database commits the job together with the opening: submit and approve never see the open month without
        // it, and a failure to queue rolls the opening back. Many documents - one job of the project that asks for each of them
        // after the commit: asking takes about half a second per document, and here the project is locked. The in-memory queue is
        // asked after the commit (EnqueueAsync).
        if (jobs.EnlistsInCallerTransaction)
        {
            var queued = scope.DocumentId is null
                ? await MigrationRecalculation.EnqueueProjectMonthsAsync(jobs, scope.ProjectId, targets, ct).ConfigureAwait(false)
                : await MigrationRecalculation.RequestMonthsAsync(trigger, targets, ct).ConfigureAwait(false);
            LogQueued(_logger, targets.Count, queued);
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
            var queued = await MigrationRecalculation.RequestMonthsAsync(trigger, targets, ct).ConfigureAwait(false);
            LogQueued(_logger, targets.Count, queued);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            LogFailed(_logger, ex, targets.Count);
        }
    }

    /// <summary>A migrated month; the moments are ISO 8601 text: they only travel back to the second statement.</summary>
    private sealed record MonthRow(long DocumentId, int PeriodKey, string? CalculatedAt, string? LastRunAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Months opened after a version migration: {Targets}; {Queued} recalculations enqueued.")]
    private static partial void LogQueued(ILogger logger, int targets, int queued);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Months opened after a version migration: {Targets}; the recalculation was not enqueued. Months with added rows stay marked out of date.")]
    private static partial void LogFailed(ILogger logger, Exception ex, int targets);
}
