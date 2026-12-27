using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents;

/// <summary>
/// E06: where the unit of a number stands when its column has none of its own: in the unit column its group of number columns stands before, else in the template
/// row (<c>RowDef.UnitId</c>). The one place that knows it; the page gets the answer in <c>ColumnDto.UnitColumnCode</c> and
/// <c>RowDto.UnitId</c>.
/// </summary>
public static class RowUnits
{
    /// <summary>The column that holds the unit of each row for the numbers of <paramref name="amount"/>.</summary>
    /// <param name="table">Table.</param>
    /// <param name="amount">Column with the numbers.</param>
    /// <param name="mayRead">Whether the reader sees the column; a unit the reader may not see is not used.</param>
    /// <returns>
    /// The unit column after the number columns that <paramref name="amount"/> stands among, nothing else between them; <c>null</c> - none, or
    /// the numbers have the unit of their own column.
    /// </returns>
    public static ColumnDef? UnitColumnOf(TableDef table, ColumnDef amount, Func<int, bool> mayRead)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(amount);
        ArgumentNullException.ThrowIfNull(mayRead);

        if (amount.UnitId is not null || !IsNumber(amount))
        {
            return null;
        }

        var next = table.Columns
            .Where(c => !c.IsDeleted && !IsNumber(c) && (c.Ordinal, c.Id).CompareTo((amount.Ordinal, amount.Id)) > 0)
            .MinBy(c => (c.Ordinal, c.Id));
        return next is { DataType: CellDataType.Unit, IsHidden: false } && mayRead(next.Id) ? next : null;
    }

    private static bool IsNumber(ColumnDef column)
        => column.DataType is CellDataType.Int or CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated;
}
