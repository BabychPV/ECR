// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.Conflict.cs
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Values of a source that met a row being changed at every attempt of the write.</summary>
public sealed partial class MaterializeCollectedDataJob
{
    // Table instances of ONE run with a row that was changed at every attempt.
    private readonly HashSet<long> _busy = [];

    /// <inheritdoc />
    public async Task<bool> WriteAsync(object payload, IJobProgress progress, CancellationToken ct)
    {
        _busy.Clear();
        _refused.Clear();
        await ExecuteAsync(payload, progress, ct).ConfigureAwait(false);
        return payload is MaterializeTask task && _busy.Contains(task.TableInstanceId);
    }

    /// <summary>
    /// How long the same job waits before it comes again after a conflict. An edit of a row is over in milliseconds; a row that is still busy
    /// after half a minute is asked for rarely.
    /// </summary>
    /// <param name="repeat">Which repeat has met the conflict; 0 - the first job.</param>
    public static TimeSpan ConflictRetryDelay(int repeat)
        => TimeSpan.FromSeconds(repeat switch { 0 => 5, 1 => 30, _ => 300 });

    /// <summary>Target of the repeat of the task.</summary>
    /// <param name="task">Task.</param>
    public static string ConflictTarget(MaterializeTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"conflict-e{task.SourceEntityId}-{(task.TableDefId is { } table ? $"t{table}-j{task.ProjectId}" : $"i{task.TableInstanceId}")}-p{task.PeriodKey}");
    }

    /// <summary>
    /// The rows were changed at every attempt: the values are not written. An ordinary collection queues only the months of its own window, so
    /// for an older month nothing else would bring them. The same job, one per target in the queue.
    /// </summary>
    private async Task ComeAgainAfterConflictAsync(MaterializeTask task, CancellationToken ct)
    {
        if (_conflicts && jobs is not null)
        {
            _ = await jobs
                .EnqueueCoalescedDelayedAsync<IMaterializeCollectedDataJob>(
                    ConflictTarget(task), task with { Repeat = task.Repeat + 1 }, ConflictRetryDelay(task.Repeat), ct)
                .ConfigureAwait(false);
        }
    }
}
