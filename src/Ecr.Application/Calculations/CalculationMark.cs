// src/Ecr.Application/Calculations/CalculationMark.cs
using System.Globalization;

namespace Ecr.Application.Calculations;

/// <summary>
/// Which calculation wrote a formula cell: <c>aud.CellChange.CorrelationId</c> of such a record. A calculation counts from its start and writes its
/// records later, so by time alone they look like changes made after it.
/// </summary>
/// <remarks>
/// Its start and not its number: a run that is replaced is deleted, and what an approval keeps is the start (<c>OutOfDateFacts.CalculatedAt</c>).
/// The months of a year calculated in one go share their start, so the month is written too: a later month was not calculated yet when an
/// earlier one read it. A record without the mark is of no calculation, or from before the marks.
/// </remarks>
public static class CalculationMark
{
    /// <summary>The beginning of the mark; then the six digits of the month, a colon and the start.</summary>
    public const string Head = "calc:";

    /// <summary>The mark.</summary>
    /// <param name="periodKey">Month that was calculated.</param>
    /// <param name="startedAt">Start of the calculation, UTC.</param>
    public static string Of(int periodKey, DateTime startedAt)
        => string.Create(CultureInfo.InvariantCulture, $"{Head}{periodKey:D6}:{startedAt:yyyy-MM-ddTHH:mm:ss.fff}");
}
