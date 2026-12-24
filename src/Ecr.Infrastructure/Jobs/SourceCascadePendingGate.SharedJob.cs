using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>What the refusal says while a job of many documents has not queued this one yet: which job it is and how far.</summary>
public sealed partial class SourceCascadePendingGate
{
    /// <summary>More jobs ahead than this are not counted.</summary>
    private const int MostAhead = 1000;

    private (long DocumentId, int PeriodKey, string Target)? _sharedJob;

    /// <inheritdoc />
    /// <remarks>One command, only on a refusal: seeks for the job by its target (the start of the night: by its id) and for the jobs before it in its lane.</remarks>
    public async Task<SharedJobHold?> GetSharedJobAsync(long documentId, int periodKey, CancellationToken ct)
    {
        if (_sharedJob is not { } known || known.DocumentId != documentId || known.PeriodKey != periodKey)
        {
            return null;
        }

        var target = known.Target;
        var rows = await db.Database.SqlQuery<SharedJobRow>($"""
            SELECT TOP (1) CAST(job.[Percent] AS int) AS [Percent],
                   DATEDIFF(second, COALESCE(job.CreatedAt, job.StartedAt), SYSUTCDATETIME()) / 60 AS Minutes,
                   CASE WHEN job.[State] = 'Running' THEN 0
                        ELSE (SELECT COUNT(*) FROM (SELECT TOP ({MostAhead}) 1 AS One FROM itg.JobProgress AS earlier
                                                     WHERE earlier.Lane = job.Lane AND earlier.[State] = 'Queued'
                                                       AND earlier.AvailableAt < job.AvailableAt) AS counted) END AS Ahead
              FROM (SELECT q.[Percent], q.CreatedAt, q.StartedAt, q.[State], q.Lane, q.AvailableAt FROM itg.JobProgress AS q
                     WHERE q.[State] = 'Running' AND q.TargetKey = {target}
                    UNION ALL
                    SELECT q.[Percent], q.CreatedAt, q.StartedAt, q.[State], q.Lane, q.AvailableAt FROM itg.JobProgress AS q
                     WHERE q.[State] = 'Queued' AND q.TargetKey = {target}
                    UNION ALL
                    SELECT q.[Percent], q.StartedAt, q.StartedAt, q.[State], q.Lane, q.AvailableAt FROM itg.JobProgress AS q
                     WHERE q.JobId = {target} AND q.[State] IN ('Queued', 'Running')) AS job
             ORDER BY CASE WHEN job.[State] = 'Running' THEN 0 ELSE 1 END
            """).ToListAsync(ct).ConfigureAwait(false);
        return rows.Count == 0
            ? null
            : new SharedJobHold(
                target.StartsWith(RegistryImpactJobs.AnyTargetPrefix, StringComparison.Ordinal), Math.Clamp(rows[0].Percent, 0, 100), rows[0].Ahead,
                Math.Max(0, rows[0].Minutes));
    }

    /// <summary>Remembers the job when only jobs of many documents hold the month.</summary>
    private void RememberSharedJob(long documentId, int periodKey, List<GateRow> holding)
    {
        if (holding.TrueForAll(IsShared) && holding.Find(r => r.TargetKey is not null) is { TargetKey: { } target })
        {
            _sharedJob = (documentId, periodKey, target);
        }
    }

    private static bool IsShared(GateRow row)
        => row.Kind == "G"
           || (row is { Kind: "M", IntentId: null, TargetKey: { } target }
               && (target.StartsWith(ProjectMonthsJobs.ProjectPrefix, StringComparison.Ordinal)
                   || target.StartsWith(NightlyRecalculationStart.IdPrefix, StringComparison.Ordinal)));

    private sealed record SharedJobRow(int Percent, int Minutes, int Ahead);
}
