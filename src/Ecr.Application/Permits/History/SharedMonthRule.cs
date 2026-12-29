// src/Ecr.Application/Permits/History/SharedMonthRule.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.History;

/// <summary>
/// Whether a number for a month, quarter or year that two permits share is asked for its parts, or taken whole. One rule for the page and for the
/// Excel import.
/// </summary>
public static class SharedMonthRule
{
    /// <summary>
    /// F04: over a calculated number the new one is entered whole, then its parts: parts of a calculated number have to give that very number
    /// (<c>SaveCellSplitsHandler</c>), so asking for them would leave no way in. A number that stays the same is not entered at all.
    /// </summary>
    /// <param name="column">Column.</param>
    /// <param name="stored">What the cell holds now; <c>null</c> - nothing.</param>
    /// <param name="entered">The number entered; <c>null</c> - already known to be another one.</param>
    public static bool AsksForParts(ColumnDef column, CellValueData? stored, CellValueData? entered = null)
    {
        ArgumentNullException.ThrowIfNull(column);
        return !column.IsComputed && !IsCalculated(stored) && (stored is null || entered is null || stored != entered);
    }

    /// <summary>The cell holds a number the system has calculated, also in a column that takes input (a formula of the row or of the cell).</summary>
    /// <param name="stored">What the cell holds now.</param>
    public static bool IsCalculated(CellValueData? stored) => stored is { IsCalculated: true };
}
