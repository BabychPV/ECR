using Ecr.Application.Ports;

namespace Ecr.Application.Audit;

/// <summary>
/// F384: which changes of a page were made while the author worked in the document in place of its owner. The journal of cells keeps only the author; the
/// entries, ended ones too, say the rest.
/// </summary>
internal static class CellChangeStandIns
{
    /// <summary>
    /// The page with the name of that owner. The page itself says whose authors have ever had an entry for the owner of the document: without any, nothing more
    /// is read.
    /// </summary>
    /// <param name="page">Changes.</param>
    /// <param name="standIns">Entries; <c>null</c> - factories of tests, nothing is added.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<CellChangeView>> WithOwnersAsync(
        IReadOnlyList<CellChangeView> page, IOwnerStandInQuery? standIns, CancellationToken ct)
    {
        var byPeople = page.Where(ByPerson).ToList();
        if (standIns is null || byPeople.Count == 0)
        {
            return page;
        }

        var times = (await standIns.ListTimesAsync(
                [.. byPeople.Select(c => c.ChangedByUserId).Distinct()], [.. byPeople.Select(c => c.DocumentId).Distinct()], ct).ConfigureAwait(false))
            .ToLookup(t => (t.DocumentId, t.StandInUserId));
        return times.Count == 0
            ? page
            : [.. page.Select(c => ByPerson(c) && times[(c.DocumentId, c.ChangedByUserId)].FirstOrDefault(t => t.Holds(c.ChangedAt)) is { } time
                ? c with { InPlaceOfDisplayName = time.OwnerDisplayName }
                : c)];
    }

    private static bool ByPerson(CellChangeView change)
        => change.AuthorStoodIn && !string.Equals(change.Origin, Documents.CellChangeOrigins.Recalculation, StringComparison.Ordinal);
}
