using Ecr.Application.Common;

namespace Ecr.Application.Ports;

/// <summary>Collection run log (<c>itg.CollectionRun</c>, FR-5.23) — read only.</summary>
public interface ICollectionRunReader
{
    /// <summary>Page of runs, newest first (descending <c>Id</c>).</summary>
    public Task<PagedResult<CollectionRunView>> ListAsync(
        CollectionRunFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>One run with the error text and coverage; <c>null</c> — there is none.</summary>
    public Task<CollectionRunDetail?> FindAsync(long id, CancellationToken ct);

    /// <summary>
    /// Page of coverage log events — rows with a status (gap, conflict,
    /// point ceiling), newest first (descending <c>Id</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Ordinary intervals (status <c>null</c>) do not get here: there are orders of
    /// magnitude more of them, and the event for which the administrator opened
    /// the log would be lost among them (INT-3.3, <c>D-118</c>).
    /// </remarks>
    public Task<PagedResult<CoverageEventView>> ListCoverageEventsAsync(
        CoverageEventFilter filter, CursorRequest page, CancellationToken ct);
}

/// <summary>Coverage log event filters; <c>null</c> — no restriction.</summary>
/// <param name="DataSourceId">Connection (<c>ext.DataSource</c>).</param>
/// <param name="SourceEntityId">Collection entity.</param>
/// <param name="Status">Event status (<c>CollectionCoverage.KnownStatuses</c>).</param>
/// <param name="PeriodKey">Period the event relates to.</param>
public sealed record CoverageEventFilter(int? DataSourceId, int? SourceEntityId, string? Status, int? PeriodKey);

/// <summary>Coverage log event: the interval was collected, but did not land in cells.</summary>
/// <param name="Id">Coverage row identifier.</param>
/// <param name="SourceEntityId">Collection entity.</param>
/// <param name="SourceEntityCode">Entity code.</param>
/// <param name="SourceEntityName">Entity name; <c>null</c> — not set.</param>
/// <param name="DataSourceCode">Connection code.</param>
/// <param name="PeriodKey">Period; <c>null</c> — not recorded or a registry sync event (a registry does not live by periods).</param>
/// <param name="Status">One of the <c>CollectionCoverage.KnownStatuses</c> statuses (<c>src/Ecr.Domain/Entities/Integration/IntegrationLogs.cs</c>): materialization and registry sync events.</param>
/// <param name="Details">Server explanation for a human; <c>null</c> — not recorded.</param>
/// <param name="At">When the event was recorded (UTC).</param>
public sealed record CoverageEventView(
    long Id,
    int SourceEntityId,
    string SourceEntityCode,
    string? SourceEntityName,
    string DataSourceCode,
    int? PeriodKey,
    string Status,
    string? Details,
    DateTime At);

/// <summary>Log filters; <c>null</c> — no restriction.</summary>
/// <param name="DataSourceId">Connection (<c>ext.DataSource</c>).</param>
/// <param name="SourceEntityId">Collection entity.</param>
/// <param name="Status">Run state.</param>
/// <param name="FromUtc">Run start not earlier than (inclusive).</param>
/// <param name="ToUtc">Run start earlier than (exclusive).</param>
public sealed record CollectionRunFilter(
    int? DataSourceId, int? SourceEntityId, string? Status, DateTime? FromUtc, DateTime? ToUtc);

/// <summary>Run log row.</summary>
/// <param name="Id">Run identifier.</param>
/// <param name="SourceEntityId">Collection entity.</param>
/// <param name="SourceEntityCode">Entity code.</param>
/// <param name="SourceEntityName">Entity name; <c>null</c> — not set.</param>
/// <param name="DataSourceId">Entity connection.</param>
/// <param name="DataSourceCode">Connection code.</param>
/// <param name="RangeFrom">Start of the collected interval (UTC).</param>
/// <param name="RangeTo">End of the collected interval (UTC).</param>
/// <param name="StartedAt">Run start (UTC).</param>
/// <param name="FinishedAt">Completion; <c>null</c> — still running.</param>
/// <param name="DurationMs">Duration; <c>null</c> — the run is still running.</param>
/// <param name="Status"><c>Running</c>, <c>Succeeded</c>, <c>Degraded</c> or <c>Failed</c>.</param>
/// <param name="PointsRetrieved">How many values were received.</param>
/// <param name="IsCatchUp">Catching up a missed window.</param>
/// <param name="HasError">Whether there is an error text — the text itself only in the detail.</param>
/// <param name="TriggeredByUserId">Who started it; <c>null</c> — by schedule.</param>
public sealed record CollectionRunView(
    long Id,
    int SourceEntityId,
    string SourceEntityCode,
    string? SourceEntityName,
    int DataSourceId,
    string DataSourceCode,
    DateTime RangeFrom,
    DateTime RangeTo,
    DateTime StartedAt,
    DateTime? FinishedAt,
    long? DurationMs,
    string Status,
    int PointsRetrieved,
    bool IsCatchUp,
    bool HasError,
    int? TriggeredByUserId);

/// <summary>Run detail.</summary>
/// <param name="Run">The same row as in the list.</param>
/// <param name="ErrorMessage">Error text (up to 2000 characters); <c>null</c> — no error.</param>
/// <param name="Coverage">Intervals this run covered, ascending.</param>
/// <param name="CoverageTruncated">There are more intervals than the ceiling — the first ones are shown.</param>
public sealed record CollectionRunDetail(
    CollectionRunView Run,
    string? ErrorMessage,
    IReadOnlyList<CollectionRunCoverage> Coverage,
    bool CoverageTruncated);

/// <summary>Interval covered by a run (UTC).</summary>
/// <param name="CoveredFrom">Start.</param>
/// <param name="CoveredTo">End.</param>
public sealed record CollectionRunCoverage(DateTime CoveredFrom, DateTime CoveredTo);
