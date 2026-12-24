namespace Ecr.Application.Ports;

/// <summary>Documents of a project whose recalculation could not be queued by a job of the project.</summary>
public interface IProjectRecalculationFailures
{
    /// <summary>The last failure that still matters: some documents it names have no later recalculation of their own.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The failure as of now; <c>null</c> - none, or every document has been queued since.</returns>
    public Task<ProjectRecalculationFailure?> LastAsync(int projectId, CancellationToken ct);
}

/// <summary>Documents of a project left without a recalculation.</summary>
/// <param name="FailedAt">When the last job that names them failed (UTC).</param>
/// <param name="Documents">How many documents have not been queued since, counted when it is read.</param>
/// <param name="ErrorCode">Code of the error; the text comes from the catalog.</param>
public sealed record ProjectRecalculationFailure(DateTime FailedAt, int Documents, string? ErrorCode);
