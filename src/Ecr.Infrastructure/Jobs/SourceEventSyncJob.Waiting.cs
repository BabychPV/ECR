// src/Ecr.Infrastructure/Jobs/SourceEventSyncJob.Waiting.cs
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Microsoft.EntityFrameworkCore;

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
    /// <param name="plannedAt">When the run began to write.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task SettleGoneEventsAsync(
        SourceEventMap map,
        SourceEventSyncPlan plan,
        IReadOnlyList<SourceEventPeriod> periods,
        (DateTime From, DateTime To) window,
        DateTime now,
        DateTime plannedAt,
        CancellationToken ct)
    {
        if (waiting is null || plan.MissingSuppressed || plan.SourceEmpty)
        {
            return;
        }

        var stored = await db.WaitingCellValues
            .AsNoTracking()
            .Where(w => w.SourceEntityId == map.SourceEntityId && w.MapId == map.Id && w.Origin == WaitingValueOrigin.Event)
            .ToListAsync(ct)
            .ConfigureAwait(false);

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

        await waiting.ReleaseAsync(
                [.. stored
                    .Where(w => read.Contains(w.PeriodKey)
                                && !brought.Contains((w.RowKey.ToUpperInvariant(), w.PeriodKey))
                                && !rows.Contains(w.RowKey.ToUpperInvariant()))
                    .GroupBy(w => (w.DocumentId, w.TableDefId, w.TableInstanceId, w.PeriodKey))
                    .Select(g => new WaitingValueWrite(
                        g.Key.DocumentId, g.Key.TableDefId, g.Key.TableInstanceId, g.Key.PeriodKey, WaitingValueOrigin.Event,
                        [.. g.Select(w => new WaitingCellOutcome(new WaitingCellAddress(w.RowKey, w.ColumnDefId), WaitingCellResult.Settled))]))],
                plannedAt,
                ct)
            .ConfigureAwait(false);
    }
}
