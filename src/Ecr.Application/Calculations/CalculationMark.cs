// src/Ecr.Application/Calculations/CalculationMark.cs
namespace Ecr.Application.Calculations;

/// <summary>
/// Which calculation wrote a formula cell: <c>aud.CellChange.CorrelationId</c> of such a record. A calculation counts from its start and writes its
/// records later, so by time alone they look like changes made after it.
/// </summary>
/// <remarks>
/// Its start and not its number: a run that is replaced is deleted, and what an approval keeps is the start (<c>OutOfDateFacts.CalculatedAt</c>).
/// The months of a year calculated in one go share their start, so the month is written too: a later month was not calculated yet when an
/// earlier one read it. Not the year: a calculation writes only into the year of its month. A record without the mark is of no calculation, or from
/// before the marks.
/// <para>⛔ It stands in the record of every cell that is written, two bytes a character: ten characters, compared as they are, never taken apart.</para>
/// </remarks>
public static class CalculationMark
{
    /// <summary>What a mark looks like, for <c>LIKE</c>: the sign, then <see cref="MonthOf"/> and <see cref="StartOf"/>.</summary>
    public const string Pattern = "#_________";

    private const string Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const int StartLength = 8;

    /// <summary>Milliseconds that eight digits can tell: 89 years. After that they begin again; nothing is compared over such a time.</summary>
    private const long Range = 36L * 36 * 36 * 36 * 36 * 36 * 36 * 36;

    private static readonly long FirstTick = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    /// <summary>The mark.</summary>
    /// <param name="periodKey">Month that was calculated.</param>
    /// <param name="startedAt">Start of the calculation, UTC.</param>
    public static string Of(int periodKey, DateTime startedAt) => $"#{MonthOf(periodKey)}{StartOf(startedAt)}";

    /// <summary>The month of the year as one digit, <c>1</c> to <c>C</c>: a later month is greater, letter by letter.</summary>
    /// <param name="periodKey">Month.</param>
    public static string MonthOf(int periodKey) => Digits[periodKey % 100].ToString();

    /// <summary>A moment, exact to the millisecond, as eight digits: a later one is greater, letter by letter.</summary>
    /// <param name="at">The moment, UTC.</param>
    /// <param name="milliseconds">Added to it.</param>
    public static string StartOf(DateTime at, int milliseconds = 0)
    {
        var left = ((at.Ticks - FirstTick) / TimeSpan.TicksPerMillisecond) + milliseconds;
        left = ((left % Range) + Range) % Range;
        Span<char> text = stackalloc char[StartLength];
        for (var i = text.Length - 1; i >= 0; i--)
        {
            text[i] = Digits[(int)(left % Digits.Length)];
            left /= Digits.Length;
        }

        return text.ToString();
    }
}
