// src/Ecr.Infrastructure/Jobs/ReaderPassHistory.cs
namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-year-needs-no-second-press: which passes of reader months led to a job. A pass that changes numbers is followed by the passes of the
/// months that read them; months that read each other in a circle would go on for ever.
/// </summary>
/// <remarks>
/// Every pass is kept as one number, <c>month * 10 + n</c>: "the n-th pass of this month". So the union of two lists, which is how waiting jobs
/// are merged, keeps the higher count of every month and no merge starts the count again. Where months read each other without a circle no
/// month is among those that led to its own pass, so the limit is never reached there, however long the way is.
/// </remarks>
internal static class ReaderPassHistory
{
    /// <summary>How often one month is calculated again in one chain of passes.</summary>
    /// <remarks>
    /// Three passes in one chain; chains that meet are merged; a month reached by two chains one after the other is calculated for each. So it is no
    /// limit for a press or an edit as a whole.
    /// </remarks>
    public const int Limit = 3;

    /// <summary>Whether the month may have another pass.</summary>
    public static bool Allows(int[]? history, int period) => PassesOf(history, period) < Limit;

    /// <summary>The history with one more pass of the month.</summary>
    public static int[] With(int[]? history, int period)
        => [.. (history ?? []).Append((period * 10) + PassesOf(history, period) + 1).Order()];

    /// <summary>Both histories; the higher count of every month holds.</summary>
    public static int[]? Union(int[]? one, int[]? other)
        => one is null ? other : other is null ? one : [.. one.Union(other).Order()];

    /// <summary>
    /// The order in which passes are queued: later months from the changed one on, then earlier ones back from it. A month that reads its
    /// neighbour then finds the new number, and one pass each is enough.
    /// </summary>
    public static IEnumerable<int> InOrder(IEnumerable<int> readers, int changed)
        => readers.Distinct().OrderBy(p => p < changed).ThenBy(p => p < changed ? -p : p);

    private static int PassesOf(int[]? history, int period)
        => (history ?? []).Where(h => h / 10 == period).Select(h => h % 10).DefaultIfEmpty(0).Max();
}
