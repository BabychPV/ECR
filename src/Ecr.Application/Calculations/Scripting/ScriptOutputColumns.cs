// src/Ecr.Application/Calculations/Scripting/ScriptOutputColumns.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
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

    /// <summary>Columns of a table named by the script that take the output.</summary>
    /// <param name="table">Table.</param>
    /// <param name="outputCode">Output.</param>
    public static IEnumerable<LiveColumn> Of(LiveTable table, string outputCode)
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.Columns.Where(c => IsColumnOf(outputCode, c.Code, c.DataType, c.IsMonthColumn, c.MonthNumber));
    }

    /// <summary>Whether the column takes the output: calculated, with the code of the output or, for a month column, of its month.</summary>
    /// <param name="outputCode">Output.</param>
    /// <param name="columnCode">Column code.</param>
    /// <param name="dataType">Column type.</param>
    /// <param name="isMonthColumn">Month column.</param>
    /// <param name="monthNumber">Month of a month column.</param>
    public static bool IsColumnOf(string outputCode, string columnCode, CellDataType dataType, bool isMonthColumn, byte? monthNumber)
        => dataType == CellDataType.Calculated
           && (string.Equals(columnCode, outputCode, StringComparison.OrdinalIgnoreCase)
               || (isMonthColumn
                   && monthNumber is { } month
                   && string.Equals(
                       columnCode,
                       outputCode + "_M" + month.ToString("00", CultureInfo.InvariantCulture),
                       StringComparison.OrdinalIgnoreCase)));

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
