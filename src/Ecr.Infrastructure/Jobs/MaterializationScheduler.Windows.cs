// src/Ecr.Infrastructure/Jobs/MaterializationScheduler.Windows.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Row windows of months and sheets that can be written again.</summary>
public sealed partial class MaterializationScheduler
{
    /// <summary>
    /// The rows of a project in the months that have been opened (<c>@months</c>), one for each mapping of row windows, with the record they have.
    /// What is asked for is decided by <see cref="RowWindowFetch.WhenOpened"/>, the rule of the load itself.
    /// </summary>
    /// <remarks>
    /// <para>A row without a record comes only if it has a start and an end.</para>
    /// <para>
    /// A column of a month may lie in the table of another one: the record stands at the table that was read, the number belongs to the month of the
    /// column. So the other open months of the year are looked at too, for the columns of the opened months only.
    /// </para>
    /// <para>
    /// A table a move left on the former version (<c>@defs</c>: up to the month <c>b</c>) comes with a row of its own and its records, without a mapping:
    /// the mapping names the columns of the new version. It is always queued.
    /// </para>
    /// <para>With <c>@document</c> only its tables, and the closed months open for it count as open ones (F425).</para>
    /// </remarks>
    internal const string OpenedSql = """
        SET NOCOUNT ON;
        SELECT DISTINCT p.PeriodKey INTO #months
          FROM OPENJSON(@months) WITH (p int '$') AS j
          JOIN doc.Period AS p ON p.ProjectId = @project AND p.PeriodKey = j.p
           AND (p.State IN (@open, @grace)
                OR EXISTS (SELECT 1 FROM doc.DocumentPeriodReopen AS e WHERE e.DocumentId = @document AND e.PeriodKey = p.PeriodKey AND e.ClosedAt IS NULL AND e.OpenUntil > @now));
        SELECT j.t AS TableDefId, MAX(j.b) AS Before INTO #defs FROM OPENJSON(@defs) WITH (t int, b int) AS j GROUP BY j.t;
        SELECT m.Id, m.TableDefId, m.TargetColumnDefId, m.StartColumnDefId, m.EndColumnDefId, m.SelectorColumnDefId,
               CASE WHEN c.IsMonthColumn = 1 THEN c.MonthNumber END AS MonthNumber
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
         WHERE p.ProjectId = @project AND (@document IS NULL OR d.Id = @document)
           AND (p.State IN (@open, @grace)
                OR EXISTS (SELECT 1 FROM doc.DocumentPeriodReopen AS e WHERE e.DocumentId = @document AND e.PeriodKey = p.PeriodKey AND e.ClosedAt IS NULL AND e.OpenUntil > @now))
           AND (o.PeriodKey IS NOT NULL
                OR EXISTS (SELECT 1 FROM #maps AS m JOIN #months AS x ON x.PeriodKey = p.PeriodKey / 100 * 100 + m.MonthNumber
                            WHERE m.TableDefId = i.TableDefId));

        SELECT v.PeriodKey, v.TableInstanceId, v.RowKey, v.ColumnDefId, v.Id, v.RowWindowMapId, v.SourceEntityId, v.SourceField, v.FromUtc, v.ToUtc,
               v.Summary, v.TargetUnitId, v.Status, v.ErrorCode, v.RetrievedAt
          INTO #records
          FROM #tables AS w
         INNER LOOP JOIN ext.RowWindowValue AS v WITH (FORCESEEK (UX_RowWindowValue_Current (PeriodKey, TableInstanceId)))
            ON v.PeriodKey = w.PeriodKey AND v.TableInstanceId = w.TableInstanceId
         WHERE v.IsCurrent = 1;

        SELECT w.PeriodKey, w.TableInstanceId, m.Id AS MapId, s.ValueDate AS StartLocal, e.ValueDate AS EndLocal, COALESCE(g.Code, x.ValueString) AS Selector,
               r.RowKey, v.ColumnDefId, v.Id AS RecordId, v.RowWindowMapId, v.SourceEntityId, v.SourceField, v.FromUtc, v.ToUtc,
               v.Summary, v.TargetUnitId, v.Status, v.ErrorCode, v.RetrievedAt
          FROM #tables AS w
          JOIN #maps AS m ON m.TableDefId = w.TableDefId
          JOIN doc.TableRow AS r ON r.PeriodKey = w.PeriodKey AND r.TableInstanceId = w.TableInstanceId AND r.IsDeleted = 0
          LEFT JOIN #records AS v ON v.PeriodKey = r.PeriodKey AND v.TableInstanceId = r.TableInstanceId AND v.RowKey = r.RowKey AND v.ColumnDefId = m.TargetColumnDefId
          LEFT JOIN doc.CellValue AS s ON s.PeriodKey = r.PeriodKey AND s.TableRowId = r.Id AND s.ColumnDefId = m.StartColumnDefId
          LEFT JOIN doc.CellValue AS e ON e.PeriodKey = r.PeriodKey AND e.TableRowId = r.Id AND e.ColumnDefId = m.EndColumnDefId
          LEFT JOIN doc.CellValue AS x ON x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id AND x.ColumnDefId = m.SelectorColumnDefId
          LEFT JOIN dic.RegistryEntry AS g ON g.Id = x.ValueRegistryEntryId
         WHERE (w.Opened = 1 OR EXISTS (SELECT 1 FROM #months AS o WHERE o.PeriodKey = w.PeriodKey / 100 * 100 + m.MonthNumber))
           AND (v.Id IS NOT NULL OR (s.ValueDate IS NOT NULL AND e.ValueDate IS NOT NULL))
        UNION ALL
        SELECT w.PeriodKey, w.TableInstanceId, NULL, NULL, NULL, NULL, v.RowKey, v.ColumnDefId, v.Id, v.RowWindowMapId, v.SourceEntityId, v.SourceField,
               v.FromUtc, v.ToUtc, v.Summary, v.TargetUnitId, v.Status, v.ErrorCode, v.RetrievedAt
          FROM #tables AS w
          LEFT JOIN #records AS v ON v.PeriodKey = w.PeriodKey AND v.TableInstanceId = w.TableInstanceId
                                 AND EXISTS (SELECT 1 FROM ext.RowWindowMap AS m WHERE m.Id = v.RowWindowMapId AND m.IsActive = 1)
         WHERE w.Opened = 1 AND NOT EXISTS (SELECT 1 FROM #maps AS m WHERE m.TableDefId = w.TableDefId);
        """;

    /// <summary>
    /// Takes records off in portions: one statement with 5,000 locks would take the lock of the whole table until the opening is committed.
    /// </summary>
    private const string TakeOffSql = """
        SET NOCOUNT ON;
        SELECT j.p AS PeriodKey, j.i AS Id INTO #waiting FROM OPENJSON(@records) WITH (p int, i bigint) AS j;
        CREATE TABLE #portion (PeriodKey int NOT NULL, Id bigint NOT NULL);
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
        """;

    internal static object[] OpenedParameters(int projectId, IEnumerable<int> months, IEnumerable<(int TableDefId, int Before)> tableDefs, long? documentId, DateTime now) =>
    [
        new SqlParameter("@project", SqlDbType.Int) { Value = projectId },
        new SqlParameter("@months", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(months) },
        new SqlParameter("@defs", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(tableDefs.Select(t => new { t = t.TableDefId, b = t.Before })) },
        new SqlParameter("@open", SqlDbType.TinyInt) { Value = (byte)PeriodState.Open },
        new SqlParameter("@grace", SqlDbType.TinyInt) { Value = (byte)PeriodState.Grace },
        new SqlParameter("@document", SqlDbType.BigInt) { Value = documentId ?? (object)DBNull.Value },
        new SqlParameter("@now", SqlDbType.DateTime2) { Value = now },
    ];

    /// <summary>Queues the tables whose row windows wait for their source in the months that have been opened.</summary>
    /// <remarks>
    /// F417. The load skips a month that is closed, and the hourly job asks again only for some days after the end of a window
    /// (<c>RefetchWithinDays</c>). A month opened later kept its gaps for good, and the number of the former source after its mapping was changed. The
    /// records the load would leave alone for their age are taken off first: a job that starts at once has to find them gone. A repeated call finds these
    /// rows as rows without a record.
    /// </remarks>
    private async Task EnqueueWindowsOfOpenedAsync(int projectId, IReadOnlyCollection<int> periodKeys, long? documentId, CancellationToken ct)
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

        var tableDefs = mapped.Select(m => m.TableDefId).ToList();
        var maps = await active
            .Include(m => m.Sources)
            .Where(m => tableDefs.Contains(m.TableDefId))
            .ToDictionaryAsync(m => m.Id, ct)
            .ConfigureAwait(false);
        var timeZone = await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.TimeZoneId).SingleAsync(ct).ConfigureAwait(false);
        var zone = SiteTimeZone.Create(timeZone).ToTimeZoneInfo();

        var tables = new HashSet<(long TableInstanceId, int PeriodKey)>();
        var off = new List<(int PeriodKey, long Id)>();
        foreach (var month in periodKeys.Distinct().Order())
        {
            // One month at a time: EF holds the whole answer in memory, and a year of a large project is opened in one go.
            var rows = db.Database
                .SqlQueryRaw<OpenedRow>(OpenedSql, OpenedParameters(projectId, [month], mapped.Select(m => (m.TableDefId, m.Before)), documentId, Now))
                .AsAsyncEnumerable();
            await foreach (var row in rows.WithCancellation(ct).ConfigureAwait(false))
            {
                RowWindowMap? map = null;
                if (row.MapId is { } mapId && !maps.TryGetValue(mapId, out map))
                {
                    // Switched off between the two reads.
                    continue;
                }

                var opening = RowWindowFetch.WhenOpened(row.Record(), map, row.Selector, row.StartLocal, row.EndLocal, zone);
                if (opening != RowWindowOpening.Nothing || map is null)
                {
                    tables.Add((row.TableInstanceId, row.PeriodKey));
                }

                if (opening == RowWindowOpening.LoadWithoutRecord && row.RecordId is { } record)
                {
                    off.Add((row.PeriodKey, record));
                }
            }
        }

        if (off.Count > 0)
        {
            await db.Database
                .ExecuteSqlRawAsync(
                    TakeOffSql,
                    [new SqlParameter("@records", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(off.Select(r => new { p = r.PeriodKey, i = r.Id })) }],
                    ct)
                .ConfigureAwait(false);
        }

        if (tables.Count > 0)
        {
            await EnqueueWindowsAsync([.. tables.OrderBy(t => t.TableInstanceId).Select(t => new RowWindowFetchRequest(t.TableInstanceId, t.PeriodKey))], ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>A row of <see cref="OpenedSql"/>: the cells of the window and the current record; without a mapping - the table is of a former version.</summary>
    private sealed record OpenedRow(
        int PeriodKey, long TableInstanceId, int? MapId, DateTime? StartLocal, DateTime? EndLocal, string? Selector, string? RowKey, int? ColumnDefId,
        long? RecordId, int? RowWindowMapId, int? SourceEntityId, string? SourceField, DateTime? FromUtc, DateTime? ToUtc, byte? Summary, int? TargetUnitId,
        string? Status, string? ErrorCode, DateTime? RetrievedAt)
    {
        public RowWindowValue? Record()
        {
            if (RecordId is null)
            {
                return null;
            }

            var record = new RowWindowValue(
                PeriodKey, TableInstanceId, RowKey!, ColumnDefId!.Value, RowWindowMapId!.Value, SourceEntityId!.Value, SourceField!, FromUtc!.Value, ToUtc!.Value,
                (RowWindowSummaryKind)Summary!.Value, TargetUnitId!.Value, RetrievedAt!.Value);
            record.Record(Enum.Parse<RowWindowValueStatus>(Status!), RowWindowComputedBy.Local, null, null, null, null, 0, null, ErrorCode);
            return record;
        }
    }

    /// <summary>Queues the row windows whose value was refused by the state of a sheet.</summary>
    /// <remarks>
    /// The hourly job reads a refused window again only for some days after its end (<c>RefetchWithinDays</c>), and a month is often
    /// returned later. So the refusal stops being the current record: a window without one is read again whatever its age.
    /// F417: only in open months. The load skips a closed one, so its refusals stay for the day it is opened (<see cref="EnqueueWindowsOfOpenedAsync"/>).
    /// </remarks>
    private async Task EnqueueRefusedWindowsAsync(int projectId, long documentId, List<int> months, HashSet<long> instances, CancellationToken ct)
    {
        if (instances.Count == 0)
        {
            return;
        }

        var ids = instances.ToList();
        var open = db.OpenForDocument(Now).Where(x => x.DocumentId == documentId);
        var refused = db.RowWindowValues.Where(v => v.IsCurrent
                                                    && months.Contains(v.PeriodKey)
                                                    && ids.Contains(v.TableInstanceId)
                                                    && v.Status == RowWindowValueStatus.SourceError
                                                    && v.ErrorCode == ErrorCodes.AccessDenied
                                                    && (db.Periods.Any(p => p.ProjectId == projectId && p.PeriodKeyValue == v.PeriodKey
                                                                            && (p.State == PeriodState.Open || p.State == PeriodState.Grace))
                                                        || open.Any(x => x.PeriodKeyValue == v.PeriodKey)));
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
