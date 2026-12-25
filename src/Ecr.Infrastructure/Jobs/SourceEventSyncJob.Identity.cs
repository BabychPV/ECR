// src/Ecr.Infrastructure/Jobs/SourceEventSyncJob.Identity.cs
using System.Globalization;
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-source-event-identifier: an event keeps its one row when the source gives it a new identifier and then moves it to another template
/// of the same table, and two events that the key "start + equipment" cannot tell apart do not stop the others.
/// </summary>
public sealed partial class SourceEventSyncJob
{
    /// <summary>
    /// Links of the other mappings of this table (same document, same source) to the events this run has no link for. An event that such a
    /// mapping has a row for keeps that row: this mapping gets a link to it before the plan is made. Without it the row key would be built
    /// from the present identifier, and an event that was given a new one would get a second row.
    /// </summary>
    /// <remarks>
    /// One command, and only when there is something to ask; one more to save when a row is taken over. The link of the other mapping stays:
    /// its own run lets go of it (<see cref="HandOver"/>).
    /// </remarks>
    /// <param name="map">Mapping of this run.</param>
    /// <param name="events">Events this mapping leads.</param>
    /// <param name="otherIds">Identifiers read from the sibling templates.</param>
    /// <param name="instances">Table instance of each period: a row anywhere else is not a row of this mapping.</param>
    /// <param name="links">Links of the mapping; the new ones are added.</param>
    /// <param name="linkByEventId">The same links by identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Links with a row of the other mappings, to the events asked for.</returns>
    private async Task<IReadOnlyList<SourceEventLink>> TakeOverRowsAsync(
        SourceEventMap map,
        IReadOnlyList<SourceEvent> events,
        HashSet<string> otherIds,
        Dictionary<int, long> instances,
        List<SourceEventLink> links,
        Dictionary<string, SourceEventLink> linkByEventId,
        CancellationToken ct)
    {
        var accepted = SourceEventSyncPlanner.AcceptedIds(events, map.FilterAttribute, map.FilterScope, map.FilterValue);
        List<string> asked =
        [
            .. accepted.Where(id => !linkByEventId.ContainsKey(id)),
            .. links.Where(l => IsRekeyed(l) && otherIds.Contains(l.SourceEventId) && !accepted.Contains(l.SourceEventId)).Select(l => l.SourceEventId),
        ];
        if (asked.Count == 0)
        {
            return [];
        }

        var (mapId, entityId, documentId, tableDefId) = (map.Id, map.SourceEntityId, map.DocumentId, map.TableDefId);
        var elsewhere = await (
                from l in db.SourceEventLinks.AsNoTracking()
                join m in db.SourceEventMaps.AsNoTracking() on l.SourceEventMapId equals m.Id
                join e in db.SourceEntities.AsNoTracking() on m.SourceEntityId equals e.Id
                where m.Id != mapId && m.DocumentId == documentId && m.TableDefId == tableDefId
                      && l.TableInstanceId != null && asked.Contains(l.SourceEventId)
                      && db.SourceEntities.Any(own => own.Id == entityId && own.DataSourceId == e.DataSourceId)
                orderby l.Id
                select l)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var taken = false;
        foreach (var link in elsewhere)
        {
            // The oldest link wins; the row must lie where this mapping would write the event.
            if (!accepted.Contains(link.SourceEventId)
                || linkByEventId.ContainsKey(link.SourceEventId)
                || !instances.TryGetValue(link.PeriodKey!.Value, out var instance)
                || instance != link.TableInstanceId)
            {
                continue;
            }

            var own = SourceEventLink.TakenOver(map.Id, link);
            db.SourceEventLinks.Add(own);
            links.Add(own);
            linkByEventId[own.SourceEventId] = own;
            taken = true;
        }

        if (taken)
        {
            // Saved at once: writing the rows may clear the tracker (L3-03), and a link that is lost there would mean a second row again.
            SeparateSharedKeys(map, links, periods: null, report: null);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return elsewhere;
    }

    /// <summary>
    /// Whether the link of an event that a sibling template returns now may go. The row key of a re-keyed event cannot be built from its
    /// identifier: the link is all that leads to the row, so it stays until the other mapping has a link of its own.
    /// </summary>
    /// <param name="map">Mapping of this run.</param>
    /// <param name="link">Its link to the event.</param>
    /// <param name="elsewhere">Links of the other mappings (<see cref="TakeOverRowsAsync"/>).</param>
    /// <param name="report">Events for the journal: the other mapping may have made a row of its own before.</param>
    /// <returns><c>true</c>: the link may be removed, the row stays.</returns>
    private static bool HandOver(
        SourceEventMap map, SourceEventLink link, IReadOnlyList<SourceEventLink> elsewhere, List<CoverageEvent> report)
    {
        if (!IsRekeyed(link))
        {
            return true;
        }

        var next = elsewhere.FirstOrDefault(l => string.Equals(l.SourceEventId, link.SourceEventId, StringComparison.OrdinalIgnoreCase));
        if (next is null)
        {
            return false;
        }

        if (next.TableInstanceId != link.TableInstanceId || !string.Equals(next.RowKey, link.RowKey, StringComparison.OrdinalIgnoreCase))
        {
            report.Add(new CoverageEvent(
                map.SourceEntityId,
                new PeriodKey(link.PeriodKey!.Value),
                CollectionCoverage.SourceDataRefused,
                CoverageDetails.EventTwoRows(link.EventName, link.SourceEventId, link.RowKey!, next.RowKey!)));
        }

        return true;
    }

    /// <summary>
    /// The unique key "start + equipment" (<c>UX_SEL_NaturalKey</c>) before the links are saved: a link that moves onto a key another link
    /// has, or still has in the database, gives up its equipment and is recognised by its identifier only. The link that was there first
    /// keeps the key. The next run fills the equipment again as soon as the key is free (<c>ElementToStore</c> of the planner).
    /// </summary>
    /// <param name="map">Mapping of the links.</param>
    /// <param name="links">All links of the mapping that are left.</param>
    /// <param name="periods">Periods of the project; with <paramref name="report"/>.</param>
    /// <param name="report">Events for the journal; <c>null</c>: nothing to report.</param>
    private void SeparateSharedKeys(
        SourceEventMap map, List<SourceEventLink> links, List<SourceEventPeriod>? periods, List<CoverageEvent>? report)
    {
        var stored = new Dictionary<(long Millisecond, string Element), SourceEventLink>();
        foreach (var link in links)
        {
            var entry = db.Entry(link);
            if (entry.State is EntityState.Unchanged or EntityState.Modified && entry.Property(l => l.PrimaryElement).OriginalValue is { } element)
            {
                foreach (var key in KeysOf(entry.Property(l => l.StartUtc).OriginalValue, element))
                {
                    stored.TryAdd(key, link);
                }
            }
        }

        var claimed = new Dictionary<(long Millisecond, string Element), SourceEventLink>();
        foreach (var link in links)
        {
            if (link.PrimaryElement is not { } element)
            {
                continue;
            }

            var keys = KeysOf(link.StartUtc, element);
            var other = keys
                .SelectMany(k => new[] { stored.GetValueOrDefault(k), claimed.GetValueOrDefault(k) })
                .FirstOrDefault(l => l is not null && !ReferenceEquals(l, link));
            if (other is null)
            {
                foreach (var key in keys)
                {
                    claimed[key] = link;
                }

                continue;
            }

            link.ForgetElement();

            // The other one has moved away in this run too: nothing to tell, the next run fills the equipment again.
            if (report is null || !KeysOf(other.StartUtc, other.PrimaryElement ?? element).Intersect(keys).Any())
            {
                continue;
            }

            var period = link.PeriodKey ?? other.PeriodKey ?? SourceEventPeriods.Locate(link.StartUtc, periods ?? [])?.PeriodKey;
            if (period is { } periodKey)
            {
                report.Add(new CoverageEvent(
                    map.SourceEntityId,
                    new PeriodKey(periodKey),
                    CollectionCoverage.SourceDataRefused,
                    CoverageDetails.EventsSameStart(
                        (link.EventName, link.SourceEventId),
                        (other.EventName, other.SourceEventId),
                        link.StartUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                        element)));
            }
        }
    }

    /// <summary>
    /// Keys of a start in the database (<c>datetime2(3)</c>): cut to the millisecond and rounded to it, so that the check holds whichever of
    /// the two the driver does.
    /// </summary>
    private static (long Millisecond, string Element)[] KeysOf(DateTime startUtc, string element)
    {
        var cut = startUtc.Ticks / TimeSpan.TicksPerMillisecond;
        var rounded = SourceEventSyncPlanner.RoundToMillisecond(startUtc).Ticks / TimeSpan.TicksPerMillisecond;
        return cut == rounded ? [(cut, element)] : [(cut, element), (rounded, element)];
    }

    /// <summary>The event was given a new identifier after its row was made: the row key is that of an earlier one.</summary>
    private static bool IsRekeyed(SourceEventLink link)
        => link.RowKey is { } rowKey
           && !string.Equals(rowKey, IntegrationRowUpsert.EventRowKey(link.SourceEventId), StringComparison.OrdinalIgnoreCase);
}
