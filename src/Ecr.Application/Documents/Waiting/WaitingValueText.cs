// src/Ecr.Application/Documents/Waiting/WaitingValueText.cs
using System.Globalization;

namespace Ecr.Application.Documents.Waiting;

/// <summary>A value of a source as the text that is stored while it waits: the same value always gives the same text.</summary>
/// <remarks>The culture and the name of a registry entry are the reader's: here a number is invariant and an entry is its number.</remarks>
public static class WaitingValueText
{
    /// <summary>The text; <c>null</c> — the source clears the cell.</summary>
    /// <param name="value">Value.</param>
    public static string? Of(object? value)
        => value switch
        {
            null => null,

            // Without the zeros at the end: 1.50 of one run and 1.5 of the next are one value.
            decimal number => number.ToString("0.############################", CultureInfo.InvariantCulture),
            DateTime date => date.ToString("yyyy-MM-ddTHH:mm:ss.FFF", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
}
