// src/Ecr.Application/Calculations/Scripting/ScriptOutputColumns.cs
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
    /// <param name="monthCodes">Naming of month columns that the template does not link.</param>
    public static IEnumerable<LiveColumn> Of(LiveTable table, string outputCode, MonthColumnCodes monthCodes)
    {
        ArgumentNullException.ThrowIfNull(table);
        var linked = table.MonthLinks
            .Where(l => string.Equals(l.Name, outputCode, StringComparison.OrdinalIgnoreCase)
                        && table.Columns.Any(c => c.Id == l.ColumnDefId && IsMonthOfResult(c.DataType, c.IsMonthColumn, c.MonthNumber, l.Month)))
            .Select(l => l.ColumnDefId)
            .ToHashSet();
        return table.Columns.Where(
            c => IsColumnOf(outputCode, c.Id, c.Code, c.DataType, c.IsMonthColumn, c.MonthNumber, linked, monthCodes));
    }

    /// <summary>
    /// Whether the column takes the output: a calculated column with the code of the output or, of the month columns, the ones the
    /// template links to the output. Without a link the naming of the installation decides.
    /// </summary>
    /// <param name="outputCode">Output.</param>
    /// <param name="columnId">Column.</param>
    /// <param name="columnCode">Column code.</param>
    /// <param name="dataType">Column type.</param>
    /// <param name="isMonthColumn">Month column.</param>
    /// <param name="monthNumber">Month of a month column.</param>
    /// <param name="linked">Calculated month columns of the table linked to the output.</param>
    /// <param name="monthCodes">Naming of month columns that the template does not link.</param>
    public static bool IsColumnOf(
        string outputCode,
        int columnId,
        string columnCode,
        CellDataType dataType,
        bool isMonthColumn,
        byte? monthNumber,
        IReadOnlySet<int>? linked,
        MonthColumnCodes monthCodes)
    {
        ArgumentNullException.ThrowIfNull(monthCodes);
        return dataType == CellDataType.Calculated
               && (string.Equals(columnCode, outputCode, StringComparison.OrdinalIgnoreCase)
                   || (isMonthColumn
                       && monthNumber is { } month
                       && (linked is { Count: > 0 }
                           ? linked.Contains(columnId)
                           : string.Equals(columnCode, monthCodes.CodeOf(outputCode, month), StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>A link counts for results only when it leads to a calculated column of its month; a link of an input does not.</summary>
    private static bool IsMonthOfResult(CellDataType dataType, bool isMonthColumn, byte? monthNumber, byte month)
        => dataType == CellDataType.Calculated && isMonthColumn && monthNumber == month;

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
