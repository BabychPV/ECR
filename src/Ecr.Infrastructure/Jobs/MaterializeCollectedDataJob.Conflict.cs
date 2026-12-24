// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.Conflict.cs
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Values of a source that met a row being changed at every attempt of the write.</summary>
public sealed partial class MaterializeCollectedDataJob
{
    /// <summary>How long the same job waits before it comes again after a conflict: the person who edits the row is done by then.</summary>
    public static readonly TimeSpan ConflictRetryDelay = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The rows were changed at every attempt: the values are not written. An ordinary collection queues only the months
    /// of its own window, so for an older month nothing else would bring them. The same job, one per target in the queue.
    /// </summary>
    private async Task ComeAgainAfterConflictAsync(MaterializeTask task, CancellationToken ct)
    {
        if (_conflicts && jobs is not null)
        {
            _ = await jobs
                .EnqueueCoalescedDelayedAsync<IMaterializeCollectedDataJob>(
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"conflict-e{task.SourceEntityId}-{(task.TableDefId is { } table ? $"t{table}-j{task.ProjectId}" : $"i{task.TableInstanceId}")}-p{task.PeriodKey}"),
                    task, ConflictRetryDelay, ct)
                .ConfigureAwait(false);
        }
    }
}
