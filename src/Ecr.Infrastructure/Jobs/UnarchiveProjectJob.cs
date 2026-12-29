using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Opens an archived project whose typed numbers have still to be marked: the work of <see cref="UnarchiveProjectHandler"/> outside of the request.
/// </summary>
/// <remarks>
/// It works in the name of the person who pressed (<see cref="UnarchiveProjectTask.Actor"/>); without a name it is refused as an anonymous request is.
/// The progress goes through a scope of its own: in the transaction of the return nobody would see it before the end.
/// </remarks>
/// <param name="handler">The return itself.</param>
/// <param name="actorScope">Whose rights are asked and who is written in the journal.</param>
/// <param name="scopes">For the progress.</param>
/// <param name="clock">For the progress.</param>
public sealed class UnarchiveProjectJob(
    UnarchiveProjectHandler handler, JobActorScope actorScope, IServiceScopeFactory scopes, IClock clock) : IUnarchiveProjectJob
{
    /// <summary>Result: the project is open.</summary>
    public const string DoneMessage = "projects.unarchive.done";

    /// <summary>Result: the year has gone to the archive while the job waited, so it comes back at night.</summary>
    public const string AtNightMessage = "projects.unarchive.scheduled";

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var task = UnarchiveProjectTask.Parse(payload);
        using var actor = task.Actor is { } author ? actorScope.Enter(author) : null;
        var reporter = new MigrateDocumentVersionJob.ThrottledReporter(progress, scopes, clock);
        var (code, atNight) = await handler
            .RunQueuedAsync(
                task.ProjectId, new UnarchiveProjectRequest(task.Reason, task.WindowOffsetDays), (progress as IJobIdentity)?.JobId, reporter.ReportAsync, ct)
            .ConfigureAwait(false);

        // The project is open and committed: a stop that comes now must not turn it into a failure.
        await progress.ReportKeyAsync(
                100, atNight ? AtNightMessage : DoneMessage,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["code"] = code }, CancellationToken.None)
            .ConfigureAwait(false);
    }
}
