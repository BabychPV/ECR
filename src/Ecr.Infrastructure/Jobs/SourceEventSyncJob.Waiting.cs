// src/Ecr.Infrastructure/Jobs/SourceEventSyncJob.Waiting.cs
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>fx-held-back-values: values of events that the source has no longer do not wait for the return of a month.</summary>
public sealed partial class SourceEventSyncJob
{
    /// <summary>
    /// After a complete reading: the event of a waiting value was deleted, is open again, or belongs to another month now. Only months
    /// that lie wholly in the window are judged, and never after a partial or an empty reading: that says nothing about an event.
    /// </summary>
    /// <param name="map">Mapping of the events.</param>
    /// <param name="plan">Plan of this run.</param>
    /// <param name="periods">Periods of the project.</param>
    /// <param name="window">What was read (UTC).</param>
    /// <param name="now">Time of the run.</param>
    /// <param name="dayCopyOnlyIds">Events the source returned only as a copy of the day template: they are not judged.</param>
    /// <param name="linkByEventId">Links of the mapping: the row of an event.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Rows of the mapping that have waiting values.</returns>
    private async Task<IReadOnlySet<string>> SettleGoneEventsAsync(
        SourceEventMap map,
        SourceEventSyncPlan plan,
        IReadOnlyList<SourceEventPeriod> periods,
        (DateTime From, DateTime To) window,
        DateTime now,
        IReadOnlySet<string> dayCopyOnlyIds,
        Dictionary<string, SourceEventLink> linkByEventId,
        CancellationToken ct)
    {
        if (waiting is null || _mark is null)
        {
            return new HashSet<string>();
        }

        var stored = await db.WaitingCellValues
            .AsNoTracking()
            .Where(w => w.SourceEntityId == map.SourceEntityId && w.MapId == map.Id && w.Origin == WaitingValueOrigin.Event)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var rowKeys = stored.Select(w => w.RowKey.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        if (stored.Count == 0 || plan.MissingSuppressed || plan.SourceEmpty)
        {
            return rowKeys;
        }

        // A month that is not over yet counts too when the reading goes up to now.
        var read = periods
            .Where(p => p.Bounds.StartUtc >= window.From && (p.Bounds.EndUtc <= window.To || window.To >= now))
            .Select(p => p.PeriodKey)
            .ToHashSet();

        // An event that still brings its value: written, held back, or its month is closed.
        var brought = plan.Items
            .Where(i => i.Action is SourceEventAction.Write or SourceEventAction.SheetLocked or SourceEventAction.PeriodClosed)
            .Select(i => (RowKey: i.RowKey.ToUpperInvariant(), i.Target!.PeriodKey))
            .ToHashSet();

        // Where the installation keeps a value once a year, the cell of an event may lie in another month than the event.
        var rows = monthRouter?.Enabled == true ? brought.Select(b => b.RowKey).ToHashSet(StringComparer.Ordinal) : [];

        // Events that are in the source, though this run cannot say anything about them: the same exceptions as for a deletion of rows.
        var unjudged = (plan.Unjudged ?? new HashSet<string>())
            .Concat(dayCopyOnlyIds)
            .Select(id => (linkByEventId.GetValueOrDefault(id)?.RowKey ?? IntegrationRowUpsert.EventRowKey(id)).ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);

        await waiting.ReleaseAsync(
                [.. stored
                    .Where(w => read.Contains(w.PeriodKey)
                                && !unjudged.Contains(w.RowKey.ToUpperInvariant())
                                && !brought.Contains((w.RowKey.ToUpperInvariant(), w.PeriodKey))
                                && !rows.Contains(w.RowKey.ToUpperInvariant()))
                    .GroupBy(w => (w.DocumentId, w.TableDefId, w.TableInstanceId, w.PeriodKey))
                    .Select(g => new WaitingValueWrite(
                        g.Key.DocumentId, g.Key.TableDefId, g.Key.TableInstanceId, g.Key.PeriodKey, WaitingValueOrigin.Event,
                        [.. g.Select(w => new WaitingCellOutcome(new WaitingCellAddress(w.RowKey, w.ColumnDefId), WaitingCellResult.Settled))]))],
                _mark,
                ct)
            .ConfigureAwait(false);
        return rowKeys;
    }

    /// <summary>
    /// Records which values of an approved month wait. Only events that are new, have changed since they were last written, or wait
    /// already: the rest is not compared again at every sync (D-464).
    /// </summary>
    private async Task HoldLockedEventsAsync(
        SourceEventMap map,
        SourceEventSyncPlan plan,
        Dictionary<string, SourceEventLink> linkByEventId,
        IReadOnlySet<string> waitingRows,
        IReadOnlyList<SourceEventFieldPlan> fields,
        Dictionary<long, (int TableDefId, int SheetDefId, int Period)> foreign,
        TimeZoneInfo tz,
        UnitCatalogSnapshot? units,
        CancellationToken ct)
    {
        // Only a sheet that keeps its values: a sheet that merely keeps its set of rows has a notice of its own.
        var locked = waiting is null
            ? []
            : plan.Items.Where(i => i.Action == SourceEventAction.SheetLocked && i.Target is { SheetLocked: true }).ToList();
        if (locked.Count == 0)
        {
            return;
        }

        SourceEventLink? LinkOf(SourceEventPlanItem item)
            => item.Link is { } state ? linkByEventId.GetValueOrDefault(state.SourceEventId) : null;

        var written = locked.Select(LinkOf).Where(l => l is { HasRow: true, Id: > 0 }).Select(l => l!.Id).Distinct().ToList();
        var changed = written.Count == 0
            ? []
            : (await db.SourceEventLinks
                    .AsNoTracking()
                    .Where(l => written.Contains(l.Id)
                                && db.SourceEventAttributeValues.Any(v => v.LinkId == l.Id && v.ChangedAt > l.LastSyncAt))
                    .Select(l => l.Id)
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .ToHashSet();

        List<SourceEventPlanItem> asked =
        [
            .. locked.Where(i => LinkOf(i) is not { HasRow: true } link
                                 || Differs(link.StartUtc, i.Event.StartUtc)
                                 || Differs(link.EndUtc, i.Event.EndUtc)
                                 || changed.Contains(link.Id)
                                 || waitingRows.Contains(i.RowKey.ToUpperInvariant())),
        ];
        if (asked.Count > 0)
        {
            _ = await WriteRowsAsync(map, asked, hold: true, fields, foreign, tz, units, [], ct).ConfigureAwait(false);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SourceEventSyncJob: which events of an approved month wait was not recorded for document {DocumentId}, instance {TableInstanceId}, period {PeriodKey}; the next sync does it.")]
    private static partial void LogWaitingNotRecorded(ILogger logger, Exception exception, long documentId, long tableInstanceId, int periodKey);

    /// <summary>Times are stored to the millisecond.</summary>
    private static bool Differs(DateTime? stored, DateTime? read)
        => stored is { } a && read is { } b ? Math.Abs((a - b).TotalMilliseconds) >= 1 : stored != read;
}
