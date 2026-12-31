using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Queue in memory: a recalculation that was queued or running when its process ended is stored in <c>itg.RecalcOutbox</c> again. The
/// months wait from then on, and the dispatcher queues it.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ An intent is closed when its job is queued (<see cref="RecalcOutbox.DoneByCallerAsync"/>), and a queued job in memory is gone with the
/// process. Nothing held the month any more, and another submitted sheet that reads the changed one could be approved with the old number.
/// </para>
/// <para>
/// Call it BEFORE the rows of the lost jobs are closed: when the process ends in between, the next start still sees them. Doing it twice
/// stores nothing twice, because an intent that waits already is the same work.
/// </para>
/// <para>
/// Two sources, because neither knows everything. The intents closed since the first lost job was queued know the readers of the change
/// and whether it was an edit of a closed month. A job that another job queued has no intent: its document is recalculated, the month its
/// target names or else every month. More may be calculated than was lost; a change that saves pays nothing for it.
/// </para>
/// <para>A delayed job that has not started is not here: <see cref="QuartzDelayedJobRecovery"/> queues it itself.</para>
/// </remarks>
public sealed partial class LostRecalculations(
    EcrDbContext db, IRecalcOutbox outbox, IBackgroundJobScheduler scheduler, IClock clock, ILogger<LostRecalculations>? logger = null)
{
    /// <summary>How long a recalculation waits that was lost <see cref="RecalcOutbox.AlertAttempts"/> times: the service stays up meanwhile.</summary>
    public static readonly TimeSpan LostTooOftenWait = TimeSpan.FromDays(1);

    /// <summary>What the health check shows for a recalculation that was lost.</summary>
    public const string LostError = "The process ended before the recalculation did.";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    private static readonly string[] Recalculations =
    [
        typeof(IFormulaRecalculationJob).FullName!, typeof(IRecalculationJob).FullName!, typeof(IRegistryImpactRecalculationJob).FullName!,
    ];

    // One waiting intent per key (UX_RecalcOutbox_Dedup). Attempts stay, and each lost one makes the next wait longer:
    // a recalculation that ends its process each time must leave the service up long enough for a person to sign in.
    // From AlertAttempts on it is tried once in LostTooOftenWait. It is never given up: nothing but the calculation may free the month.
    private static readonly string WaitSql = "CASE "
        + string.Concat(Enumerable.Range(0, RecalcOutbox.AlertAttempts).Select(attempts => string.Create(
            CultureInfo.InvariantCulture, $"WHEN Attempts = {attempts} THEN {(attempts == 0 ? 0 : (int)RecalcOutbox.BackoffAfter(attempts).TotalSeconds)} ")))
        + string.Create(CultureInfo.InvariantCulture, $"ELSE {(int)LostTooOftenWait.TotalSeconds} END");

    private const string RetrySoonSql = """
        UPDATE itg.RecalcOutbox SET AvailableAt = @available
         WHERE DispatchedAt IS NULL AND ClaimedUntil IS NULL AND AvailableAt > @available AND LastError = @error;
        """;

    // @error is NULL when a person stops the service: that is no failure, so the attempt that queued the job is not counted either (the
    // submission would say «could not be started»). Otherwise the health check `recalcoutbox` shows it.
    private static readonly string ReopenSql = $"""
        WITH closed AS (
            SELECT o.Id, o.Kind, o.DedupKey, o.DispatchedAt, o.ClaimedUntil, o.AvailableAt, o.Attempts, o.LastError,
                   ROW_NUMBER() OVER (PARTITION BY o.Kind, o.DedupKey ORDER BY o.Id DESC) AS Newest
              FROM itg.RecalcOutbox AS o
             WHERE o.DispatchedAt >= @since)
        UPDATE closed SET DispatchedAt = NULL, ClaimedUntil = NULL, AvailableAt = CASE WHEN @error IS NULL THEN @available ELSE DATEADD(second, {WaitSql}, @available) END,
               LastError = CASE WHEN Attempts > 0 THEN @error END,
               Attempts = CASE WHEN @error IS NULL AND Attempts > 0 THEN Attempts - 1 ELSE Attempts END
        OUTPUT inserted.Id, inserted.Kind, inserted.Attempts
         WHERE Newest = 1
           AND NOT EXISTS (SELECT 1 FROM itg.RecalcOutbox AS w WITH (UPDLOCK, HOLDLOCK)
                            WHERE w.Kind = closed.Kind AND w.DedupKey = closed.DedupKey AND w.DispatchedAt IS NULL AND w.ClaimedUntil IS NULL);
        """;

    /// <summary>The types this class stores: formulas, a document, the readers of a register.</summary>
    internal static (string Formulas, string Document, string Registry) JobCodes => (Recalculations[0], Recalculations[1], Recalculations[2]);

    /// <summary>Whether a job of this type is stored for the next process.</summary>
    /// <param name="jobCode">Type name of the job.</param>
    internal static bool IsRecalculation(string? jobCode) => jobCode is not null && Recalculations.Contains(jobCode);

    /// <summary>Stores the recalculations among these jobs; with the queue in the database nothing: its jobs outlive a process.</summary>
    /// <param name="jobs">Jobs whose process has ended or is about to end.</param>
    /// <param name="ending">This process is ending: it leaves the work to the next one.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task StoreAsync(IQueryable<JobProgress> jobs, bool ending, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (scheduler.EnlistsInCallerTransaction)
        {
            return;
        }

        if (ending)
        {
            // Whoever restarts the service has removed the cause or wants to know: what was lost too often does not wait for its day.
            await db.Database.ExecuteSqlRawAsync(
                    RetrySoonSql,
                    [
                        new SqlParameter("@available", System.Data.SqlDbType.DateTime2) { Value = clock.UtcNow + RecalcOutbox.CallerGrace },
                        new SqlParameter("@error", System.Data.SqlDbType.NVarChar, RecalcOutboxItem.ErrorMaxLength) { Value = LostError },
                    ],
                    ct)
                .ConfigureAwait(false);
        }

        var lost = await jobs.AsNoTracking()
            .Where(j => j.Lane == null && Recalculations.Contains(j.JobCode) && !db.PendingDelayedJobs.Any(p => p.JobId == j.JobId))
            .Select(j => new { j.JobId, j.DocumentId, j.CreatedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (lost.Count == 0)
        {
            return;
        }

        if (lost.Min(j => j.CreatedAt) is { } since)
        {
            var now = clock.UtcNow;
            var reopened = await db.Database
                .SqlQueryRaw<Reopened>(
                    ReopenSql,

                    // datetime2, as the column: datetime rounds, and an intent of the same moment would be missed.
                    new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = since },
                    new SqlParameter("@available", System.Data.SqlDbType.DateTime2) { Value = ending ? now + RecalcOutbox.CallerGrace : now },
                    new SqlParameter("@error", System.Data.SqlDbType.NVarChar, RecalcOutboxItem.ErrorMaxLength) { Value = ending ? DBNull.Value : LostError })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var intent in reopened.Where(i => !ending && i.Attempts >= RecalcOutbox.AlertAttempts))
            {
                LogLostAgain(_logger, intent.Id, intent.Kind, intent.Attempts);
            }
        }

        var targets = await TargetsAsync([.. lost.Where(j => j.DocumentId is not null).Select(j => (j.DocumentId!.Value, j.JobId))], ct)
            .ConfigureAwait(false);
        if (ending)
        {
            await outbox.AddDocumentsForCallerAsync(targets, [], ct).ConfigureAwait(false);
        }
        else
        {
            await outbox.AddDocumentsAsync(targets, ct).ConfigureAwait(false);
        }
    }

    private async Task<List<(int ProjectId, CalculationTarget Target)>> TargetsAsync(
        List<(long DocumentId, string JobId)> jobs, CancellationToken ct)
    {
        long[] ids = [.. jobs.Select(j => j.DocumentId).Distinct()];
        var months = await (
                from document in db.Documents.AsNoTracking()
                where ids.Contains(document.Id)
                join period in db.Periods.AsNoTracking() on document.ProjectId equals period.ProjectId
                select new { document.Id, document.ProjectId, period.PeriodKeyValue })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var ofDocument = months.ToLookup(m => m.Id);
        return
        [
            .. (from job in jobs
                let named = MonthOf(job.JobId)
                from month in ofDocument[job.DocumentId]
                where named is null || named == month.PeriodKeyValue
                select (month.ProjectId, new CalculationTarget(month.Id, new PeriodKey(month.PeriodKeyValue)))).Distinct(),
        ];
    }

    private sealed record Reopened(long Id, string Kind, int Attempts);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "The recalculation of intent {IntentId} ({Kind}) was lost with its process again, {Attempts} attempts so far. The month stays held, and it is tried again in a day: find out why the process ends.")]
    private static partial void LogLostAgain(ILogger logger, long intentId, string kind, int attempts);

    /// <summary>The month a job is for (<c>doc5-p202603…</c>); <c>null</c> - the job is for more than one month.</summary>
    /// <param name="jobId">Type, target and a unique part.</param>
    internal static int? MonthOf(string jobId)
        => MonthInTarget().Match(jobId) is { Success: true } match ? int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture) : null;

    [GeneratedRegex(@"~doc\d+-p(\d{6})(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex MonthInTarget();
}
