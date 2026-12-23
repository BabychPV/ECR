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
        var targets = await MarkCoreAsync(scope, only: null, addedRows: true, ct).ConfigureAwait(false);

        // The queue in the database commits the job together with the opening: submit and approve never see the open month without
        // it, and a failure to queue rolls the opening back. Many documents - one job of the project that asks for each of them
        // after the commit: asking takes about half a second per document, and here the project is locked. The in-memory queue is
        // asked after the commit (EnqueueAsync).
        if (targets.Count > 0 && jobs.EnlistsInCallerTransaction)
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
    public async Task MarkMigratedAsync(int projectId, IReadOnlyCollection<CalculationTarget>? changed, CancellationToken ct)
        => await MarkCoreAsync(new UnlockedMonths(projectId), changed, addedRows: false, ct).ConfigureAwait(false);

    /// <summary>The months of the scope whose template version changed after their last calculation, whatever their state is.</summary>
    /// <remarks>
    /// The last calculation of the month is the last full one (<see cref="FullCalculation"/>); see the port for the rest. The runs are
    /// grouped once and then joined: looked up for each document and month, they were read again for every document, and that took
    /// seconds while the project is locked. A run without a document covers every document of the month. The plan is made for each call:
    /// one document of a returned sheet and a whole project share the text.
    /// </remarks>
    internal static async Task<List<MonthRow>> FindMigratedAsync(EcrDbContext db, UnlockedMonths scope, CancellationToken ct)
    {
        var periods = scope.PeriodKeys is null ? null : JsonSerializer.Serialize(scope.PeriodKeys);
        return await db.Database
            .SqlQuery<MonthRow>(FormattableStringFactory.Create($$"""
                WITH runs AS (
                    SELECT r.DocumentId, r.PeriodKey, MAX(r.StartedAt) AS LastRunAt,
                           MAX({{FullCalculation.Since("r")}}) AS CalculatedAt
                      FROM calc.CalculationRun AS r
                     WHERE r.Status = 'Current' AND r.ProjectId = {0}
                       AND ({1} IS NULL OR r.PeriodKey IN (SELECT CAST(k.[value] AS int) FROM OPENJSON({1}) AS k))
                       AND ({2} IS NULL OR r.DocumentId = {2} OR r.DocumentId IS NULL)
                     GROUP BY r.DocumentId, r.PeriodKey),
                migrated AS (
                    SELECT ti.DocumentId, ti.PeriodKey, MAX(ti.ModifiedAt) AS MigratedAt,
                           MAX(CASE WHEN t.SheetDefId = {4} THEN ti.ModifiedAt END) AS ReturnedSheetMigratedAt
                      FROM doc.Period AS p
                      JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
                      JOIN doc.TableInstance AS ti ON ti.PeriodKey = p.PeriodKey AND ti.DocumentId = d.Id
                      JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId
                     WHERE p.ProjectId = {0}
                       AND ({1} IS NULL OR p.PeriodKey IN (SELECT CAST(k.[value] AS int) FROM OPENJSON({1}) AS k))
                       AND ({2} IS NULL OR d.Id = {2})
                       AND ti.ModifiedAt > ti.CreatedAt
                     GROUP BY ti.DocumentId, ti.PeriodKey)
                SELECT m.DocumentId, m.PeriodKey,
                       CONVERT(nvarchar(30), run.CalculatedAt, 126) AS CalculatedAt,
                       CONVERT(nvarchar(30), run.LastRunAt, 126) AS LastRunAt
                  FROM migrated AS m
                  LEFT JOIN runs AS own ON own.DocumentId = m.DocumentId AND own.PeriodKey = m.PeriodKey
                  LEFT JOIN runs AS shared ON shared.DocumentId IS NULL AND shared.PeriodKey = m.PeriodKey
                 CROSS APPLY (SELECT MAX(v.CalculatedAt) AS CalculatedAt, MAX(v.LastRunAt) AS LastRunAt
                                FROM (VALUES (own.CalculatedAt, own.LastRunAt), (shared.CalculatedAt, shared.LastRunAt))
                                     AS v (CalculatedAt, LastRunAt)) AS run
                 WHERE run.CalculatedAt IS NULL OR m.MigratedAt > run.CalculatedAt OR m.ReturnedSheetMigratedAt > {3}
                OPTION (RECOMPILE)
                """, scope.ProjectId, periods, scope.DocumentId, scope.Returned?.ApprovedAt, scope.Returned?.SheetDefId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>Finds the months, keeps those that may be recalculated and marks them.</summary>
    /// <param name="scope">Which months.</param>
    /// <param name="only">Narrows the months of the scope; <c>null</c> - all of them.</param>
    /// <param name="addedRows">Journal the rows added since; the running migration has already journalled its own.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<IReadOnlyList<CalculationTarget>> MarkCoreAsync(
        UnlockedMonths scope, IReadOnlyCollection<CalculationTarget>? only, bool addedRows, CancellationToken ct)
    {
        var returnedSheet = scope.Returned?.SheetDefId;
        var approvedAt = scope.Returned?.ApprovedAt;
        var migrated = await FindMigratedAsync(db, scope, ct).ConfigureAwait(false);
        if (only is not null)
        {
            var kept = only.Select(t => (t.DocumentId, t.PeriodKey.Value)).ToHashSet();
            migrated.RemoveAll(m => !kept.Contains((m.DocumentId, m.PeriodKey)));
        }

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
        // Every other change of the version (a formula, an empty row removed, a sheet that reads another one) leaves no row to journal,
        // but the results are older than it: each migrated sheet of a month with a result gets one entry without a row. Per sheet,
        // because the submit gate asks only about the tables a sheet reads. An entry newer than the last run is not repeated.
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
                 WHERE {addedRows} = CAST(1 AS bit) AND ti.ModifiedAt > ti.CreatedAt
                   AND r.RowDefId IS NOT NULL AND r.IsDeleted = 0
                   AND r.ModifiedAt > ti.CreatedAt
                   AND (m.c IS NULL OR r.ModifiedAt > m.c
                        OR (r.ModifiedAt > {approvedAt}
                            AND ti.TableDefId IN (SELECT t.Id FROM cfg.TableDef AS t WHERE t.SheetDefId = {returnedSheet})))
                   AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS cv WHERE cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id)
                   AND NOT EXISTS (SELECT 1 FROM aud.RowChange AS rc
                                    WHERE rc.DocumentId = m.d AND rc.PeriodKey = m.p AND rc.TableRowId = r.Id
                                      AND (m.l IS NULL OR rc.ChangedAt > m.l))
                UNION ALL
                SELECT {now}, sheet.d, sheet.p, sheet.InstanceId, sheet.TableDefId, 0, N'',
                       3, 0, {CellChangeOrigins.VersionMigration}, NULL
                  FROM (SELECT m.d, m.p, m.l, ti.Id AS InstanceId, ti.TableDefId, t.SheetDefId,
                               ROW_NUMBER() OVER (PARTITION BY m.d, m.p, t.SheetDefId ORDER BY ti.TableDefId, ti.Id) AS Rn
                          FROM OPENJSON({months}) WITH (d bigint, p int, c datetime2(3), l datetime2(3)) AS m
                          JOIN doc.TableInstance AS ti ON ti.PeriodKey = m.p AND ti.DocumentId = m.d
                          JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId
                         WHERE m.l IS NOT NULL AND ti.ModifiedAt > ti.CreatedAt
                           AND (m.c IS NULL OR ti.ModifiedAt > m.c
                                OR (ti.ModifiedAt > {approvedAt} AND t.SheetDefId = {returnedSheet}))) AS sheet
                 WHERE sheet.Rn = 1
                   AND NOT EXISTS (SELECT 1
                                     FROM aud.RowChange AS rc
                                     JOIN cfg.TableDef AS marked ON marked.Id = rc.TableDefId
                                    WHERE rc.DocumentId = sheet.d AND rc.PeriodKey = sheet.p AND rc.TableRowId = 0
                                      AND marked.SheetDefId = sheet.SheetDefId AND rc.ChangedAt > sheet.l)
                """,
                ct)
            .ConfigureAwait(false);
        if (journalled > 0)
        {
            StaleCountsEpoch.Find(db)?.MarkDirty(db, targets.Select(t => (t.PeriodKey.Value, t.DocumentId)));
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
    internal sealed record MonthRow(long DocumentId, int PeriodKey, string? CalculatedAt, string? LastRunAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Months opened after a version migration: {Targets}; {Queued} recalculations enqueued.")]
    private static partial void LogQueued(ILogger logger, int targets, int queued);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Months opened after a version migration: {Targets}; the recalculation was not enqueued. The months stay marked as out of date.")]
    private static partial void LogFailed(ILogger logger, Exception ex, int targets);
}
