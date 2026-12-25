// src/Ecr.Application/Ports/ISharedReadChanges.cs
namespace Ecr.Application.Ports;

/// <summary>What the shared numbers of a year read that changed after a moment.</summary>
/// <param name="Unknown">It can't be told: too many records, or a part of the journal isn't there. Then the two sets are empty and mean nothing.</param>
/// <param name="Cells">Row and column of each asked column whose value is not the one of the moment.</param>
/// <param name="Formulas">Asked formulas that use a registry whose data changed.</param>
public sealed record SharedReadChanges(bool Unknown, IReadOnlySet<(string RowKey, int ColumnDefId)> Cells, IReadOnlySet<int> Formulas);

/// <summary>
/// Whether what a shared number of a year template reads changed since the oldest approval in force. The number itself is kept while a
/// month is approved, so this decides between "calculate" and "keep it with the mark".
/// </summary>
/// <remarks>
/// Two things that a formula can read are not in the answer.
/// A header field counts as not changed: every way that writes the header is refused while any month of the document is approved
/// (<see cref="Documents.HeaderApprovalRule"/>), and a permit "from a date" is refused when an approved month ends on or after it, so it
/// can't reach the first month either. If that rule ever gets softer, this port must ask for the header too.
/// Another document can't be asked here: the caller has to treat such a formula as <see cref="SharedReadChanges.Unknown"/>.
/// </remarks>
public interface ISharedReadChanges
{
    /// <summary>
    /// The changes of the original sheets (not of their copies) since <paramref name="since"/>. A value that was changed back is not a
    /// change. A row that was added or deleted changes every asked column of its table: defaults and counted rows leave no record of a cell.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="firstPeriodKey">First month of the year: the shared values are kept under it.</param>
    /// <param name="since">Moment of the approval, UTC. A change in the same millisecond counts as later.</param>
    /// <param name="columnDefIds">Columns that are read, all of the template version of the first month.</param>
    /// <param name="formulaDefIds">Formulas whose registries count.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<SharedReadChanges> FindAsync(
        long documentId, int firstPeriodKey, DateTime since, IReadOnlyCollection<int> columnDefIds, IReadOnlyCollection<int> formulaDefIds,
        CancellationToken ct);
}
