// src/Ecr.Application/Ports/ICurrentResultFilterReader.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Narrowed reading of numbers of the current run: only the results that can reach the cells of the given tables
/// (Q-17, set-based reading of the API slice).
/// </summary>
/// <remarks>
/// ⛔ This is a NARROWING of <see cref="ICalculationResultStore.ReadCurrentAsync"/>, not a different rule: the same runs (the document's
/// own, otherwise the project's), the same ordering, the same <c>MaxResults</c> ceiling (50,000) —
/// but only for the filtered set. The filter is a SUPERSET of what the overlay selects
/// (<c>CalculatedCellOverlay</c>): it still repeats the exact condition (output code, version, instance) in memory.
/// <para>
/// A separate port (not a new member of <see cref="ICalculationResultStore"/>): test doubles of the old port do not know about
/// the narrowing, and the overlay, not finding this port in the implementation, reads the full set, as before Q-17.
/// </para>
/// <para>
/// ⚠ Why: on Land a document's results for a period are p50 1,440, p95 95,920, and almost all belong to OTHER tables
/// of the document (a slice of one table read them all, sorted and moved them to memory; over 50,000 — a 422 refusal).
/// </para>
/// </remarks>
public interface ICurrentResultFilterReader
{
    /// <summary>Numbers of the document's current run for a period, narrowed to <paramref name="filter"/>.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="filter">What exactly the overlay may need.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Results ordered by row and output code, as in <see cref="ICalculationResultStore.ReadCurrentAsync"/>.</returns>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentMatchingAsync(
        long documentId, int periodKey, CurrentResultFilter filter, CancellationToken ct);
}

/// <summary>Narrowing of number reading: a result is needed only if it matches ALL three sets.</summary>
/// <param name="TableInstanceIds">
/// Slice table instances; a result without an instance (<c>TableInstanceId IS NULL</c>, before D-401) is always needed.
/// </param>
/// <param name="OutputCodes">Output codes of table bindings (case-insensitive comparison, as in the overlay).</param>
/// <param name="MethodologyVersionIds">Methodology versions of table bindings.</param>
public sealed record CurrentResultFilter(
    IReadOnlyCollection<long> TableInstanceIds,
    IReadOnlyCollection<string> OutputCodes,
    IReadOnlyCollection<int> MethodologyVersionIds);
