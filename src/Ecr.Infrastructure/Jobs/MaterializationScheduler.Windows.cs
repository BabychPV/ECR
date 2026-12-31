// src/Ecr.Infrastructure/Jobs/MaterializationScheduler.Windows.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Row windows of months and sheets that can be written again.</summary>
public sealed partial class MaterializationScheduler
{
    // Waiting for an answer of the source. A window that still went on when it was read is asked for by the load itself, at any age.
    private const string Unanswered = $"""
        v.Status IN (N'{nameof(RowWindowValueStatus.NoData)}', N'{nameof(RowWindowValueStatus.Partial)}', N'{nameof(RowWindowValueStatus.SourceError)}')
        """;

    /// <summary>
    /// The tables of a project that wait for their source in the months that have been opened (<c>@months</c>), and their records without a full answer
    /// taken off, so that the load reads these windows whatever their age.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A table waits if a window has no full answer, or if a row with a start and an end has no record at all. A number that met an edit keeps its
    /// record: it is asked for at any age, and the record says whose number is in the cell. So does the number of a person.
    /// </para>
    /// <para>
    /// A column of a month may lie in the table of another one: the record stands at the table that was read, the number belongs to the month of the
    /// column. So the other open months of the year are looked at too, for the columns of the opened months only.
    /// </para>
    /// <para>
    /// The records are taken off in portions: one statement with 5,000 locks would take the lock of the whole table until the opening is committed. A
    /// table a move left on the former version (<c>@defs</c>: up to the month <c>b</c>) is always queued: its mapping names the columns of the new one.
    /// </para>
    /// </remarks>
    internal const string OpenedSql = $"""
        SET NOCOUNT ON;
        SELECT DISTINCT p.PeriodKey INTO #months
          FROM OPENJSON(@months) WITH (p int '$') AS j
          JOIN doc.Period AS p ON p.ProjectId = @project AND p.PeriodKey = j.p AND p.State IN (@open, @grace);
        SELECT j.t AS TableDefId, MAX(j.b) AS Before INTO #defs FROM OPENJSON(@defs) WITH (t int, b int) AS j GROUP BY j.t;
        SELECT m.TableDefId, m.TargetColumnDefId, m.StartColumnDefId, m.EndColumnDefId, CASE WHEN c.IsMonthColumn = 1 THEN c.MonthNumber END AS MonthNumber
          INTO #maps
          FROM ext.RowWindowMap AS m
          JOIN cfg.ColumnDef AS c ON c.Id = m.TargetColumnDefId
         WHERE m.IsActive = 1 AND m.TableDefId IN (SELECT f.TableDefId FROM #defs AS f);

        SELECT i.PeriodKey, i.Id AS TableInstanceId, i.TableDefId, CASE WHEN o.PeriodKey IS NULL THEN 0 ELSE 1 END AS Opened
          INTO #tables
          FROM doc.Period AS p
          LEFT JOIN #months AS o ON o.PeriodKey = p.PeriodKey
          JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
          JOIN doc.TableInstance AS i ON i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id AND i.SheetCopyId IS NULL
          JOIN #defs AS f ON f.TableDefId = i.TableDefId AND p.PeriodKey < f.Before
         WHERE p.ProjectId = @project AND p.State IN (@open, @grace)
           AND (o.PeriodKey IS NOT NULL
                OR EXISTS (SELECT 1 FROM #maps AS m JOIN #months AS x ON x.PeriodKey = p.PeriodKey / 100 * 100 + m.MonthNumber
                            WHERE m.TableDefId = i.TableDefId));

        SELECT v.PeriodKey, v.Id, v.TableInstanceId,
               CASE WHEN {Unanswered} AND ISNULL(v.ErrorCode, '') <> '{ErrorCodes.CellConflict}' THEN 1 ELSE 0 END AS TakeOff
          INTO #waiting
          FROM #tables AS w
         INNER LOOP JOIN ext.RowWindowValue AS v WITH (FORCESEEK (UX_RowWindowValue_Current (PeriodKey, TableInstanceId)))
            ON v.PeriodKey = w.PeriodKey AND v.TableInstanceId = w.TableInstanceId
         WHERE v.IsCurrent = 1
           AND ({Unanswered} OR v.ToUtc > v.RetrievedAt)
           AND EXISTS (SELECT 1 FROM ext.RowWindowMap AS m WHERE m.Id = v.RowWindowMapId AND m.IsActive = 1)
           AND (w.Opened = 1
                OR EXISTS (SELECT 1 FROM cfg.ColumnDef AS c JOIN #months AS x ON x.PeriodKey = w.PeriodKey / 100 * 100 + c.MonthNumber
                            WHERE c.Id = v.ColumnDefId AND c.IsMonthColumn = 1));

        SELECT w.PeriodKey, w.TableInstanceId INTO #asked FROM #waiting AS w
        UNION
        SELECT w.PeriodKey, w.TableInstanceId
          FROM #tables AS w
          JOIN #maps AS m ON m.TableDefId = w.TableDefId
          JOIN doc.TableRow AS r ON r.PeriodKey = w.PeriodKey AND r.TableInstanceId = w.TableInstanceId AND r.IsDeleted = 0
          JOIN doc.CellValue AS s ON s.PeriodKey = r.PeriodKey AND s.TableRowId = r.Id AND s.ColumnDefId = m.StartColumnDefId AND s.ValueDate IS NOT NULL
          JOIN doc.CellValue AS e ON e.PeriodKey = r.PeriodKey AND e.TableRowId = r.Id AND e.ColumnDefId = m.EndColumnDefId AND e.ValueDate IS NOT NULL
         WHERE (w.Opened = 1 OR EXISTS (SELECT 1 FROM #months AS x WHERE x.PeriodKey = w.PeriodKey / 100 * 100 + m.MonthNumber))
           AND NOT EXISTS (SELECT 1 FROM ext.RowWindowValue AS v WITH (FORCESEEK (UX_RowWindowValue_Current (PeriodKey, TableInstanceId, RowKey, ColumnDefId)))
                            WHERE v.IsCurrent = 1 AND v.PeriodKey = r.PeriodKey AND v.TableInstanceId = r.TableInstanceId AND v.RowKey = r.RowKey
                              AND v.ColumnDefId = m.TargetColumnDefId)
        UNION
        SELECT w.PeriodKey, w.TableInstanceId FROM #tables AS w
         WHERE w.Opened = 1 AND NOT EXISTS (SELECT 1 FROM #maps AS m WHERE m.TableDefId = w.TableDefId);

        CREATE TABLE #portion (PeriodKey int NOT NULL, Id bigint NOT NULL);
        DELETE #waiting WHERE TakeOff = 0;
        WHILE 1 = 1
        BEGIN
            TRUNCATE TABLE #portion;
            DELETE TOP (2000) w OUTPUT deleted.PeriodKey, deleted.Id INTO #portion FROM #waiting AS w;
            IF @@ROWCOUNT = 0 BREAK;
            UPDATE v SET IsCurrent = 0
              FROM #portion AS o
             INNER LOOP JOIN ext.RowWindowValue AS v WITH (FORCESEEK (PK_RowWindowValue (PeriodKey, Id))) ON v.PeriodKey = o.PeriodKey AND v.Id = o.Id
             WHERE v.IsCurrent = 1;
        END;
        SELECT a.TableInstanceId, a.PeriodKey FROM #asked AS a ORDER BY a.TableInstanceId;
        """;

    internal static object[] OpenedParameters(int projectId, IEnumerable<int> months, IEnumerable<(int TableDefId, int Before)> tableDefs) =>
    [
        new SqlParameter("@project", SqlDbType.Int) { Value = projectId },
        new SqlParameter("@months", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(months) },
        new SqlParameter("@defs", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(tableDefs.Select(t => new { t = t.TableDefId, b = t.Before })) },
        new SqlParameter("@open", SqlDbType.TinyInt) { Value = (byte)PeriodState.Open },
        new SqlParameter("@grace", SqlDbType.TinyInt) { Value = (byte)PeriodState.Grace },
    ];

    /// <summary>Queues the tables whose row windows wait for their source in the months that have been opened.</summary>
    /// <remarks>
    /// F417. The load skips a month that is closed, and the hourly job asks again only for some days after the end of a window
    /// (<c>RefetchWithinDays</c>). A month opened later kept its gaps for good. The records are taken off first: a job that starts at once has to find
    /// them gone. A repeated call finds these rows as rows without a record.
    /// </remarks>
    private async Task EnqueueWindowsOfOpenedAsync(int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        // A month a move has left on the former version has its table there, while the mapping names the new one (B2): up to the first month of that version.
        var correspondences = MappingTargetResolver.Correspondences(db);
        var active = db.RowWindowMaps.AsNoTracking().Where(m => m.IsActive);
        var mapped = await active
            .Select(m => new { m.TableDefId, Before = int.MaxValue })
            .Union(
                from k in correspondences
                join v in db.ProjectTemplateVersions.AsNoTracking() on k.MapVersionId equals v.TemplateVersionId
                where v.ProjectId == projectId && active.Any(m => m.TableDefId == k.MapTableDefId)
                select new { k.TableDefId, Before = v.FromPeriodKey })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (mapped.Count == 0)
        {
            return;
        }

        var tables = await db.Database
            .SqlQueryRaw<EmptiedWindowCells.Table>(OpenedSql, OpenedParameters(projectId, periodKeys, mapped.Select(m => (m.TableDefId, m.Before))))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (tables.Count > 0)
        {
            await EnqueueWindowsAsync([.. tables.Select(t => new RowWindowFetchRequest(t.TableInstanceId, t.PeriodKey))], ct).ConfigureAwait(false);
        }
    }

    /// <summary>Queues the row windows whose value was refused by the state of a sheet.</summary>
    /// <remarks>
    /// The hourly job reads a refused window again only for some days after its end (<c>RefetchWithinDays</c>), and a month is often
    /// returned later. So the refusal stops being the current record: a window without one is read again whatever its age.
    /// F417: only in open months. The load skips a closed one, so its refusals stay for the day it is opened (<see cref="EnqueueWindowsOfOpenedAsync"/>).
    /// </remarks>
    private async Task EnqueueRefusedWindowsAsync(int projectId, List<int> months, HashSet<long> instances, CancellationToken ct)
    {
        if (instances.Count == 0)
        {
            return;
        }

        var ids = instances.ToList();
        var refused = db.RowWindowValues.Where(v => v.IsCurrent
                                                    && months.Contains(v.PeriodKey)
                                                    && ids.Contains(v.TableInstanceId)
                                                    && v.Status == RowWindowValueStatus.SourceError
                                                    && v.ErrorCode == ErrorCodes.AccessDenied
                                                    && db.Periods.Any(p => p.ProjectId == projectId && p.PeriodKeyValue == v.PeriodKey
                                                                           && (p.State == PeriodState.Open || p.State == PeriodState.Grace)));
        var windows = await refused
            .AsNoTracking()
            .Select(v => new { v.TableInstanceId, v.PeriodKey })
            .Distinct()
            .OrderBy(v => v.TableInstanceId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (windows.Count == 0)
        {
            return;
        }

        // Queued first: if the queue fails, the refusal stays current and a later return finds it again.
        await EnqueueWindowsAsync([.. windows.Select(w => new RowWindowFetchRequest(w.TableInstanceId, w.PeriodKey))], ct).ConfigureAwait(false);
        await refused.ExecuteUpdateAsync(set => set.SetProperty(v => v.IsCurrent, false), ct).ConfigureAwait(false);
    }

    private async Task EnqueueWindowsAsync(List<RowWindowFetchRequest> tables, CancellationToken ct)
    {
        if (jobs.EnqueuesInBatch)
        {
            await jobs
                .EnqueueCoalescedManyAsync<IRowWindowFetchJob>([.. tables.Select(t => (RowWindowFetchTarget.Of(t.TableInstanceId), (object?)t))], ct)
                .ConfigureAwait(false);
            return;
        }

        foreach (var table in tables)
        {
            await jobs
                .EnqueueCoalescedAsync<IRowWindowFetchJob>(RowWindowFetchTarget.Of(table.TableInstanceId), table, ct, createdByUserId: null)
                .ConfigureAwait(false);
        }
    }
}
