namespace Ecr.Application.Ports;

/// <summary>What "Get the newest values of the source" needs to know about a document and a month.</summary>
public interface ISourceRefreshStore
{
    /// <summary>Whether any active source feeds a table of the document, and when the last values of these sources came.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<SourceFeedFacts> FeedsAsync(long documentId, int periodKey, CancellationToken ct);

    /// <summary>The refresh that waits or runs; <c>null</c> - none.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="wholeYear">Of any month of the same year: approval waits for each of them (<see cref="ISourceCascadePendingGate"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<SourceRefreshLive?> FindLiveAsync(long documentId, int periodKey, bool wholeYear, CancellationToken ct);

    /// <summary>
    /// The refresh of any month of the year that waits or runs, and the last one that failed after the given moment (<c>null</c> - none, or
    /// a later one succeeded). One command for both: every opened document asks.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="failureOfYear">The failure of any month of the same year: the yearly layout shows them on one screen.</param>
    /// <param name="sinceUtc">Older failures are not asked about.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<(SourceRefreshLive? Live, SourceRefreshFailure? Failure)> FindLiveAndLastFailureAsync(
        long documentId, int periodKey, bool failureOfYear, DateTime sinceUtc, CancellationToken ct);
}

/// <summary>Sources of a month.</summary>
/// <param name="HasSources">Some source feeds the month.</param>
/// <param name="LastValuesAt">When a reading of these sources last ended well (UTC); <c>null</c> - never, or a source of another kind.</param>
public sealed record SourceFeedFacts(bool HasSources, DateTime? LastValuesAt);

/// <summary>Where a refresh is.</summary>
public enum SourceRefreshStep
{
    /// <summary>In the queue.</summary>
    Waiting = 0,

    /// <summary>The sources are being read.</summary>
    Reading = 1,

    /// <summary>The values are being written into the document.</summary>
    Writing = 2,
}

/// <summary>A refresh that waits or runs.</summary>
/// <param name="JobId">Job.</param>
/// <param name="Percent">How far it is.</param>
/// <param name="Step">What it is doing.</param>
/// <param name="Sources">Names of the sources it waits for; <c>null</c> - unknown.</param>
public sealed record SourceRefreshLive(string JobId, int Percent, SourceRefreshStep Step, string? Sources);

/// <summary>A refresh that did not bring the newest values.</summary>
/// <param name="JobId">Job.</param>
/// <param name="FailedAt">When (UTC).</param>
/// <param name="Sources">Names of the sources that did not answer; <c>null</c> - unknown.</param>
public sealed record SourceRefreshFailure(string JobId, DateTime FailedAt, string? Sources);
