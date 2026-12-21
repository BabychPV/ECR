using System.Globalization;
using System.Text;
using ClosedXML.Excel;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Fingerprint of the calculated cells of a workbook row at export time (import P3).
/// </summary>
/// <remarks>
/// ⛔ Why. A calculated cell that differs from the system's current value
/// is rejected (<c>ECR-CELL-4221</c>), but there are two causes, and they tell
/// the person opposite things: "you changed a number the system calculates" - put it back;
/// "the system recalculated the cell after export" - the workbook is stale,
/// export it again. Without what was in the cell at EXPORT time they cannot
/// be told apart: both look like "the file differs from the database". So export
/// puts a fingerprint of every calculated cell of the row into the workbook map, and import
/// compares it with what is in the workbook now: match - the workbook was not touched, the
/// system changed; mismatch - the user changed it.
///
/// ⚠ The fingerprint is 16 bits per cell (4 hex characters), not the value itself: the workbook
/// map for 91 tables already reaches hundreds of kilobytes (<see cref="ExcelWorkbookMap.ChunkSize"/>),
/// and values of read-only columns can be long texts. The price of a collision is
/// only the wording of the reason (a rejection stays a rejection), so 1/65 536 is
/// acceptable here.
/// </remarks>
public static class CalculatedCellFingerprint
{
    /// <summary>Length of one cell's fingerprint in a map row.</summary>
    public const int Width = 4;

    /// <summary>
    /// Row fingerprint: fingerprints of the block's calculated (per the map) columns in their order;
    /// <c>null</c> - the block has no calculated columns.
    /// </summary>
    /// <param name="worksheet">Workbook worksheet.</param>
    /// <param name="columns">Block columns from the map.</param>
    /// <param name="rowNumber">Row number in the workbook.</param>
    public static string? OfRow(IXLWorksheet worksheet, IReadOnlyList<ExcelColumnRef> columns, int rowNumber)
    {
        ArgumentNullException.ThrowIfNull(worksheet);
        ArgumentNullException.ThrowIfNull(columns);

        StringBuilder? builder = null;

        foreach (var column in columns)
        {
            if (!column.IsCalculated)
            {
                continue;
            }

            builder ??= new StringBuilder();
            builder.Append(Of(worksheet.Cell(rowNumber, column.Number)));
        }

        return builder?.ToString();
    }

    /// <summary>
    /// Whether the workbook cell matches the export fingerprint.
    /// </summary>
    /// <param name="row">Map row.</param>
    /// <param name="columns">Block columns from the map.</param>
    /// <param name="column">Cell column.</param>
    /// <param name="cell">Workbook cell.</param>
    /// <returns>
    /// <c>true</c> - the workbook holds what export put there; <c>false</c> - changed
    /// or there is no fingerprint (workbook predates this change, the column became calculated
    /// after export): then the reason stays the former one - "changed".
    /// </returns>
    public static bool Unchanged(
        ExcelRowRef row, IReadOnlyList<ExcelColumnRef> columns, ExcelColumnRef column, IXLCell cell)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(cell);

        if (row.Calc is not { } stored || !column.IsCalculated)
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

            if (candidate.IsCalculated)
            {
                index++;
            }
        }

        var offset = index * Width;

        return offset + Width <= stored.Length
               && string.CompareOrdinal(stored, offset, Of(cell), 0, Width) == 0;
    }

    /// <summary>Fingerprint of one cell.</summary>
    /// <remarks>
    /// ⚠ A formula gives a constant fingerprint, not a fingerprint of the formula text: import skips a formula in
    /// a calculated column anyway, and a value in its place is
    /// always a user edit.
    /// </remarks>
    public static string Of(IXLCell cell)
    {
        ArgumentNullException.ThrowIfNull(cell);

        return Hash(Canonical(cell));
    }

    /// <summary>
    /// Canonical cell text from which fingerprints are computed - both for calculated
    /// cells (here) and entered ones (<see cref="EnteredCellFingerprint"/>, AN-118).
    /// </summary>
    /// <remarks>
    /// ⚠ One rule for both fingerprints: "what counts as the same cell
    /// content" must not diverge between them.
    /// </remarks>
    internal static string Canonical(IXLCell cell)
    {
        if (cell.HasFormula)
        {
            return "f:";
        }

        var value = cell.Value;

        return value.Type switch
        {
            XLDataType.Blank => "b:",
            XLDataType.Number => "n:" + value.GetNumber().ToString("R", CultureInfo.InvariantCulture),
            XLDataType.Boolean => "l:" + (value.GetBoolean() ? "1" : "0"),
            XLDataType.DateTime => "d:" + value.GetDateTime().ToString("O", CultureInfo.InvariantCulture),
            XLDataType.TimeSpan => "t:" + value.GetTimeSpan().ToString("c", CultureInfo.InvariantCulture),
            XLDataType.Text => TextOrBlank(value.GetText()),
            _ => "x:" + value.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Text of only spaces is the same as empty: import reads it that way too.
    /// </summary>
    private static string TextOrBlank(string text) => string.IsNullOrWhiteSpace(text) ? "b:" : "s:" + text;

    /// <summary>FNV-1a 32 bits, folded to 16 - 4 hex characters.</summary>
    private static string Hash(string text)
    {
        var hash = 2166136261u;

        foreach (var symbol in text)
        {
            hash ^= symbol;
            hash *= 16777619u;
        }

        var folded = (hash >> 16) ^ (hash & 0xFFFF);

        return folded.ToString("x4", CultureInfo.InvariantCulture);
    }
}
