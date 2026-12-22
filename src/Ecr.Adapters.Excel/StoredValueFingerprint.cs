using System.Globalization;
using Ecr.Domain.ValueObjects;

namespace Ecr.Adapters.Excel;

/// <summary>
/// What the cells of a workbook row held in the DATABASE at export time (<see cref="ExcelRowRef.Stored"/>).
/// </summary>
/// <remarks>
/// In a table with months in columns a cell may be kept in the row of another month, and the row version in the map
/// (<see cref="ExcelRowRef.Version"/>) says nothing about it. This tells whether such a cell has changed since the export.
/// <see cref="EnteredCellFingerprint"/> answers another question - whether the person changed it in the workbook.
/// </remarks>
public static class StoredValueFingerprint
{
    /// <summary>Fingerprint of a row: of every block column, in their order.</summary>
    /// <param name="columnDefIds">Block columns.</param>
    /// <param name="stored">Values of the row by column.</param>
    public static string OfRow(IEnumerable<int> columnDefIds, IReadOnlyDictionary<int, CellValueData> stored)
    {
        ArgumentNullException.ThrowIfNull(columnDefIds);
        ArgumentNullException.ThrowIfNull(stored);

        return string.Concat(columnDefIds.Select(id => Of(stored.GetValueOrDefault(id))));
    }

    /// <summary>Whether somebody has entered another value into the cell since the export.</summary>
    /// <param name="row">Map row.</param>
    /// <param name="columnIndex">Position of the column in the block.</param>
    /// <param name="current">Value stored now; <c>null</c> - no value.</param>
    /// <returns>
    /// <c>false</c> also when the system has computed the value (nobody's work is lost), and when the workbook has no
    /// fingerprint: then the value the preview shows is the one to compare with.
    /// </returns>
    public static bool Changed(ExcelRowRef row, int columnIndex, CellValueData? current)
    {
        ArgumentNullException.ThrowIfNull(row);

        var offset = columnIndex * EnteredCellFingerprint.Width;

        return row.Stored is { } stored
               && current is not { IsCalculated: true }
               && offset + EnteredCellFingerprint.Width <= stored.Length
               && string.CompareOrdinal(stored, offset, Of(current), 0, EnteredCellFingerprint.Width) != 0;
    }

    private static string Of(CellValueData? value) => EnteredCellFingerprint.Of(Canonical(value));

    /// <summary>"No cell" and "explicitly empty" are one thing, as for the write (<c>SeenCellValue.Same</c>).</summary>
    private static string Canonical(CellValueData? value)
        => value is null || value.IsEmptyOrBlank()
            ? string.Empty
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{value.ValueNumeric:G29}|{value.ValueDate?.Ticks}|{value.ValueBool}|{value.ValueRegistryEntryId}|{value.ValueUnitId}|{value.ValueString}");
}
