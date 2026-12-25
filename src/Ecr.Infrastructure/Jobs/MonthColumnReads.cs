// src/Ecr.Infrastructure/Jobs/MonthColumnReads.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-month-column-by-code: a script may name a month column by its code (<c>row.X_M10</c>). That is the number of October in every month the
/// script is calculated in, although nothing in the record of the read (<c>calc.MethodologyReadField</c>) speaks of another month: only the
/// template knows that the column is one of a month. The passes, the marks and the choice of months ask here.
/// </summary>
internal static class MonthColumnReads
{
    /// <summary>The month a column stands for; <c>null</c> - it is a column of the year.</summary>
    /// <param name="column">Column.</param>
    public static byte? MonthOf(ColumnDef column) => column.IsMonthColumn ? column.MonthNumber : null;

    /// <summary>
    /// Whether a script that names a column of <paramref name="month"/> by its code takes it in another month too. One that fills a column of a
    /// single month is calculated in that month only.
    /// </summary>
    /// <param name="month">Month of the column that is read.</param>
    /// <param name="works">Month of the column that is filled; <c>null</c> - a column of the year.</param>
    public static bool TakesInOtherMonth(byte month, byte? works) => works != month;
}
