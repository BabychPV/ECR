using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Application.Integration;

/// <summary>How many jobs the job list has under its filters: the list itself comes in pages.</summary>
/// <remarks>
/// The access rule and the filter are those of the list (<see cref="ListJobsHandler.AuthorizedFilterAsync"/>): without
/// <c>mine</c> the caller needs <c>System.ViewHealth</c>, and the refusal is <c>403</c>, not a zero; with <c>mine</c> only
/// the caller's own jobs are counted. No parameter names another owner.
/// </remarks>
public sealed class CountJobsHandler(
    IJobProgressStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Counts the jobs.</summary>
    /// <param name="state">State from <see cref="ListJobsHandler.KnownStates"/>; <c>null</c> - any.</param>
    /// <param name="code">Job code (type); <c>null</c> - any.</param>
    /// <param name="mine">Only the caller's own jobs; does not need <c>System.ViewHealth</c>.</param>
    /// <param name="hideRoutine">Without successful formula recalculations.</param>
    /// <param name="scope">Project, parent of a fan-out, no children, kind.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="AccessDeniedException">Anonymous, or other people's jobs without the right.</exception>
    /// <exception cref="BusinessRuleException">Unknown state or kind.</exception>
    public async Task<JobListCount> HandleAsync(
        string? state, string? code, bool mine, bool hideRoutine, JobListScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var (_, filter) = await ListJobsHandler
            .AuthorizedFilterAsync(access, currentUser, state, code, mine, hideRoutine, scope, ct)
            .ConfigureAwait(false);

        return new JobListCount(await store.CountAsync(filter, ct).ConfigureAwait(false));
    }
}
