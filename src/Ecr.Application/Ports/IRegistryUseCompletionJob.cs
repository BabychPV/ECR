// src/Ecr.Application/Ports/IRegistryUseCompletionJob.cs
using System.Globalization;

namespace Ecr.Application.Ports;

/// <summary>
/// fx-registry-use-complete: records which registries published versions read. It recalculates nothing and queues nothing. Two occasions:
/// the start of the application, while versions published before this rule are left (no payload), and tables that get methodologies
/// (<see cref="RegistryUseTask"/>).
/// </summary>
public interface IRegistryUseCompletionJob : IBackgroundJob
{
    /// <summary>One target: several starts give one job.</summary>
    public const string Target = "registry-uses";
}

/// <summary>
/// Reads the published methodologies bound to the tables of a template version again: through an argument a methodology reaches the registry
/// of a lookup column of the table, so a new table may bring a registry the methodology was not known to read.
/// </summary>
/// <param name="TemplateVersionId">Published template version.</param>
public sealed record RegistryUseTask(int TemplateVersionId)
{
    /// <summary>
    /// Queues the reading. ⛔ Bindings take effect in two ways only: a version is published with them, or one of a published version is saved.
    /// Both call this; whoever writes bindings into a draft need not (guard <c>CalculationBindingWritersGuardTests</c>).
    /// </summary>
    /// <param name="jobs">Queue.</param>
    /// <param name="templateVersionId">Version.</param>
    /// <param name="inTransaction">Called inside the transaction of the change; the queue takes only one of the two calls.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task QueueAsync(IBackgroundJobScheduler jobs, int templateVersionId, bool inTransaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (jobs.EnlistsInCallerTransaction == inTransaction)
        {
            await jobs.EnqueueCoalescedAsync<IRegistryUseCompletionJob>(
                    $"{IRegistryUseCompletionJob.Target}-tv{templateVersionId.ToString(CultureInfo.InvariantCulture)}",
                    new RegistryUseTask(templateVersionId), ct)
                .ConfigureAwait(false);
        }
    }
}
