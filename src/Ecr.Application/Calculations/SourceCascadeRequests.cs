using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Calculations;

/// <summary>Months of one document and year to recalculate after a change they depend on.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="Year">Year of the periods.</param>
/// <param name="PeriodKeys">Periods of that year.</param>
public sealed record SourceCascadeRequest(long DocumentId, int Year, IReadOnlyList<int> PeriodKeys);

/// <summary>
/// perf-cascade-enqueue-list: asks for the recalculation of many documents. The commands follow the portions, not the documents: one by
/// one, a change that 200 documents read cost 1,600 of them.
/// </summary>
/// <remarks>
/// What may be recalculated is decided by the trigger alone (<see cref="ICalculationTrigger.RequestSourceCascadesAsync"/>). A portion that
/// fails is asked for document by document, so that one document cannot keep the others from their recalculation. The jobs of a document
/// and year merge in the queue, so those of the failed portion that were queued already are not doubled.
/// </remarks>
public static class SourceCascadeRequests
{
    /// <summary>Documents and years in one call.</summary>
    public const int PortionSize = 200;

    /// <summary>Asks for all of them.</summary>
    /// <param name="trigger">Trigger.</param>
    /// <param name="requests">One entry per document and year.</param>
    /// <param name="sourceHop">Link of the source chain.</param>
    /// <param name="origins">What caused the recalculation.</param>
    /// <param name="failed">Told about every document and year that could not be queued.</param>
    /// <param name="portionFailed">Told about a portion that failed as a whole (its size) before it is asked for one by one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What the trigger answered for those that did not fail.</returns>
    public static async Task<IReadOnlyList<SourceCascadeEnqueued>> RequestAsync(
        ICalculationTrigger trigger, IReadOnlyList<SourceCascadeRequest> requests, int sourceHop, CascadeOrigins origins,
        Action<SourceCascadeRequest, Exception> failed, Action<int, Exception> portionFailed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(failed);
        ArgumentNullException.ThrowIfNull(portionFailed);

        var answers = new List<SourceCascadeEnqueued>(requests.Count);
        foreach (var portion in requests.Chunk(PortionSize))
        {
            if (trigger.RequestsCascadesInBatch)
            {
                try
                {
                    answers.AddRange(await trigger
                        .RequestSourceCascadesAsync(
                            [.. portion.SelectMany(r => r.PeriodKeys.Select(p => new CalculationTarget(r.DocumentId, new PeriodKey(p))))],
                            sourceHop, origins, ct)
                        .ConfigureAwait(false));
                    continue;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    portionFailed(portion.Length, ex);
                }
            }

            foreach (var request in portion)
            {
                try
                {
                    answers.Add(await trigger
                        .RequestSourceCascadeAsync(request.DocumentId, request.Year, request.PeriodKeys, sourceHop, origins, ct)
                        .ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    failed(request, ex);
                }
            }
        }

        return answers;
    }
}
