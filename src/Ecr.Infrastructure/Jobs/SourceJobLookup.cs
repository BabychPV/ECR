using System.Text.Json;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Finds the job that reads a source, by seeks only: the refreshes of an installation look many times a second.</summary>
/// <remarks>
/// The hints are not for speed alone: should the filter of an index no longer match, the server refuses the query instead of quietly reading
/// all jobs.
/// </remarks>
/// <param name="db">Context.</param>
/// <param name="inDatabase">The queue is in the database and keeps the target; the one in memory has it at the start of the job id.</param>
internal sealed class SourceJobLookup(EcrDbContext db, bool inDatabase)
{
    /// <summary>The queue is in the database.</summary>
    public bool InDatabase => inDatabase;

    /// <summary>A job of a source.</summary>
    /// <param name="JobId">Job.</param>
    /// <param name="State">State.</param>
    /// <param name="StartedAt">When its current state of being worked on began.</param>
    /// <param name="Payload">What it was asked for; the queue in memory keeps it while the job lives, and of an ended one only what matters.</param>
    internal sealed record Seen(string JobId, string State, DateTime StartedAt, string? Payload)
    {
        /// <summary>Whether it waits or runs.</summary>
        public bool IsLive => State is "Queued" or "Running";
    }

    /// <summary>The live job of the target, a running one first; without it the newest known one that has ended.</summary>
    /// <param name="targetKey">Target as the queue stores it.</param>
    /// <param name="knownJobId">The job this refresh waits for since an earlier look.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="others">Whether a live job is of no interest: it does the work of somebody else. Never asked about the known job.</param>
    public async Task<Seen?> FindAsync(string targetKey, string? knownJobId, CancellationToken ct, Func<Seen, bool>? others = null)
    {
        var known = knownJobId ?? string.Empty;
        var query = inDatabase
            ? db.Database.SqlQuery<Seen>($"""
                /* ecr:source-job-lookup */
                SELECT r.JobId, r.[State], r.StartedAt, r.Payload
                  FROM itg.JobProgress AS r WITH (INDEX(UX_JobProgress_Target_Running), FORCESEEK)
                 WHERE r.TargetKey = {targetKey} AND r.TargetKey IS NOT NULL AND r.[State] = 'Running'
                UNION ALL
                SELECT q.JobId, q.[State], q.StartedAt, q.Payload
                  FROM itg.JobProgress AS q WITH (INDEX(UX_JobProgress_Target_Queued), FORCESEEK)
                 WHERE q.TargetKey = {targetKey} AND q.TargetKey IS NOT NULL AND q.[State] = 'Queued'
                UNION ALL
                SELECT k.JobId, k.[State], k.StartedAt, k.Payload
                  FROM itg.JobProgress AS k WITH (INDEX(PK_JobProgress), FORCESEEK)
                 WHERE k.JobId = {known}
                """)
            // The id is the target, "~" and a guid of hexadecimal digits.
            : db.Database.SqlQuery<Seen>($"""
                /* ecr:source-job-lookup */
                SELECT m.JobId, m.[State], m.StartedAt, m.Payload
                  FROM itg.JobProgress AS m WITH (INDEX(PK_JobProgress), FORCESEEK)
                 WHERE m.JobId >= {targetKey + "~"} AND m.JobId < {targetKey + "~g"}
                """);
        var jobs = await query.ToListAsync(ct).ConfigureAwait(false);
        return jobs
            .Select(Known)
            .Where(j => others is null || !j.IsLive || j.JobId == knownJobId || !others(j))
            .OrderBy(j => j.State == "Running" ? 0 : j.State == "Queued" ? 1 : 2)
            .ThenByDescending(j => j.StartedAt)
            .FirstOrDefault();
    }

    /// <summary>
    /// Of these targets, those with a job that works now or is to begin: in one command, however many targets there are. A job that is put off to
    /// a later moment is not one of them. The queue in memory begins at once and does not tell what it has put off: there only what runs counts.
    /// </summary>
    /// <param name="targetKeys">Targets as the queue stores them.</param>
    /// <param name="oldest">A job that has worked, or could have begun, since before this moment is not one of them either.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<List<string>> BusyTargetsAsync(IReadOnlyCollection<string> targetKeys, DateTime oldest, CancellationToken ct)
    {
        var keys = JsonSerializer.Serialize(targetKeys);
        var query = inDatabase
            ? db.Database.SqlQuery<string>($"""
                /* ecr:source-busy-targets */
                SELECT j.TargetKey AS [Value]
                  FROM OPENJSON({keys}) WITH (TargetKey nvarchar(200) '$') AS k
                 CROSS APPLY (SELECT r.TargetKey
                                FROM itg.JobProgress AS r WITH (INDEX(UX_JobProgress_Target_Running), FORCESEEK)
                               WHERE r.TargetKey = k.TargetKey AND r.TargetKey IS NOT NULL AND r.[State] = 'Running' AND r.StartedAt >= {oldest}
                              UNION ALL
                              SELECT q.TargetKey
                                FROM itg.JobProgress AS q WITH (INDEX(UX_JobProgress_Target_Queued), FORCESEEK)
                               WHERE q.TargetKey = k.TargetKey AND q.TargetKey IS NOT NULL AND q.[State] = 'Queued'
                                 AND q.AvailableAt <= SYSUTCDATETIME() AND q.AvailableAt >= {oldest}) AS j
                """)
            : db.Database.SqlQuery<string>($"""
                /* ecr:source-busy-targets */
                SELECT k.TargetKey AS [Value]
                  FROM OPENJSON({keys}) WITH (TargetKey nvarchar(200) '$') AS k
                 CROSS APPLY (SELECT TOP (1) m.JobId
                                FROM itg.JobProgress AS m WITH (INDEX(PK_JobProgress), FORCESEEK)
                               WHERE m.JobId >= k.TargetKey + N'~' AND m.JobId < k.TargetKey + N'~g'
                                 AND m.[State] = 'Running' AND m.StartedAt >= {oldest}) AS j
                """);
        return [.. (await query.ToListAsync(ct).ConfigureAwait(false)).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>A job by its id.</summary>
    /// <param name="jobId">Job.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<Seen?> ByIdAsync(string jobId, CancellationToken ct)
    {
        var jobs = await db.Database.SqlQuery<Seen>($"""
                /* ecr:source-job-by-id */
                SELECT k.JobId, k.[State], k.StartedAt, k.Payload
                  FROM itg.JobProgress AS k WITH (INDEX(PK_JobProgress), FORCESEEK)
                 WHERE k.JobId = {jobId}
                """)
            .ToListAsync(ct).ConfigureAwait(false);
        return jobs.Select(Known).FirstOrDefault();
    }

    private static Seen Known(Seen job) => job with
    {
        StartedAt = DateTime.SpecifyKind(job.StartedAt, DateTimeKind.Utc),
        Payload = job.Payload ?? QuartzPayloadMerges.BodyOf(job.JobId),
    };

    /// <summary>
    /// A run of the events of a source writes to its own job what it has left to a repeat, or that nothing is left. The message of a job is too
    /// short for it. The queue in memory keeps nothing else of an ended job, so it gets the request too.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="jobId">The job of the run.</param>
    /// <param name="request">What the run was asked for.</param>
    /// <param name="left">The repeat.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task LeaveAsync(
        EcrDbContext db, string jobId, Application.Ports.SourceEventSyncRequest request, Application.Ports.SourceEventRepeat? left, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(request with { Left = null }, Json);
        var rest = left is null ? null : JsonSerializer.Serialize(left, Json);
        await db.Database.ExecuteSqlAsync(
                $"UPDATE itg.JobProgress SET Payload = JSON_MODIFY(ISNULL(Payload, {body}), '$.left', JSON_QUERY({rest})) WHERE JobId = {jobId}", ct)
            .ConfigureAwait(false);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>How many refreshes wait in the whole installation; the queue in memory is of one small installation and is not counted.</summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<int> WaitingRefreshesAsync(CancellationToken ct)
    {
        if (!inDatabase)
        {
            return 0;
        }

        // All targets of a refresh start with "doc" (SourceRefreshTarget.Of). A range, not LIKE with a parameter: with the hint some servers
        // find no plan for the latter.
        var first = DbBackgroundJobScheduler.TargetKeyOf<Application.Ports.ISourceRefreshJob>("doc");
        var end = DbBackgroundJobScheduler.TargetKeyOf<Application.Ports.ISourceRefreshJob>("dod");
        var counts = await db.Database.SqlQuery<int>($"""
                /* ecr:source-refresh-waiting */
                SELECT COUNT(*) AS [Value]
                  FROM itg.JobProgress AS q WITH (INDEX(UX_JobProgress_Target_Queued), FORCESEEK)
                 WHERE q.TargetKey >= {first} AND q.TargetKey < {end} AND q.TargetKey IS NOT NULL AND q.[State] = 'Queued'
                """)
            .ToListAsync(ct).ConfigureAwait(false);
        return counts[0];
    }
}
