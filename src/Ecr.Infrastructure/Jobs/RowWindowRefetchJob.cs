// src/Ecr.Infrastructure/Jobs/RowWindowRefetchJob.cs
using System.Data;
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Щогодинний повтор підтягування вікон рядків (HSE301 A1, §4.4): пізні дані PI та вікна, що на момент читання
/// ще тривали.
/// </summary>
/// <remarks>
/// ⚠ Сама нічого не читає з PI: знаходить екземпляри таблиць з чинними записами <c>NoData</c>/<c>Partial</c>/
/// <c>SourceError</c> у межах <c>RefetchWithinDays</c> прив'язки (від кінця вікна) і записами, де
/// <c>ToUtc &gt; RetrievedAt</c>, — і ставить на кожен <see cref="IRowWindowFetchJob"/> (злиття за екземпляром).
/// Що саме підтягувати, вирішує та задача тим самим правилом (<c>RowWindowFetch.NeedsFetch</c>).
/// </remarks>
public sealed partial class RowWindowRefetchJob(
    EcrDbContext db, IBackgroundJobScheduler jobs, IClock clock, IMonthColumnRouter? monthRouter = null,
    ILogger<RowWindowRefetchJob>? logger = null, IProjectWindowDefaults? windowDefaults = null) : IBackgroundJob
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "RowWindowRefetchJob: the look for cells of row windows a person emptied failed; {Tables} tables that wait for late data are queued, the next hourly run looks again")]
    private static partial void LogLookFailed(ILogger logger, Exception exception, int tables);

    /// <summary>Код задачі в розкладі.</summary>
    public static string Code => "row-window-refetch";

    /// <summary>Стеля екземплярів за прогін: решта — наступної години.</summary>
    public const int MaxInstances = 1_000;

    private const string Refused = $"v.Status = N'{nameof(RowWindowValueStatus.SourceError)}' AND v.ErrorCode = '{ErrorCodes.AccessDenied}'";

    /// <summary>Tables that wait for late data: a window without a full answer that is not too old, or one that went on when it was read.</summary>
    /// <remarks>
    /// F401: only months that are open in the project of the table. The load does nothing in the others (<see cref="RowWindowFetchJob"/>), and a window that
    /// was still running when its month was closed brought its table here every hour for ever and took a place of <see cref="MaxInstances"/>. Step by step
    /// and with the seek named, as in <see cref="EmptiedWindowCells"/>: the closed months are not read.
    /// <para>
    /// F417: a number refused by an approved sheet, its own or one that reads the cell, is not asked for here: the return of that sheet does it
    /// (<see cref="MaterializationScheduler"/>). One refused by the rule of a template is, nothing else tells that the month is open again.
    /// </para>
    /// </remarks>
    internal const string LateSql = $"""
        SET NOCOUNT ON;
        SELECT DISTINCT p.PeriodKey INTO #open FROM doc.Period AS p WHERE p.State IN (@open, @grace)
        UNION
        SELECT e.PeriodKey FROM doc.DocumentPeriodReopen AS e WHERE e.ClosedAt IS NULL AND e.OpenUntil > @now;
        SELECT DISTINCT v.PeriodKey, v.TableInstanceId, CASE WHEN {Refused} THEN v.RowKey END AS RowKey, CASE WHEN {Refused} THEN v.ColumnDefId END AS ColumnDefId
          INTO #late
          FROM #open AS o
         INNER LOOP JOIN ext.RowWindowValue AS v WITH (FORCESEEK (PK_RowWindowValue (PeriodKey))) ON v.PeriodKey = o.PeriodKey
          JOIN ext.RowWindowMap AS m ON m.Id = v.RowWindowMapId AND m.IsActive = 1
         WHERE v.IsCurrent = 1
           AND (v.ToUtc > v.RetrievedAt
                OR (v.Status IN (N'{nameof(RowWindowValueStatus.NoData)}', N'{nameof(RowWindowValueStatus.Partial)}', N'{nameof(RowWindowValueStatus.SourceError)}')
                    AND DATEADD(day, m.RefetchWithinDays, v.ToUtc) >= @now));
        SELECT DISTINCT TOP (@take) l.TableInstanceId, l.PeriodKey
          FROM #late AS l
          JOIN doc.TableInstance AS i ON i.PeriodKey = l.PeriodKey AND i.Id = l.TableInstanceId AND i.SheetCopyId IS NULL
          JOIN doc.Document AS d ON d.Id = i.DocumentId
          JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey = l.PeriodKey
                                   AND (p.State IN (@open, @grace)
                                        OR EXISTS (SELECT 1 FROM doc.DocumentPeriodReopen AS e WHERE e.DocumentId = d.Id AND e.PeriodKey = p.PeriodKey AND e.ClosedAt IS NULL AND e.OpenUntil > @now))
          JOIN doc.Project AS j ON j.Id = d.ProjectId
          JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS o ON o.Id = s.TemplateVersionId
          LEFT JOIN cfg.ColumnDef AS c ON c.Id = l.ColumnDefId AND c.IsMonthColumn = 1 AND j.PeriodKind = @monthly
                                      AND ((o.Layout = @yearLayout AND t.LayoutKind IN (@monthsInColumns, @perPeriod)) -- as in EmptiedWindowCells
                                           OR (@allYearTables = 1 AND t.LayoutKind = @monthsInColumns))
         WHERE l.RowKey IS NULL
            OR (NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                             WHERE a.DocumentId = i.DocumentId AND a.SheetDefId = t.SheetDefId AND a.SheetCopyId IS NULL AND a.Status = @approved
                               AND a.PeriodKey = CASE WHEN c.Id IS NULL THEN l.PeriodKey ELSE l.PeriodKey / 100 * 100 + c.MonthNumber END)
                AND NOT EXISTS (SELECT 1 FROM ext.WaitingCellValue AS w
                                 WHERE w.PeriodKey = l.PeriodKey AND w.TableInstanceId = l.TableInstanceId AND w.RowKey = l.RowKey
                                   AND w.ColumnDefId = l.ColumnDefId AND w.Reason = @approvedMonth))
         ORDER BY l.TableInstanceId;
        """;

    internal static object[] LateParameters(DateTime now, bool allYearTables = false) =>
    [
        new SqlParameter("@open", SqlDbType.TinyInt) { Value = (byte)PeriodState.Open },
        new SqlParameter("@grace", SqlDbType.TinyInt) { Value = (byte)PeriodState.Grace },
        new SqlParameter("@now", SqlDbType.DateTime2) { Value = now },
        new SqlParameter("@take", SqlDbType.Int) { Value = MaxInstances },
        new SqlParameter("@approved", SqlDbType.TinyInt) { Value = (byte)DocumentStatus.Approved },
        new SqlParameter("@approvedMonth", SqlDbType.TinyInt) { Value = (byte)WaitingValueReason.ApprovedMonth },
        new SqlParameter("@allYearTables", SqlDbType.Bit) { Value = allYearTables },
        new SqlParameter("@yearLayout", SqlDbType.TinyInt) { Value = (byte)TemplateLayout.YearWithMonthColumns },
        new SqlParameter("@monthsInColumns", SqlDbType.TinyInt) { Value = (byte)TableLayoutKind.MonthsInColumns },
        new SqlParameter("@perPeriod", SqlDbType.TinyInt) { Value = (byte)TableLayoutKind.PerPeriodInstance },
        new SqlParameter("@monthly", SqlDbType.TinyInt) { Value = (byte)PeriodKind.Monthly },
    ];

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var late = await db.Database
            .SqlQueryRaw<EmptiedWindowCells.Table>(LateSql, LateParameters(clock.UtcNow, monthRouter?.AllVersions == true))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // They go into the queue first: the look below may fail, and they would wait another hour.
        await EnqueueAsync(late, ct).ConfigureAwait(false);

        // F145: a person emptied a cell whose window was read to its end; nothing else would bring its table here.
        var emptied = await EmptiedAsync(late.Count, ct).ConfigureAwait(false);
        var others = emptied.Except(late).ToList();
        await EnqueueAsync(others, ct).ConfigureAwait(false);

        await progress
            .ReportKeyAsync(
                100,
                "jobs.rowWindowRefetchDone",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["instances"] = (late.Count + others.Count).ToString(CultureInfo.InvariantCulture),
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <remarks>
    /// A rule leaves the job, not the fault itself: the worker would repeat the whole run three times within minutes and start the loads of the
    /// late tables anew. The run is still a failed one, and the next hourly one looks again.
    /// </remarks>
    private async Task<List<EmptiedWindowCells.Table>> EmptiedAsync(int queued, CancellationToken ct)
    {
        try
        {
            return await EmptiedWindowCells
                .TablesAsync(db, monthRouter?.AllVersions == true, MaxInstances, clock.UtcNow, windowDefaults, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogLookFailed(_logger, ex, queued);
            throw new BusinessRuleException(
                ErrorCodes.JobStateConflict,
                "The look for emptied cells of row windows did not finish.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = IsCommandTimeout(ex) ? "err.ECR-JOB-0409.emptiedLookTimedOut" : "err.ECR-JOB-0409.emptiedLookFailed",
                    ["tables"] = queued.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    /// <summary>The time limit of the command; EF wraps the error of the server.</summary>
    private static bool IsCommandTimeout(Exception ex)
    {
        const int timeout = -2;
        return (ex as SqlException ?? ex.InnerException as SqlException)?.Number == timeout;
    }

    private async Task EnqueueAsync(IReadOnlyList<EmptiedWindowCells.Table> tables, CancellationToken ct)
    {
        foreach (var table in tables)
        {
            await jobs
                .EnqueueCoalescedAsync<IRowWindowFetchJob>(
                    RowWindowFetchTarget.Of(table.TableInstanceId),
                    new RowWindowFetchRequest(table.TableInstanceId, table.PeriodKey),
                    ct,
                    createdByUserId: null)
                .ConfigureAwait(false);
        }
    }
}
