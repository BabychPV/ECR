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
public sealed partial class LostRecalculations(EcrDbContext db, IRecalcOutbox outbox, IBackgroundJobScheduler scheduler, IClock clock)
{
    private static readonly string[] Recalculations =
    [
        typeof(IFormulaRecalculationJob).FullName!, typeof(IRecalculationJob).FullName!, typeof(IRegistryImpactRecalculationJob).FullName!,
    ];

    // One waiting intent per key (UX_RecalcOutbox_Dedup). Attempts stay: a recalculation that ends its process each time is seen.
    private const string ReopenSql = """
        WITH closed AS (
            SELECT o.Kind, o.DedupKey, o.DispatchedAt, o.ClaimedUntil, o.AvailableAt,
                   ROW_NUMBER() OVER (PARTITION BY o.Kind, o.DedupKey ORDER BY o.Id DESC) AS Newest
              FROM itg.RecalcOutbox AS o
             WHERE o.DispatchedAt >= @since)
        UPDATE closed SET DispatchedAt = NULL, ClaimedUntil = NULL, AvailableAt = @available
         WHERE Newest = 1
           AND NOT EXISTS (SELECT 1 FROM itg.RecalcOutbox AS w WITH (UPDLOCK, HOLDLOCK)
                            WHERE w.Kind = closed.Kind AND w.DedupKey = closed.DedupKey AND w.DispatchedAt IS NULL AND w.ClaimedUntil IS NULL);
        """;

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
            await db.Database
                .ExecuteSqlRawAsync(
                    ReopenSql,
                    [
                        // datetime2, as the column: datetime rounds, and an intent of the same moment would be missed.
                        new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = since },
                        new SqlParameter("@available", ending ? now + RecalcOutbox.CallerGrace : now),
                    ],
                    ct)
                .ConfigureAwait(false);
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

    /// <summary>The month a job is for (<c>doc5-p202603…</c>); <c>null</c> - the job is for more than one month.</summary>
    /// <param name="jobId">Type, target and a unique part.</param>
    internal static int? MonthOf(string jobId)
        => MonthInTarget().Match(jobId) is { Success: true } match ? int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture) : null;

    [GeneratedRegex(@"~doc\d+-p(\d{6})(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex MonthInTarget();
}
