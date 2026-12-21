using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// Plans catch-up of missed intervals based on the coverage log.
/// </summary>
/// <remarks>
/// <c>Watermark</c> in the schedule is an **optimization, not state** (ER-I-03): losing
/// it must not cost data, so the real source of truth is
/// <c>itg.CollectionCoverage</c>.
/// </remarks>
public sealed class CatchUpPlanner(ICollectionStore store, IClock clock)
{
    /// <summary>How many gaps are worth returning at once; the limit is shared with <see cref="GapFinder"/>.</summary>
    public const int MaxGaps = GapFinder.MaxGaps;

    /// <summary>Finds uncovered intervals within the lookback period.</summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="notBefore">Lower bound of the scan; we do not look further back.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Gaps starting from the oldest: old ones are closed first.</returns>
    public async Task<IReadOnlyList<(DateTime From, DateTime To)>> PlanAsync(
        int sourceEntityId, DateTime notBefore, CancellationToken ct)
    {
        var covered = await store
            .GetCoverageAsync(sourceEntityId, notBefore, ct)
            .ConfigureAwait(false);

        // ⚠ The upper bound is "now", not the end of the day. A gap "until the end of
        // today" would always exist, and catch-up would chase the source
        // for data that does not exist yet.
        return FindGaps(covered, notBefore, clock.UtcNow);
    }

    /// <summary>
    /// Complement of coverage to a contiguous interval.
    /// </summary>
    /// <param name="covered">Covered intervals in any order.</param>
    /// <param name="from">Start of the scan.</param>
    /// <param name="to">End of the scan.</param>
    /// <remarks>
    /// ⚠ Delegates to <see cref="GapFinder"/>, which lives in <c>Ecr.Application</c>.
    /// The same question - "what is a hole" - is asked by the sources screen, which is built by
    /// <c>Ecr.Infrastructure</c>; the projects are siblings, and without a shared place a second
    /// implementation would appear here, silently diverging from this one
    /// (`A7-03`).
    /// </remarks>
    public static IReadOnlyList<(DateTime From, DateTime To)> FindGaps(
        IReadOnlyList<TimeInterval> covered, DateTime from, DateTime to)
        => GapFinder.Find(covered, from, to);
}
