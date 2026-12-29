using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits;

/// <summary>Whether a reader sees a place of a permit in a table. The one rule for "Where used" and for the numbers of documents beside it.</summary>
/// <param name="monthColumns">The columns of the records of the history in the version each month is on.</param>
internal sealed class PermitPlaceVisibility(IEnumerable<PermitMonthColumn> monthColumns)
{
    private readonly ILookup<(long DocumentId, int PeriodKey, int ColumnDefId), int> _monthColumns =
        monthColumns.ToLookup(m => (m.DocumentId, m.PeriodKey, m.ColumnDefId), m => m.HeldColumnId);

    /// <summary>
    /// Asks the limits of the document in a month. The column is that of the version the month is on, as the page of the document has it; its own when
    /// the month has no other.
    /// </summary>
    /// <param name="scope">Limits of the reader in the document.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month of the place.</param>
    /// <param name="columnDefId">Column of the place; <c>null</c> - not known.</param>
    /// <param name="tableCode">Code of its table.</param>
    /// <param name="columnCode">Code of the column.</param>
    public bool Sees(DocumentReadScope scope, long documentId, int period, int? columnDefId, string tableCode, string columnCode)
        => columnDefId is { } column && _monthColumns.Contains((documentId, period, column))
            ? _monthColumns[(documentId, period, column)].All(c => scope.CanReadColumnIn(c, tableCode, columnCode, new PeriodKey(period)))
            : scope.CanReadColumnIn(columnDefId, tableCode, columnCode, new PeriodKey(period));
}

/// <summary>In how many documents a reader finds a permit, or a permit of a type, when they open "Where used".</summary>
internal static class PermitDocumentCounts
{
    /// <summary>For permits.</summary>
    /// <param name="store">Permits in documents.</param>
    /// <param name="access">Limits of the reader.</param>
    /// <param name="profile">Reader.</param>
    /// <param name="permitIds">Permits.</param>
    /// <param name="projectIds">Projects whose documents the reader sees.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Permit to number; a permit without a document is not there.</returns>
    public static async Task<IReadOnlyDictionary<long, int>> OfPermitsAsync(
        IPermitStore store, IAccessDecisionService access, AccessProfile profile, IReadOnlyCollection<long> permitIds,
        IReadOnlyCollection<int> projectIds, CancellationToken ct)
        => DocumentSheetVisibility.HasRestrictions(profile)
            ? await CountSeenAsync(access, profile, await store.FindPlacesAsync(permitIds, projectIds, ct).ConfigureAwait(false), ct).ConfigureAwait(false)
            : await store.CountUsedInDocumentsAsync(permitIds, projectIds, ct).ConfigureAwait(false);

    /// <summary>For types, by the header registry.</summary>
    /// <param name="store">Permits in documents.</param>
    /// <param name="access">Limits of the reader.</param>
    /// <param name="profile">Reader.</param>
    /// <param name="headerRegistryDefIds">Header registries of the types.</param>
    /// <param name="projectIds">Projects whose documents the reader sees.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Header registry to number; a type without a document is not there.</returns>
    public static async Task<IReadOnlyDictionary<int, int>> OfTypesAsync(
        IPermitStore store, IAccessDecisionService access, AccessProfile profile, IReadOnlyCollection<int> headerRegistryDefIds,
        IReadOnlyCollection<int> projectIds, CancellationToken ct)
        => DocumentSheetVisibility.HasRestrictions(profile)
            ? (await CountSeenAsync(access, profile, await store.FindTypePlacesAsync(headerRegistryDefIds, projectIds, ct).ConfigureAwait(false), ct)
                .ConfigureAwait(false)).ToDictionary(n => (int)n.Key, n => n.Value)
            : await store.CountTypeUsedInDocumentsAsync(headerRegistryDefIds, projectIds, ct).ConfigureAwait(false);

    /// <summary>For the list "Where used" of one permit: those of its places the reader sees.</summary>
    /// <param name="access">Limits of the reader.</param>
    /// <param name="profile">Reader.</param>
    /// <param name="found">The places of the list.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The places, and the limits that were asked for them, by document.</returns>
    public static Task<(List<PermitPlace> Places, IReadOnlyDictionary<long, DocumentReadScope> Scopes)> SeenAsync(
        IAccessDecisionService access, AccessProfile profile, PermitPlaces found, CancellationToken ct)
        => SeenPlacesAsync(access, profile, found, every: true, ct);

    /// <summary>How many lines of the list the places are. A later permit of a row is one, in however many of its months it is seen.</summary>
    /// <param name="places">Places.</param>
    public static int UsesOf(IEnumerable<PermitPlace> places)
    {
        var all = places.ToList();
        return all.Where(p => p.SegmentId is null).Sum(p => p.Uses) + all.Select(p => p.SegmentId).OfType<int>().Distinct().Count();
    }

    /// <summary>
    /// The places the first <paramref name="take"/> lines of the list are in, so that not every place of a much used permit is sent back to the database.
    /// The order is that of <see cref="IPermitStore.FindUsagesAsync"/>: the document; the header, the cells, the history; the month, none for a later permit.
    /// </summary>
    /// <param name="places">Places the reader sees.</param>
    /// <param name="take">Lines of the list.</param>
    public static IReadOnlyCollection<PermitPlace> First(IEnumerable<PermitPlace> places, int take)
    {
        var first = new List<PermitPlace>();
        var lines = 0;
        foreach (var next in places
            .GroupBy(p => (p.DocumentId, Kind: p.IsHistory ? 2 : p.ColumnDefId is null ? 0 : 1, Month: p.SegmentId is null ? p.PeriodKey ?? 0 : 0))
            .OrderBy(g => g.Key))
        {
            if (lines >= take)
            {
                break;
            }

            first.AddRange(next);
            lines += UsesOf(next);
        }

        return first;
    }

    /// <summary>For an entry of any registry: the documents in which the reader finds it. A permit is such an entry, and the questions are the same.</summary>
    /// <param name="store">Permits in documents.</param>
    /// <param name="access">Limits of the reader.</param>
    /// <param name="profile">Reader.</param>
    /// <param name="entryId">Entry.</param>
    /// <param name="projectIds">Projects whose documents the reader sees.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> - a reader without limits finds it in all of them, and nothing was asked.</returns>
    public static async Task<IReadOnlyCollection<long>?> DocumentsOfEntryAsync(
        IPermitStore store, IAccessDecisionService access, AccessProfile profile, long entryId, IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        if (!DocumentSheetVisibility.HasRestrictions(profile))
        {
            return null;
        }

        var found = await store.FindPlacesAsync([entryId], projectIds, ct).ConfigureAwait(false);
        return [.. (await SeenDocumentsAsync(access, profile, found, ct).ConfigureAwait(false)).Select(p => p.DocumentId)];
    }

    private static async Task<Dictionary<long, int>> CountSeenAsync(
        IAccessDecisionService access, AccessProfile profile, PermitPlaces found, CancellationToken ct)
        => (await SeenDocumentsAsync(access, profile, found, ct).ConfigureAwait(false)).GroupBy(p => p.OwnerId).ToDictionary(g => g.Key, g => g.Count());

    private static async Task<HashSet<(long OwnerId, long DocumentId)>> SeenDocumentsAsync(
        IAccessDecisionService access, AccessProfile profile, PermitPlaces found, CancellationToken ct)
        => (await SeenPlacesAsync(access, profile, found, every: false, ct).ConfigureAwait(false)).Places.Select(p => (p.OwnerId, p.DocumentId)).ToHashSet();

    /// <summary>A header field is seen by everybody who sees the document; for the other places the limits of their documents are asked, all at once.</summary>
    /// <param name="access">Limits of the reader.</param>
    /// <param name="profile">Reader.</param>
    /// <param name="found">All places.</param>
    /// <param name="every"><c>false</c> - only the documents matter: a document the header names already is not asked about.</param>
    /// <param name="ct">Cancellation token.</param>
    private static async Task<(List<PermitPlace> Places, IReadOnlyDictionary<long, DocumentReadScope> Scopes)> SeenPlacesAsync(
        IAccessDecisionService access, AccessProfile profile, PermitPlaces found, bool every, CancellationToken ct)
    {
        var seen = found.Places.Where(p => p.ColumnDefId is null).ToList();
        var known = every ? [] : seen.Select(p => (p.OwnerId, p.DocumentId)).ToHashSet();
        var open = found.Places.Where(p => p.ColumnDefId is not null && !known.Contains((p.OwnerId, p.DocumentId))).ToList();
        IReadOnlyDictionary<long, DocumentReadScope> scopes = new Dictionary<long, DocumentReadScope>();
        if (open.Count > 0)
        {
            scopes = await access.ReadScopesAsync(profile, [.. open.Select(p => p.DocumentId).Distinct()], ct).ConfigureAwait(false);
            var rule = new PermitPlaceVisibility(found.MonthColumns);
            foreach (var place in open)
            {
                if (scopes.TryGetValue(place.DocumentId, out var scope)
                    && found.Columns.TryGetValue(place.ColumnDefId!.Value, out var column)
                    && rule.Sees(scope, place.DocumentId, place.PeriodKey!.Value, place.ColumnDefId, column.TableCode, column.Code))
                {
                    seen.Add(place);
                }
            }
        }

        return (seen, scopes);
    }
}
