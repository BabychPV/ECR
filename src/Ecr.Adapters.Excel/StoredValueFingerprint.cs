using System.Globalization;
using Ecr.Domain.ValueObjects;

namespace Ecr.Adapters.Excel;

/// <summary>
/// What the cells kept in the row of another period held in the DATABASE at export time (<see cref="ExcelRowRef.Stored"/>,
/// columns with <see cref="ExcelColumnRef.OtherPeriod"/>).
/// </summary>
/// <remarks>
/// The row version in the map (<see cref="ExcelRowRef.Version"/>) says nothing about such a cell; this tells whether it has
/// changed since the export. <see cref="EnteredCellFingerprint"/> answers another question - whether the person changed the
/// cell in the workbook.
/// </remarks>
public static class StoredValueFingerprint
{
    /// <summary>Fingerprint of a row; <c>null</c> - every cell lies in the row itself.</summary>
    /// <param name="columns">Block columns.</param>
    /// <param name="stored">Values of the row by column.</param>
    public static string? OfRow(IReadOnlyList<ExcelColumnRef> columns, IReadOnlyDictionary<int, CellValueData> stored)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(stored);

        var text = string.Concat(
            columns.Where(c => c.OtherPeriod == true).Select(c => Of(stored.GetValueOrDefault(c.ColumnDefId))));

        return text.Length == 0 ? null : text;
    }

    /// <summary>Whether somebody has entered another value into the cell since the export.</summary>
    /// <param name="row">Map row.</param>
    /// <param name="columns">Block columns.</param>
    /// <param name="column">Column of the cell.</param>
    /// <param name="current">Value stored now; <c>null</c> - no value.</param>
    /// <returns>
    /// <c>false</c> also when the system has computed the value (nobody's work is lost), and when the workbook has no
    /// fingerprint: then the value the preview shows is the one to compare with.
    /// </returns>
    public static bool Changed(
        ExcelRowRef row, IReadOnlyList<ExcelColumnRef> columns, ExcelColumnRef column, CellValueData? current)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(column);

        if (row.Stored is not { } stored || column.OtherPeriod != true || current is { IsCalculated: true })
        {
            return false;
        }

        var offset = EnteredCellFingerprint.Width
                     * columns.TakeWhile(c => c.Number != column.Number).Count(c => c.OtherPeriod == true);

        return offset + EnteredCellFingerprint.Width <= stored.Length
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
