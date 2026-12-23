using System.Globalization;
using ClosedXML.Excel;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Fingerprint of ENTERED (not calculated) cells of a workbook row at export time
/// (AN-118, R1-01, HU-14 Q2 - "only changed cells").
/// </summary>
/// <remarks>
/// ⛔ Why. The conflict "row changed after export" (D1-02, D-338) is determined by the
/// ROW version, and any row write raises it - including integration into a
/// neighbouring column. Without what was in the cell at EXPORT time, the preview
/// could not tell "a person typed X" from "X stayed in the workbook from export", and
/// a row overwrite (AN-114) returned the stale value into cells the person
/// did not touch, and even pinned them as human (<c>ImportOverwrite</c> in
/// <c>HumanOriginsSql</c> → <c>KeepManual</c>). Now export puts a fingerprint of
/// every entered cell of the row into the map (<see cref="ExcelRowRef.Cells"/>), and the
/// preview, in a row with a version conflict, takes only cells where "workbook ≠ export".
///
/// ⚠ 32 bits (8 hex characters) per cell, not 16 as in
/// <see cref="CalculatedCellFingerprint"/>: there a collision only changes the
/// wording of a rejection, but here it means "the person did not touch this cell", i.e. their edit
/// in a conflicting row would be silently omitted by the preview. 1/2³² per edit is
/// acceptable; 1/65 536 is not.
///
/// ⚠ A representation mismatch (Excel stored the cell differently from how export put it)
/// yields "changed" - the former conflict behaviour, not a loss: an error
/// is possible only in the safe direction.
/// </remarks>
public static class EnteredCellFingerprint
{
    /// <summary>Length of one cell's fingerprint in a map row.</summary>
    public const int Width = 8;

    /// <summary>
    /// Row fingerprint: fingerprints of the block's entered (per the map - not calculated) columns
    /// in their order; <c>null</c> - the block has no entered columns.
    /// </summary>
    /// <param name="worksheet">Workbook worksheet.</param>
    /// <param name="columns">Block columns from the map.</param>
    /// <param name="rowNumber">Row number in the workbook.</param>
    public static string? OfRow(IXLWorksheet worksheet, IReadOnlyList<ExcelColumnRef> columns, int rowNumber)
    {
        ArgumentNullException.ThrowIfNull(worksheet);
        ArgumentNullException.ThrowIfNull(columns);

        System.Text.StringBuilder? builder = null;

        foreach (var column in columns)
        {
            if (column.IsCalculated)
            {
                continue;
            }

            builder ??= new System.Text.StringBuilder();
            builder.Append(Of(worksheet.Cell(rowNumber, column.Number)));
        }

        return builder?.ToString();
    }

    /// <summary>
    /// Whether the workbook cell holds what export put there.
    /// </summary>
    /// <param name="row">Map row.</param>
    /// <param name="columns">Block columns from the map.</param>
    /// <param name="column">Cell column.</param>
    /// <param name="cell">Workbook cell.</param>
    /// <returns>
    /// <c>true</c> - the workbook was not changed in this cell; <c>false</c> - changed
    /// or there is no fingerprint (workbook predates AN-118, the column was calculated at
    /// export): then the cell is considered changed - the former behaviour.
    /// </returns>
    public static bool Unchanged(
        ExcelRowRef row, IReadOnlyList<ExcelColumnRef> columns, ExcelColumnRef column, IXLCell cell)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(cell);

        if (row.Cells is not { } stored || column.IsCalculated)
        {
            return false;
        }

        var index = 0;
        foreach (var candidate in columns)
        {
            if (candidate.Number == column.Number)
            {
                break;
            }

            if (!candidate.IsCalculated)
            {
                index++;
            }
        }

        var offset = index * Width;

        return offset + Width <= stored.Length
               && string.CompareOrdinal(stored, offset, Of(cell), 0, Width) == 0;
    }

    /// <summary>Fingerprint of one cell: FNV-1a 32 bits of the canonical text, 8 hex characters.</summary>
    public static string Of(IXLCell cell)
    {
        ArgumentNullException.ThrowIfNull(cell);

        return Of(CalculatedCellFingerprint.Canonical(cell));
    }

    /// <summary>The same fingerprint of a ready canonical text.</summary>
    internal static string Of(string canonical)
    {
        var hash = 2166136261u;

        foreach (var symbol in canonical)
        {
            hash ^= symbol;
            hash *= 16777619u;
        }

        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }
}
