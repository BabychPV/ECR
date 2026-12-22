// src/Ecr.Application/Documents/SeenCellValue.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// Whether the value a user had on screen (<see cref="Dto.PatchCell.Expected"/>) is the value stored now.
/// </summary>
/// <remarks>
/// Compared by the stored type, not as text: the client sends either what the slice gave (a decimal at the storage scale,
/// a date with a time) or what the user typed himself and the server has accepted since (<c>5</c>, <c>2026-09-15</c>). The
/// second form is read by the very reader that stored it, so an own save is never taken for somebody else's.
/// </remarks>
public static class SeenCellValue
{
    /// <summary>Compares the value seen with the value stored.</summary>
    /// <param name="seen">Raw value from the request; <c>null</c> - the cell was empty.</param>
    /// <param name="stored">Stored value; <c>null</c> - there is no cell.</param>
    /// <param name="column">Column of the cell.</param>
    /// <param name="culture">Culture the user types numbers in.</param>
    /// <returns><c>true</c> - nobody has changed what the user saw.</returns>
    public static bool Matches(object? seen, CellValueData? stored, ColumnDef column, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(column);

        var raw = CellValueReader.Normalize(seen);
        var storedIsEmpty = stored is null || stored.IsEmptyOrBlank();
        if (raw is null || (raw is string blank && string.IsNullOrWhiteSpace(blank)))
        {
            return storedIsEmpty;
        }

        if (storedIsEmpty)
        {
            return false;
        }

        // A text the column type does not take today (a text result of a formula, a type changed since): as it is.
        if (stored!.ValueString is { } text && raw is string seenText)
        {
            return string.Equals(text, seenText, StringComparison.Ordinal);
        }

        try
        {
            return Same(CellValueReader.ReadManualOverride(raw, column, culture), stored);
        }
        catch (BusinessRuleException)
        {
            // Not a value of this column at all, so not the stored one either.
            return false;
        }
    }

    /// <summary>The same value: "no cell" and "explicitly empty" are one thing, who computed it does not matter.</summary>
    public static bool Same(CellValueData? left, CellValueData? right)
    {
        var leftIsEmpty = left is null || left.IsEmptyOrBlank();
        var rightIsEmpty = right is null || right.IsEmptyOrBlank();

        return leftIsEmpty || rightIsEmpty
            ? leftIsEmpty == rightIsEmpty
            : left! with { IsCalculated = false } == right! with { IsCalculated = false };
    }
}
