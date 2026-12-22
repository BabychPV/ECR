namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Since when a month of a document stands calculated in full. The one place for it: a run of one sheet, or one that left approved sheets
/// out, says nothing about the rest of the month.
/// </summary>
internal static class FullCalculation
{
    /// <summary>The moment as SQL.</summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c> in the statement: the current run of the month.</param>
    public static string Since(string run) => $"{run}.StartedAt";
}
