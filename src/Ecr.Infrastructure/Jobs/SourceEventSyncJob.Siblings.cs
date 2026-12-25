// src/Ecr.Infrastructure/Jobs/SourceEventSyncJob.Siblings.cs
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// F105: which of several templates leads an event of a table: the first one that has an active mapping to that table whose filter accepts
/// the event. One that merely has the event leads nothing, nor does one whose filter cannot be judged because its attribute was not read:
/// it would not write the event either. When the attribute is back, it takes the row over (<see cref="TakeOverRowsAsync"/>).
/// </summary>
public sealed partial class SourceEventSyncJob
{
    /// <summary>Another template of the source, as this run has read it.</summary>
    /// <param name="Code">Its name.</param>
    /// <param name="Maps">Its active mappings to the tables of this run.</param>
    /// <param name="Events">Its root events by identifier.</param>
    /// <param name="First">It comes before the template of this run in <see cref="SourceEventTemplateOrder"/>.</param>
    /// <param name="Differs">Events that this run has read too, with other values; only of a template that does not come first.</param>
    private sealed record SiblingTemplate(
        string Code, IReadOnlyList<SourceEventMap> Maps, Dictionary<string, SourceEvent> Events, bool First, HashSet<string> Differs);

    /// <summary>What this run knows about the other templates.</summary>
    /// <param name="OtherIds">Every identifier read from them: such an event is still in the source, whoever leads it.</param>
    /// <param name="Templates">The templates, in their order.</param>
    /// <param name="Incomplete">One of them was not read, or not to the end: nothing is removed in this run.</param>
    private sealed record SiblingContext(HashSet<string> OtherIds, IReadOnlyList<SiblingTemplate> Templates, bool Incomplete)
    {
        public static SiblingContext Empty { get; } = new(new HashSet<string>(StringComparer.OrdinalIgnoreCase), [], false);
    }

    /// <summary>A template as the table of one mapping sees it.</summary>
    /// <param name="Code">Its name.</param>
    /// <param name="Maps">Its active mappings to this table; none: it does not fill the table.</param>
    /// <param name="Events">Its root events by identifier.</param>
    /// <param name="Accepted">Events that the filter of one of these mappings accepts: the template writes them.</param>
    /// <param name="Rejected">Events that the filter of each of these mappings rejects.</param>
    private sealed record TableTemplate(
        string Code, IReadOnlyList<SourceEventMap> Maps, Dictionary<string, SourceEvent> Events, HashSet<string> Accepted, HashSet<string> Rejected)
    {
        /// <summary>It does not write the event: no mapping to the table, or every filter rejects it. A filter that cannot be judged has not.</summary>
        public bool Refuses(string eventId) => Maps.Count == 0 || !Events.ContainsKey(eventId) || Rejected.Contains(eventId);

        /// <summary>The name, and the filters its mappings of the table have.</summary>
        public override string ToString()
        {
            var filters = Maps.Where(m => m.FilterAttribute is not null).Select(m => $"{m.FilterAttribute} = {m.FilterValue}").Distinct(StringComparer.Ordinal);
            var shown = string.Join("; ", filters);
            return shown.Length == 0 ? Code : $"{Code} ({shown})";
        }
    }

    /// <summary>Who leads the events of the table of one mapping.</summary>
    /// <param name="Outranked">Events of this run that a template before this one takes.</param>
    /// <param name="Overlaps">Events that this mapping and a later template take, with different values.</param>
    /// <param name="Templates">The template of this run and the others.</param>
    private sealed record TableLeaders(
        HashSet<string> Outranked, List<(SourceEvent Event, string Template)> Overlaps, IReadOnlyList<TableTemplate> Templates)
    {
        /// <summary>No template that has the event would write it into this table.</summary>
        public bool NobodyTakes(string eventId) => Templates.All(t => t.Refuses(eventId));

        /// <summary>The templates that have the event, with the filters that reject it.</summary>
        public string Having(string eventId) => string.Join(", ", Templates.Where(t => t.Events.ContainsKey(eventId)));
    }

    /// <summary>Nothing is asked here: the mappings and the events of all templates are read already.</summary>
    private static TableLeaders LeadersOf(
        SourceEntity entity, SourceEventMap map, IReadOnlyList<SourceEventMap> maps, SourceEventResult read, SiblingContext sibling)
    {
        var outranked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overlaps = new List<(SourceEvent Event, string Template)>();
        if (sibling.Templates.Count == 0)
        {
            return new TableLeaders(outranked, overlaps, []);
        }

        var own = new Dictionary<string, SourceEvent>(StringComparer.OrdinalIgnoreCase);
        foreach (var ev in read.Events.Where(e => string.IsNullOrWhiteSpace(e.ParentId)))
        {
            own.TryAdd(ev.EventId, ev);
        }

        var here = SourceEventSyncPlanner.AcceptedIds(own.Values, map.FilterAttribute, map.FilterScope, map.FilterValue);
        var templates = new List<TableTemplate> { ForTable(entity.Code, maps, own, map) };
        foreach (var other in sibling.Templates)
        {
            var template = ForTable(other.Code, other.Maps, other.Events, map);
            templates.Add(template);
            foreach (var id in (other.First ? own.Keys : (IEnumerable<string>)other.Differs).Where(template.Accepted.Contains))
            {
                if (other.First)
                {
                    outranked.Add(id);
                }
                else if (here.Contains(id))
                {
                    overlaps.Add((own[id], other.Code));
                }
            }
        }

        return new TableLeaders(outranked, overlaps, templates);
    }

    private static TableTemplate ForTable(
        string code, IReadOnlyList<SourceEventMap> maps, Dictionary<string, SourceEvent> events, SourceEventMap table)
    {
        List<SourceEventMap> here = [.. maps.Where(m => m.DocumentId == table.DocumentId && m.TableDefId == table.TableDefId)];
        var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rejected = new HashSet<string>(events.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var map in here)
        {
            accepted.UnionWith(SourceEventSyncPlanner.AcceptedIds(events.Values, map.FilterAttribute, map.FilterScope, map.FilterValue));
            rejected.IntersectWith(SourceEventSyncPlanner.RejectedIds(events.Values, map.FilterAttribute, map.FilterScope, map.FilterValue));
        }

        return new TableTemplate(code, here, events, accepted, rejected);
    }

    /// <summary>So many rows without a leader are named one by one, more of them are one line per month with their number.</summary>
    private const int NamedWithoutLeader = 5;

    /// <summary>
    /// Notes about rows whose event no mapping of the table takes any more. The row stays as it is: the event is in the source, and only a
    /// person knows whether the filter or the event is wrong. A row is reported once, and again only after it had a leader meanwhile.
    /// </summary>
    /// <remarks>
    /// One command, and only when there is such a row: the notes of the journal are read, not asked for one by one. A note is older than the
    /// last writing of the row (<see cref="SourceEventLink.LastSeenAt"/>) when the event had a leader after it: such a note counts no more.
    /// </remarks>
    /// <param name="map">Mapping whose links lead to the rows.</param>
    /// <param name="links">The links; each has a row.</param>
    /// <param name="leaders">Templates of the table.</param>
    /// <param name="document">Business key of the document.</param>
    /// <param name="table">Code of the table.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<List<CoverageEvent>> RowsWithoutLeaderAsync(
        SourceEventMap map, List<SourceEventLink> links, TableLeaders leaders, string? document, string? table, CancellationToken ct)
    {
        var report = new List<CoverageEvent>();
        if (links.Count == 0)
        {
            return report;
        }

        var entityId = map.SourceEntityId;
        var periods = links.Select(l => l.PeriodKey!.Value).Distinct().ToList();
        var notes = await db.CollectionCoverages
            .AsNoTracking()
            .Where(c => c.SourceEntityId == entityId && c.Status != null && c.PeriodKey != null
                        && periods.Contains(c.PeriodKey.Value)
                        && c.Details != null
                        && (c.Details.Contains(CoverageDetails.EventNoTemplateTakesKey) || c.Details.Contains(CoverageDetails.EventsNoTemplateTakesKey)))
            .Select(c => new { Period = c.PeriodKey!.Value, At = c.CoveredFrom, Details = c.Details! })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var named = notes.GroupBy(n => n.Details, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Max(n => n.At), StringComparer.Ordinal);

        foreach (var group in links.GroupBy(l => (Period: l.PeriodKey!.Value, Templates: leaders.Having(l.SourceEventId))))
        {
            var fresh = group
                .Select(l => (Link: l, Details: CoverageDetails.EventNoTemplateTakes(
                    l.EventName, l.SourceEventId, group.Key.Templates, l.RowKey!, table, document)))
                .Where(x => !named.TryGetValue(x.Details, out var at) || at < x.Link.LastSeenAt)
                .ToList();
            if (fresh.Count == 0)
            {
                continue;
            }

            // Counted in a line of the month already: not fewer rows than now, and none of them was written after it.
            var since = fresh.Max(x => x.Link.LastSeenAt);
            if (notes.Any(n => n.Period == group.Key.Period && n.At >= since
                               && CoverageDetails.CountNoTemplateTakes(n.Details, group.Key.Templates, table, document) >= fresh.Count))
            {
                continue;
            }

            var details = fresh.Count > NamedWithoutLeader
                ? [CoverageDetails.EventsNoTemplateTakes(fresh.Count, group.Key.Templates, [.. fresh.Select(x => x.Link.RowKey!)], table, document)]
                : fresh.Select(x => x.Details);
            report.AddRange(details.Select(d => new CoverageEvent(
                entityId, new PeriodKey(group.Key.Period), CollectionCoverage.SourceDataRefused, d)));
        }

        return report;
    }
}
