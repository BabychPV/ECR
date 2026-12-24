// src/Ecr.Application/Ports/ICellStyleStore.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// User cell styling (<c>doc.CellStyle</c>): a sparse table outside
/// <c>doc.CellValue</c> (CELL-STYLE L3b).
/// </summary>
public interface ICellStyleStore
{
    /// <summary>
    /// All styling of a table instance for a period — ONE query, without change tracking
    /// (for the slice and export).
    /// </summary>
    /// <remarks>
    /// ⚠ Instance rows are taken from <c>doc.TableRow</c> (key <c>PeriodKey</c> + <c>TableInstanceId</c>):
    /// an orphan without a live row does not appear in the result.
    /// </remarks>
    public Task<IReadOnlyList<CellStyle>> ReadInstanceAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Styling of the given LIVE rows only (one page of the grid): a seek per row, without looking at the rest of the instance.
    /// </summary>
    public Task<IReadOnlyList<CellStyle>> ReadRowsAsync(
        PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct);

    /// <summary>The same for several instances of one document-period (export): instance → styling.</summary>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellStyle>>> ReadInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>Existing styling rows of these table rows — WITH tracking (for modification).</summary>
    public Task<IReadOnlyList<CellStyle>> LoadForUpdateAsync(
        PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct);

    /// <summary>Додає новий рядок оформлення (зберігається разом зі зміною в транзакції).</summary>
    public void Add(CellStyle style);

    /// <summary>Deletes a styling row (the cell was reset).</summary>
    public void Remove(CellStyle style);
}
