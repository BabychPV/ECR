// src/Ecr.Application/Ports/IDocumentCalcStatusStore.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-577 (L3): document calculation state facts — stale months, recalculation jobs queued and running, the latest
/// current run and the latest failure. Read only; the rules (which months can be recalculated, visibility) are in
/// <c>GetDocumentCalcStatusHandler</c>.
/// </summary>
public interface IDocumentCalcStatusStore
{
    /// <summary>Stale months of a document — the same predicate as the card (<c>StaleResultsByIdsQuery</c>), per month.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="projectId">Document project.</param>
    /// <param name="periodKey">Query period.</param>
    /// <param name="year">Year of the yearly layout: all months of the year with a current project run; <c>null</c> — only <paramref name="periodKey"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Stale months ascending (UTC); empty — none are stale.</returns>
    public Task<IReadOnlyList<StaleMonthFact>> StaleMonthsAsync(
        long documentId, int projectId, int periodKey, int? year, CancellationToken ct);

    /// <summary>Document recalculations (<c>IRecalculationJob</c>) in the <c>Queued</c>/<c>Running</c> states.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ActiveRecalculationFact>> ActiveAsync(long documentId, CancellationToken ct);

    /// <summary>End of the document's latest current run (its own or the project's) for periods.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="projectId">Document project.</param>
    /// <param name="periodKeys">Periods.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<DateTime?> CalculatedAtAsync(
        long documentId, int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>Latest failed recalculation of the document, newer than <paramref name="sinceUtc"/>.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sinceUtc">Lower bound (exclusive), UTC.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<RecalculationFailureFact?> LastFailureAsync(long documentId, DateTime sinceUtc, CancellationToken ct);
}

/// <summary>Stale month.</summary>
/// <param name="PeriodKey">Month.</param>
/// <param name="Since">Since when, UTC.</param>
public sealed record StaleMonthFact(int PeriodKey, DateTime? Since);

/// <summary>Document recalculation job queued or running.</summary>
/// <param name="JobId">Job.</param>
/// <param name="State"><c>Queued</c>/<c>Running</c>.</param>
/// <param name="Percent">Progress.</param>
/// <param name="TargetKey">Queue target key in the database; <c>null</c> — Quartz (the target is in <paramref name="JobId"/>).</param>
/// <param name="CreatedByUserId">Author; <c>null</c> — a system one.</param>
/// <param name="CreatedByDisplayName">Author name.</param>
/// <param name="QueuedAt">First enqueue.</param>
/// <param name="StartedAt">Execution start; <c>null</c> — queued.</param>
/// <param name="StepDone">Year chain: months done before this step.</param>
/// <param name="StepTotal">Year chain: months in total.</param>
/// <param name="CurrentPeriodKey">Month of the step (or period of the job).</param>
public sealed record ActiveRecalculationFact(
    string JobId,
    string State,
    int Percent,
    string? TargetKey,
    int? CreatedByUserId,
    string? CreatedByDisplayName,
    DateTime? QueuedAt,
    DateTime? StartedAt,
    int? StepDone,
    int? StepTotal,
    int? CurrentPeriodKey);

/// <summary>Failed recalculation.</summary>
/// <param name="JobId">Job.</param>
/// <param name="FailedAt">When.</param>
/// <param name="ErrorCode">Catalog code.</param>
/// <param name="CorrelationId">Correlation.</param>
/// <param name="TargetKey">Target key; <c>null</c> — Quartz.</param>
/// <param name="CreatedByUserId">Author; <c>null</c> — a system one.</param>
/// <param name="PeriodKey">✎ b30: month of the step (or period of the job) from the payload; <c>null</c> — unknown (Quartz).</param>
public sealed record RecalculationFailureFact(
    string JobId, DateTime FailedAt, string? ErrorCode, string? CorrelationId, string? TargetKey, int? CreatedByUserId,
    int? PeriodKey = null);
