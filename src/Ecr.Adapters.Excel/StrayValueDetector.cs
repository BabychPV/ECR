using ClosedXML.Excel;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Workbook values that lie OUTSIDE the rows of the map's tables - below a table, in a
/// table with no rows, between blocks.
/// </summary>
/// <remarks>
/// ⛔ `V-10`. The diff walks only the cells of rows from the map (<see cref="ExcelTableBlock.Rows"/>).
/// In an empty document a table has no rows, and a number entered
/// by the user right under the header was silently ignored - while the dialog said
/// "The file matches the sheet". Now such a value is a rejection with an explanation
/// ("row import does not create"), not silence.
///
/// ⚠ "Known" is exactly what the export writes: the table name (the row above the
/// header, column 1), the header row and the cells of map rows. Everything else
/// non-empty on a table sheet is content the system will not accept.
/// </remarks>
public static class StrayValueDetector
{
    /// <summary>Rejections for each value outside the table rows of the sheet.</summary>
    /// <param name="worksheet">Workbook sheet.</param>
    /// <param name="blocks">Map blocks lying on this sheet, with table descriptions.</param>
    /// <param name="canReadColumn">Whether the person sees a column, for its name; without it no name is given.</param>
    public static IReadOnlyList<ImportRejection> Find(
        IXLWorksheet worksheet, IReadOnlyList<(ExcelTableBlock Block, TableDef Table)> blocks, Func<int, bool>? canReadColumn = null)
    {
        ArgumentNullException.ThrowIfNull(worksheet);
        ArgumentNullException.ThrowIfNull(blocks);

        var known = new HashSet<(int Row, int Column)>();
        var ordered = blocks.OrderBy(b => b.Block.HeaderRow).ToList();

        foreach (var (block, _) in ordered)
        {
            known.Add((block.TitleRow, 1));

            // Header groups: cells of group rows above data columns are known (the export writes them).
            for (var groupRow = block.HeaderRow - (block.GroupRows ?? 0); groupRow < block.HeaderRow; groupRow++)
            {
                foreach (var column in block.Columns)
                {
                    known.Add((groupRow, column.Number));
                }
            }

            // T4-04: the row-label column to the right of the data columns -
            // reference only: the import takes no values from it and does not treat them as stray.
            // ⛔ Y5-01: but it is checked against export fingerprints (`LayoutFingerprint`), so
            // the rule "where this column is" is one for both places.
            var labelColumn = LayoutFingerprint.LabelColumn(block);
            known.Add((block.HeaderRow, labelColumn));

            foreach (var labeled in block.Rows)
            {
                known.Add((labeled.Number, labelColumn));
            }

            foreach (var column in block.Columns)
            {
                known.Add((block.HeaderRow, column.Number));

                foreach (var row in block.Rows)
                {
                    known.Add((row.Number, column.Number));
                }
            }
        }

        var rejected = new List<ImportRejection>();

        foreach (var cell in worksheet.CellsUsed(XLCellsUsedOptions.Contents))
        {
            var address = cell.Address;

            if (known.Contains((address.RowNumber, address.ColumnNumber))
                || (!cell.HasFormula && string.IsNullOrWhiteSpace(cell.GetString())))
            {
                continue;
            }

            // The table is the nearest one ABOVE the cell: that is where the person
            // wrote the value, below its rows.
            var owner = ordered.LastOrDefault(b => b.Block.TitleRow <= address.RowNumber);
            var column = owner.Block?.Columns.FirstOrDefault(c => c.Number == address.ColumnNumber);

            rejected.Add(new ImportRejection(
                "—",
                column?.Code ?? "—",
                "ECR-ROW-0404",
                $"Значення {address} стоїть поза рядками таблиці: імпорт рядків не створює.",
                owner.Table?.Code,
                owner.Table?.NameL10n,
                ImportMessageKeys.OutsideRows,
                address.ToString())
            {
                ColumnNameL10n = owner.Table is null || column is null || canReadColumn is null
                    ? null
                    : ImportColumnNames.Of(owner.Table, canReadColumn)(column.Code),
            });
        }

        return rejected;
    }
}
