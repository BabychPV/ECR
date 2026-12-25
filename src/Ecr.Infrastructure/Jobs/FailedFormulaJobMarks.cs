// src/Ecr.Infrastructure/Jobs/FailedFormulaJobMarks.cs
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-common-column-freshness: a job of formulas ended without its result (its last attempt failed, it was cancelled before or while it ran,
/// its worker died too often). The months that read what it had to work out are marked from its payload: the job itself may never have run.
/// </summary>
/// <remarks>
/// <para>
/// Not at a failed attempt that is repeated, nor when a worker of the queue in the database stops: the job runs again and writes its numbers.
/// </para>
/// <para>
/// ⛔ Doesn't throw, except when it is cancelled itself: the job is over, and a mark that cannot be written must not hide why. Nobody repeats
/// it later, so it tries <see cref="Attempts"/> times and then says so in the log.
/// </para>
/// </remarks>
/// <param name="db">Context: the row of the job, the document of the edit.</param>
/// <param name="marks">Writes the marks.</param>
/// <param name="logger">Log.</param>
public sealed partial class FailedFormulaJobMarks(
    EcrDbContext db, ReaderMonthMarks marks, ILogger<FailedFormulaJobMarks>? logger = null)
{
    /// <summary>How often a mark is tried.</summary>
    public const int Attempts = 3;

    private static readonly string JobCode = typeof(IFormulaRecalculationJob).FullName!;

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>The job works out the formulas of an edit.</summary>
    /// <param name="jobCode">Code of the job.</param>
    public static bool IsCandidate(string? jobCode) => string.Equals(jobCode, JobCode, StringComparison.Ordinal);

    /// <summary>Marks for those of the jobs that are jobs of formulas and are over without a result, by their rows in the queue.</summary>
    /// <param name="jobIds">Jobs that have just ended.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task OnEndedAsync(IReadOnlyCollection<string> jobIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        var ids = jobIds.Distinct(StringComparer.Ordinal).ToList();
        return ids.Count == 0 ? Task.CompletedTask : TryAsync(string.Join(", ", ids), MarkAsync, ct);

        async Task MarkAsync()
        {
            var payloads = await db.JobProgresses
                .AsNoTracking()
                .Where(p => ids.Contains(p.JobId) && p.JobCode == JobCode && (p.State == "Failed" || p.State == "Cancelled"))
                .OrderBy(p => p.JobId)
                .Select(p => p.Payload)
                .Take(ids.Count)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var payload in payloads)
            {
                await MarkPayloadAsync(payload, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Marks for the jobs of formulas that the queue is about to close because their workers are gone (<c>DbJobQueue.ExpireEndedAsync</c>, the
    /// same condition): marked first, so that a process that dies in between loses nothing.
    /// </summary>
    /// <param name="maxReclaims">How often a job may be taken over.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The jobs; one that expires a moment later is not among them and is marked after it is closed (<see cref="OnEndedAsync"/>).</returns>
    public async Task<IReadOnlyList<string>> OnExpiringAsync(int maxReclaims, CancellationToken ct)
    {
        var expiring = await db.Database
            .SqlQuery<ExpiringJob>(
                $"""
                SELECT JobId, Payload
                  FROM itg.JobProgress
                 WHERE Lane IS NOT NULL AND [State] = 'Running' AND LeaseUntil < CAST(SYSUTCDATETIME() AS datetime2(3)) AND JobCode = {JobCode}
                   AND (CancelRequestedAt IS NOT NULL OR ISNULL(ReclaimCount, 0) >= {maxReclaims})
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var job in expiring)
        {
            await OnNotDoneAsync(job.JobId, job.Payload, ct).ConfigureAwait(false);
        }

        return [.. expiring.Select(j => j.JobId)];
    }

    private sealed record ExpiringJob(string JobId, string? Payload);

    /// <summary>Marks for a job of formulas that ends without a result; its payload is known only to the caller (the queue in memory).</summary>
    /// <param name="jobId">Job, for the log.</param>
    /// <param name="payload">Its payload.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task OnNotDoneAsync(string jobId, string? payload, CancellationToken ct)
        => TryAsync(jobId, () => MarkPayloadAsync(payload, ct), ct);

    private async Task MarkPayloadAsync(string? payload, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return;
        }

        var request = FormulaRecalculationJob.Parse(payload);
        var edited = new HashSet<(int, int)>();
        var sources = new HashSet<(int, CrossPeriodSource)>();
        foreach (var cell in request.Cells.Where(c => c.AdminClosed != true && c.HumanEdit != true))
        {
            var month = cell.PeriodKey ?? request.PeriodKey;
            if (cell.TableDefId is null)
            {
                edited.Add((month, cell.ColumnDefId));
            }
            else if (cell is { SourcePeriod: { } sourcePeriod, TableDefId: { } table })
            {
                // Of an edit or of a recalculation: the month keeps the number of before either way, and only this mark says so.
                sources.Add((month, new CrossPeriodSource(sourcePeriod, table, cell.ColumnDefId, cell.OwnerInput == true)));
            }
        }

        if (edited.Count == 0 && sources.Count == 0)
        {
            return;
        }

        var documentId = request.DocumentId != 0
            ? request.DocumentId
            : await db.TableInstances
                .AsNoTracking()
                .Where(i => i.Id == request.TableInstanceId && i.PeriodKeyValue == request.PeriodKey)
                .Select(i => i.DocumentId)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        await marks.OnEditFailedAsync(documentId, edited, sources, ct).ConfigureAwait(false);
    }

    private async Task TryAsync(string jobs, Func<Task> mark, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await mark().ConfigureAwait(false);
                return;
            }
#pragma warning disable CA1031 // The job is over; what is left to do is to try again and to say that it failed.
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                if (attempt == Attempts)
                {
                    LogNotMarked(_logger, jobs, ex);
                    return;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), ct).ConfigureAwait(false);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Jobs of formulas {JobIds} ended without a result, and the months that read the edit could not be marked: their results "
            + "look valid and are not.")]
    private static partial void LogNotMarked(ILogger logger, string jobIds, Exception exception);
}
