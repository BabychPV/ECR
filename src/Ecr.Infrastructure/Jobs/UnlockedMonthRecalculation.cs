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

/// <summary>Implementation of <see cref="IUnlockedMonthRecalculation"/>: three set-based statements, no query per month or row.</summary>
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
    /// The last calculation of the month is the last full one (<see cref="FullCalculation"/>); see the port for the rest. A run without a
    /// document covers every document of the month.
    /// ⛔ Two statements, joined here and not by the server: for a project newer than the statistics the server expects one run and one
    /// document, and then any join of the two reads the runs of the project again for each month of each document, for seconds, while the
    /// project is locked. The hints hold the order "months, documents, their rows", so each run and each table of a month is read once.
    /// <c>TOP (2147483647)</c> cuts nothing, it is a barrier for the optimizer: as a plain join with the same hint the server found no
    /// plan for some projects (error 8622).
    /// </remarks>
    internal static async Task<List<MonthRow>> FindMigratedAsync(EcrDbContext db, UnlockedMonths scope, CancellationToken ct)
    {
        var runs = (await RunsAsync(db, scope, ct).ConfigureAwait(false)).ToLookup(r => (r.DocumentId, r.PeriodKey));
        var found = new List<MonthRow>();
        foreach (var month in await MigratedAsync(db, scope, ct).ConfigureAwait(false))
        {
            // Max of DateTime? skips the missing ones.
            var covering = runs[(month.DocumentId, month.PeriodKey)].Concat(runs[(null, month.PeriodKey)]).ToList();
            var calculatedAt = covering.Max(r => r.CalculatedAt);
            if (calculatedAt is null || month.MigratedAt > calculatedAt || month.ReturnedSheetMigratedAt > scope.Returned?.ApprovedAt)
            {
                found.Add(new MonthRow(month.DocumentId, month.PeriodKey, calculatedAt, covering.Max(r => (DateTime?)r.StartedAt)));
            }
        }

        return found;
    }

    /// <summary>The current runs of the months: of one document and of the whole project, or of all documents.</summary>
    private static async Task<List<RunRow>> RunsAsync(EcrDbContext db, UnlockedMonths scope, CancellationToken ct)
    {
        static string Runs(string columns, string document) => $$"""
            SELECT TOP (2147483647) c.DocumentId, c.StartedAt, {{FullCalculation.Since("c")}} AS CalculatedAt
              FROM calc.CalculationRun AS c WITH (FORCESEEK(UX_CalculationRun_Current ({{columns}})))
             WHERE c.ProjectId = {0} AND c.PeriodKey = p.PeriodKey AND c.Status = 'Current'{{document}}
            """;

        const string Document = "ProjectId, PeriodKey, DocumentId";
        var ofMonth = scope.DocumentId is null
            ? Runs("ProjectId, PeriodKey", "")
            : $"{Runs(Document, " AND c.DocumentId = {2}")}\nUNION ALL\n{Runs(Document, " AND c.DocumentId IS NULL")}";
        var runs = await db.Database
            .SqlQuery<RunRow>(FormattableStringFactory.Create($$"""
                SELECT r.DocumentId, p.PeriodKey, r.StartedAt, r.CalculatedAt
                  FROM doc.Period AS p
                 CROSS APPLY ({{ofMonth}}) AS r
                 WHERE p.ProjectId = {0}
                   AND ({1} IS NULL OR p.PeriodKey IN (SELECT CAST(k.[value] AS int) FROM OPENJSON({1}) AS k))
                OPTION (RECOMPILE)
                """, scope.ProjectId, Periods(scope), scope.DocumentId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return runs.ConvertAll(r => r with
        {
            StartedAt = DateTime.SpecifyKind(r.StartedAt, DateTimeKind.Utc),
            CalculatedAt = r.CalculatedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
        });
    }

    /// <summary>The months of the documents with a table that a migration changed.</summary>
    private static async Task<List<MigratedRow>> MigratedAsync(EcrDbContext db, UnlockedMonths scope, CancellationToken ct)
    {
        var months = await db.Database
            .SqlQuery<MigratedRow>($"""
                SELECT ti.DocumentId, ti.PeriodKey, MAX(ti.ModifiedAt) AS MigratedAt,
                       MAX(CASE WHEN t.SheetDefId = {scope.Returned?.SheetDefId} THEN ti.ModifiedAt END) AS ReturnedSheetMigratedAt
                  FROM doc.Period AS p
                  JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
                 CROSS APPLY (SELECT TOP (2147483647) i.DocumentId, i.PeriodKey, i.TableDefId, i.ModifiedAt
                                FROM doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance (PeriodKey, DocumentId)))
                               WHERE i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id AND i.ModifiedAt > i.CreatedAt) AS ti
                  JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId
                 WHERE p.ProjectId = {scope.ProjectId}
                   AND ({Periods(scope)} IS NULL OR p.PeriodKey IN (SELECT CAST(k.[value] AS int) FROM OPENJSON({Periods(scope)}) AS k))
                   AND ({scope.DocumentId} IS NULL OR d.Id = {scope.DocumentId})
                 GROUP BY ti.DocumentId, ti.PeriodKey
                OPTION (RECOMPILE)
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return months.ConvertAll(m => m with
        {
            MigratedAt = DateTime.SpecifyKind(m.MigratedAt, DateTimeKind.Utc),
            ReturnedSheetMigratedAt = m.ReturnedSheetMigratedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
        });
    }

    private static string? Periods(UnlockedMonths scope) => scope.PeriodKeys is null ? null : JsonSerializer.Serialize(scope.PeriodKeys);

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
        // because the submit gate asks only about the tables a sheet reads. An entry newer than the last run is not repeated: it comes
        // first in the numbering of its sheet, so the entries of a month are read once and not for each sheet.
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
                SELECT {now}, m.d, m.p, ti.Id, ti.TableDefId, r.Id, r.RowKey,
                       1, 0, {CellChangeOrigins.VersionMigration}, NULL
                  FROM OPENJSON({months}) WITH (d bigint, p int, c datetime2(3), l datetime2(3)) AS m
                 CROSS APPLY (SELECT TOP (2147483647) i.Id, i.TableDefId, i.CreatedAt
                                FROM doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance (PeriodKey, DocumentId)))
                               WHERE i.PeriodKey = m.p AND i.DocumentId = m.d AND i.ModifiedAt > i.CreatedAt) AS ti
                 CROSS APPLY (SELECT TOP (2147483647) w.Id, w.RowKey, w.ModifiedAt
                                FROM doc.TableRow AS w WITH (FORCESEEK)
                               WHERE w.PeriodKey = m.p AND w.TableInstanceId = ti.Id
                                 AND w.RowDefId IS NOT NULL AND w.IsDeleted = 0 AND w.ModifiedAt > ti.CreatedAt) AS r
                 WHERE {addedRows} = CAST(1 AS bit)
                   AND (m.c IS NULL OR r.ModifiedAt > m.c
                        OR (r.ModifiedAt > {approvedAt}
                            AND ti.TableDefId IN (SELECT t.Id FROM cfg.TableDef AS t WHERE t.SheetDefId = {returnedSheet})))
                   AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS cv WITH (FORCESEEK) WHERE cv.PeriodKey = m.p AND cv.TableRowId = r.Id)
                   AND NOT EXISTS (SELECT 1 FROM aud.RowChange AS rc WITH (FORCESEEK(IX_RowChange_Document (DocumentId, PeriodKey)))
                                    WHERE rc.DocumentId = m.d AND rc.PeriodKey = m.p AND rc.TableRowId = r.Id
                                      AND (m.l IS NULL OR rc.ChangedAt > m.l))
                UNION ALL
                SELECT {now}, sheet.d, sheet.p, sheet.InstanceId, sheet.TableDefId, 0, N'',
                       3, 0, {CellChangeOrigins.VersionMigration}, NULL
                  FROM (SELECT e.d, e.p, e.InstanceId, e.TableDefId, e.Marked,
                               ROW_NUMBER() OVER (PARTITION BY e.d, e.p, t.SheetDefId ORDER BY e.Marked DESC, e.TableDefId, e.InstanceId) AS Rn
                          FROM (SELECT m.d, m.p, ti.Id AS InstanceId, ti.TableDefId, 0 AS Marked, m.c, ti.ModifiedAt
                                  FROM OPENJSON({months}) WITH (d bigint, p int, c datetime2(3), l datetime2(3)) AS m
                                 CROSS APPLY (SELECT TOP (2147483647) i.Id, i.TableDefId, i.ModifiedAt
                                                FROM doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance (PeriodKey, DocumentId)))
                                               WHERE i.PeriodKey = m.p AND i.DocumentId = m.d AND i.ModifiedAt > i.CreatedAt) AS ti
                                 WHERE m.l IS NOT NULL
                                UNION ALL
                                SELECT m.d, m.p, rc.TableInstanceId, rc.TableDefId, 1, NULL, NULL
                                  FROM OPENJSON({months}) WITH (d bigint, p int, c datetime2(3), l datetime2(3)) AS m
                                 CROSS APPLY (SELECT TOP (2147483647) j.TableInstanceId, j.TableDefId
                                                FROM aud.RowChange AS j WITH (FORCESEEK(IX_RowChange_Document (DocumentId, PeriodKey)))
                                               WHERE j.DocumentId = m.d AND j.PeriodKey = m.p AND j.ChangedAt > m.l
                                                 AND j.TableRowId = 0) AS rc) AS e
                          JOIN cfg.TableDef AS t ON t.Id = e.TableDefId
                         WHERE e.Marked = 1 OR e.c IS NULL OR e.ModifiedAt > e.c
                            OR (e.ModifiedAt > {approvedAt} AND t.SheetDefId = {returnedSheet})) AS sheet
                 WHERE sheet.Rn = 1 AND sheet.Marked = 0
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

    /// <summary>A migrated month.</summary>
    /// <param name="DocumentId">Document.</param>
    /// <param name="PeriodKey">Month.</param>
    /// <param name="CalculatedAt">Start of the last run that calculated the whole document.</param>
    /// <param name="LastRunAt">Start of the last run of any scope.</param>
    internal sealed record MonthRow(long DocumentId, int PeriodKey, DateTime? CalculatedAt, DateTime? LastRunAt);

    private sealed record RunRow(long? DocumentId, int PeriodKey, DateTime StartedAt, DateTime? CalculatedAt);

    private sealed record MigratedRow(long DocumentId, int PeriodKey, DateTime MigratedAt, DateTime? ReturnedSheetMigratedAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Months opened after a version migration: {Targets}; {Queued} recalculations enqueued.")]
    private static partial void LogQueued(ILogger logger, int targets, int queued);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Months opened after a version migration: {Targets}; the recalculation was not enqueued. The months stay marked as out of date.")]
    private static partial void LogFailed(ILogger logger, Exception ex, int targets);
}
