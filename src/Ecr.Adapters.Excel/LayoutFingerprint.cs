using ClosedXML.Excel;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Fingerprints of the row labels and column headers of a block at export time (Y5-01):
/// whether the workbook rows and columns are where export put them.
/// </summary>
/// <remarks>
/// ⛔ Why. The workbook map (<see cref="ExcelWorkbookMap"/>) holds row and
/// column POSITIONS, and Excel does not know about it and updates nothing in it. Sorting a table,
/// deleting or inserting a row or column shifts values, while import would read them at the
/// old positions - and the number of row R7 would quietly land in R1. Changes in the preview
/// looked plausible (the same numbers, only in other rows), so a person
/// approved them. Now export puts into the map a fingerprint of each row label (the column
/// right of the data columns) and of each column header, and import checks them against
/// the workbook: a mismatch - rejection of the whole table (<see cref="ImportMessageKeys.LayoutChanged"/>).
///
/// ⛔ V7-01: labels in place do not yet mean values in place. Sorting only the
/// data columns without the label column (Excel allows it if the selection is not extended)
/// and swapping rows with an IDENTICAL label leave the labels as they were. So after the
/// labels, fingerprints of entered cells (<see cref="ExcelRowRef.Cells"/>) are checked:
/// if among the changed rows there is a cycle "row A now has what B had at export,
/// B - what C had, ..., - what A had", the values were permuted, not corrected -
/// the table is rejected. A cycle, not equality of the whole set, so that a simultaneous edit of
/// another row does not hide the permutation. Copying one row into another (the source unchanged)
/// gives no cycle - there is no false rejection. A deliberate swap of values between two rows is also
/// rejected: the safe side, such a swap can be made with two imports or in the grid.
///
/// ⚠ Limits, stated honestly. (1) A permutation in which EVERY permuted row is also
/// corrected gives no cycle and is not caught. (2) A workbook without fingerprints (exported before
/// Y5-01 / AN-118) is checked as before - not at all. (3) Rows that had
/// identical values at export are not distinguished from each other - but permuting them shifts
/// nothing either.
///
/// ⚠ The fingerprint rule is <see cref="CalculatedCellFingerprint.Of"/> (16 bits per cell):
/// a collision on a single row is possible (1/65 536), but a permutation touches at least
/// two rows, and missing all the table's mismatches is practically impossible.
/// </remarks>
public static class LayoutFingerprint
{
    /// <summary>Row-label column of a block: the first one right of the data columns (T4-04).</summary>
    /// <param name="block">Map block.</param>
    public static int LabelColumn(ExcelTableBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);

        return block.Columns.Count == 0 ? 1 : block.Columns.Max(c => c.Number) + 1;
    }

    /// <summary>Block with fingerprints of row labels and column headers taken from the worksheet.</summary>
    /// <param name="worksheet">Workbook worksheet, already filled by export.</param>
    /// <param name="block">Map block.</param>
    public static ExcelTableBlock Stamp(IXLWorksheet worksheet, ExcelTableBlock block)
    {
        ArgumentNullException.ThrowIfNull(worksheet);
        ArgumentNullException.ThrowIfNull(block);

        var labelColumn = LabelColumn(block);

        return block with
        {
            // Header groups: fingerprint of the group rows (only when they exist - a block without groups is unchanged).
            Groups = block.GroupRows is > 0 ? GroupsOf(worksheet, block) : block.Groups,
            Columns = [.. block.Columns.Select(column => column with
            {
                Header = CalculatedCellFingerprint.Of(worksheet.Cell(block.HeaderRow, column.Number)),
            })],
            Rows = [.. block.Rows.Select(row => row with
            {
                Label = CalculatedCellFingerprint.Of(worksheet.Cell(row.Number, labelColumn)),
            })],
        };
    }

    /// <summary>
    /// The first workbook cell where a row label or column header did not match the export
    /// fingerprint; <c>null</c> - the layout is the same (or there are no fingerprints).
    /// </summary>
    /// <param name="worksheet">Workbook worksheet.</param>
    /// <param name="block">Map block.</param>
    public static (string? RowKey, string? ColumnCode, string Address)? FirstMismatch(
        IXLWorksheet worksheet, ExcelTableBlock block)
    {
        ArgumentNullException.ThrowIfNull(worksheet);
        ArgumentNullException.ThrowIfNull(block);

        foreach (var column in block.Columns)
        {
            if (column.Header is { } header)
            {
                var cell = worksheet.Cell(block.HeaderRow, column.Number);

                if (!string.Equals(header, CalculatedCellFingerprint.Of(cell), StringComparison.Ordinal))
                {
                    return (null, column.Code, cell.Address.ToString() ?? string.Empty);
                }
            }
        }

        if (block.Groups is { } groups && block.GroupRows is > 0)
        {
            var now = GroupsOf(worksheet, block);

            if (!string.Equals(groups, now, StringComparison.Ordinal))
            {
                // First mismatching cell: the column - by position in the fingerprint.
                for (var i = 0; i < now.Length / CalculatedCellFingerprint.Width; i++)
                {
                    if (i * CalculatedCellFingerprint.Width + CalculatedCellFingerprint.Width > groups.Length
                        || string.CompareOrdinal(groups, i * CalculatedCellFingerprint.Width, now, i * CalculatedCellFingerprint.Width, CalculatedCellFingerprint.Width) != 0)
                    {
                        var column = block.Columns[i % block.Columns.Count];
                        var row = block.HeaderRow - block.GroupRows.Value + (i / block.Columns.Count);
                        return (null, column.Code, worksheet.Cell(row, column.Number).Address.ToString() ?? string.Empty);
                    }
                }

                return (null, block.Columns[0].Code, worksheet.Cell(block.HeaderRow - block.GroupRows.Value, block.Columns[0].Number).Address.ToString() ?? string.Empty);
            }
        }

        var labelColumn = LabelColumn(block);

        foreach (var row in block.Rows)
        {
            if (row.Label is { } label)
            {
                var cell = worksheet.Cell(row.Number, labelColumn);

                if (!string.Equals(label, CalculatedCellFingerprint.Of(cell), StringComparison.Ordinal))
                {
                    return (row.RowKey, null, cell.Address.ToString() ?? string.Empty);
                }
            }
        }

        return PermutedRow(worksheet, block);
    }

    /// <summary>Fingerprint of the group-row cells: row by row top to bottom, one cell per block column.</summary>
    private static string GroupsOf(IXLWorksheet worksheet, ExcelTableBlock block)
    {
        var builder = new System.Text.StringBuilder();

        for (var row = block.HeaderRow - (block.GroupRows ?? 0); row < block.HeaderRow; row++)
        {
            foreach (var column in block.Columns)
            {
                builder.Append(CalculatedCellFingerprint.Of(worksheet.Cell(row, column.Number)));
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// V7-01: the first row of a value-permutation cycle among rows whose entered cells
    /// were changed after export; <c>null</c> - no cycle (or no cell fingerprints).
    /// </summary>
    private static (string? RowKey, string? ColumnCode, string Address)? PermutedRow(
        IXLWorksheet worksheet, ExcelTableBlock block)
    {
        var firstEntered = block.Columns.FirstOrDefault(c => !c.IsCalculated);

        if (firstEntered is null)
        {
            return null;
        }

        var changed = new List<(ExcelRowRef Row, string Stored, string Now)>();

        foreach (var row in block.Rows)
        {
            if (row.Cells is { } stored
                && EnteredCellFingerprint.OfRow(worksheet, block.Columns, row.Number) is { } now
                && !string.Equals(stored, now, StringComparison.Ordinal))
            {
                changed.Add((row, stored, now));
            }
        }

        if (changed.Count < 2)
        {
            return null;
        }

        // Edge i → j: row i now has what row j had at export (j ≠ i, because in i
        // the workbook ≠ export). A cycle in this graph - the values were permuted.
        var byStored = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (var i = 0; i < changed.Count; i++)
        {
            if (!byStored.TryGetValue(changed[i].Stored, out var bucket))
            {
                bucket = [];
                byStored[changed[i].Stored] = bucket;
            }

            bucket.Add(i);
        }

        var empty = new List<int>();
        var state = new byte[changed.Count]; // 0 - not visited, 1 - on the stack, 2 - done.

        for (var start = 0; start < changed.Count; start++)
        {
            if (state[start] != 0)
            {
                continue;
            }

            // Iterative DFS: the graph depth is the number of table rows, recursion is unnecessary here.
            var stack = new Stack<(int Node, int Edge)>();
            stack.Push((start, 0));
            state[start] = 1;

            while (stack.Count > 0)
            {
                var (node, edge) = stack.Pop();
                var targets = byStored.GetValueOrDefault(changed[node].Now) ?? empty;

                if (edge < targets.Count)
                {
                    stack.Push((node, edge + 1));
                    var next = targets[edge];

                    if (state[next] == 1)
                    {
                        var row = changed[next].Row;
                        return (row.RowKey, null,
                            worksheet.Cell(row.Number, firstEntered.Number).Address.ToString() ?? string.Empty);
                    }

                    if (state[next] == 0)
                    {
                        state[next] = 1;
                        stack.Push((next, 0));
                    }
                }
                else
                {
                    state[node] = 2;
                }
            }
        }

        return null;
    }
}
