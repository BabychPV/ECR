// src/Ecr.Application/Security/LateRows.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>What the rows are read for; decides whether a yearly document leaves the late ones out (<see cref="LateRowRule"/>).</summary>
public enum LateRowsOf
{
    /// <summary>
    /// The month itself: its checks, its content. A late row is left out in every document; the months that are not approved have it.
    /// </summary>
    Month,

    /// <summary>
    /// The table as the user sees or exports it. A yearly document has one page, the table of its first month, and it shows the rows
    /// of the whole year; so a late row is left out only in documents with a table per month.
    /// </summary>
    Page,
}

/// <summary>R4: rows and cells of a month without the rows added after its approval.</summary>
public static class LateRows
{
    /// <summary>Leaves the late rows out of what was read. One command for all instances, none where no late row is possible.</summary>
    /// <param name="rows">Rows.</param>
    /// <param name="view">What the rows are read for.</param>
    /// <param name="periodKey">Month of the instances.</param>
    /// <param name="rowIds">Rows by instance.</param>
    /// <param name="cells">Cells by instance.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<(IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> RowIds, IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> Cells)>
        LeaveOutAsync(
            IRowStore rows,
            LateRowsOf view,
            PeriodKey periodKey,
            IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds,
            IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> cells,
            CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(rowIds);
        ArgumentNullException.ThrowIfNull(cells);

        var late = await rows.GetLateRowIdsAsync([.. rowIds.Keys], periodKey, view, ct).ConfigureAwait(false);
        return late.Count == 0
            ? (rowIds, cells)
            : (rowIds.ToDictionary(i => i.Key, i => Without(i.Value, late)), cells.ToDictionary(i => i.Key, i => Without(i.Value, late)));
    }

    /// <summary>The rows without the late ones.</summary>
    /// <param name="rowIds">Row key to id.</param>
    /// <param name="late">Late rows.</param>
    public static IReadOnlyDictionary<string, long> Without(IReadOnlyDictionary<string, long> rowIds, IReadOnlySet<long> late)
        => rowIds.Where(r => !late.Contains(r.Value)).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);

    /// <summary>The cells without those of the late rows.</summary>
    /// <param name="cells">Cells.</param>
    /// <param name="late">Late rows.</param>
    public static IReadOnlyList<CellRecord> Without(IReadOnlyList<CellRecord> cells, IReadOnlySet<long> late)
        => [.. cells.Where(c => !late.Contains(c.Address.TableRowId))];
}
