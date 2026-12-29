// src/Ecr.Infrastructure/Jobs/RowWindowRefetchJob.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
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

    private static readonly RowWindowValueStatus[] RetryStatuses =
    [
        RowWindowValueStatus.NoData,
        RowWindowValueStatus.Partial,
        RowWindowValueStatus.SourceError,
    ];

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var now = clock.UtcNow;

        var instances = await (
                from v in db.RowWindowValues.AsNoTracking()
                join m in db.RowWindowMaps.AsNoTracking() on v.RowWindowMapId equals m.Id
                where v.IsCurrent && m.IsActive
                      && ((RetryStatuses.Contains(v.Status) && v.ToUtc.AddDays(m.RefetchWithinDays) >= now)
                          || v.ToUtc > v.RetrievedAt)
                select new { v.TableInstanceId, v.PeriodKey })
            .Distinct()
            .OrderBy(i => i.TableInstanceId)
            .Take(MaxInstances)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // They go into the queue first: the look below may fail, and they would wait another hour.
        var late = instances.ConvertAll(i => new EmptiedWindowCells.Table(i.TableInstanceId, i.PeriodKey));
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
