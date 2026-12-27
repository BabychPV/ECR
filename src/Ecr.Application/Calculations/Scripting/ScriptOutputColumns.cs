// src/Ecr.Application/Calculations/Scripting/ScriptOutputColumns.cs
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.Scripting;

/// <summary>
/// ms-bindings-summary: which columns the program connects to a script output by itself. Two users: the publication, which adds the
/// bindings (<see cref="ScriptMaterializer"/>), and the methodology page, which shows as a list only what differs from the rule.
/// </summary>
/// <remarks>
/// ⛔ The rule has two halves: the table is named by the script (<see cref="NamesTable"/>) and the column belongs to the output
/// (<see cref="IsColumnOf"/>). The name of a column alone proves nothing: many methodologies have outputs with the same codes.
/// </remarks>
public static class ScriptOutputColumns
{
    /// <summary>Row condition of an automatic binding: the whole table.</summary>
    public const string WholeTable = "{}";

    /// <summary>
    /// Columns of a table named by the script that take the output. Not one with a single value for the year: the publication of the template and a binding
    /// made by hand refuse it too, and with one approved month it would hold back the number of the year.
    /// </summary>
    /// <param name="table">Table.</param>
    /// <param name="outputCode">Output.</param>
    /// <param name="monthNames">Which name each month column of the table holds.</param>
    public static IEnumerable<LiveColumn> Of(LiveTable table, string outputCode, MonthColumnNames monthNames)
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.Columns.Where(c => !c.IsOnceForYear && IsColumnOf(outputCode, c, monthNames));
    }

    /// <summary>
    /// Whether the column takes the output: a calculated column with the code of the output or, of the month columns, the ones that hold
    /// its name. A column the template links to another name is never taken by its code.
    /// </summary>
    /// <param name="outputCode">Output.</param>
    /// <param name="column">Column.</param>
    /// <param name="monthNames">Which name each month column of the table holds.</param>
    public static bool IsColumnOf(string outputCode, LiveColumn column, MonthColumnNames monthNames)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(monthNames);
        return column.DataType == CellDataType.Calculated
               && ((string.Equals(column.Code, outputCode, StringComparison.OrdinalIgnoreCase) && !monthNames.IsLinked(column.Id))
                   || monthNames.NamesOf(column.Id, column.Code, column.IsMonthColumn ? column.MonthNumber : null)
                       .Contains(outputCode, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Tables whose rows the script calculates (<c>rows from</c>): only these are connected automatically.</summary>
    /// <param name="script">Script.</param>
    public static IEnumerable<TableRef> RowTables(CompiledScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        return script.Rows.SelectMany(r => r.Tables);
    }

    /// <summary>Whether the script calculates the rows of the table.</summary>
    /// <param name="rowTables">Tables of the script (<see cref="RowTables"/>).</param>
    /// <param name="templateCode">Template of the table.</param>
    /// <param name="tableCode">Table.</param>
    public static bool NamesTable(IEnumerable<TableRef> rowTables, string templateCode, string tableCode)
    {
        ArgumentNullException.ThrowIfNull(rowTables);
        return rowTables.Any(t =>
            string.Equals(t.TableCode, tableCode, StringComparison.OrdinalIgnoreCase)
            && (t.TemplateCode is null || string.Equals(t.TemplateCode, templateCode, StringComparison.OrdinalIgnoreCase)));
    }
}
