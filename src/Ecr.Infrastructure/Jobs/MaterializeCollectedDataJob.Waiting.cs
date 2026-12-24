// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.Waiting.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-held-back-values: a value waits because of an approved month until a run finds that it does not wait any more. The writer of the
/// cells tells it for the cells it was given; here are the cells this job looked at and gave nobody.
/// </summary>
/// <remarks>Called only when the source has something waiting: otherwise there is not one command more.</remarks>
public sealed partial class MaterializeCollectedDataJob
{
    /// <summary>
    /// Bound cells whose number is there already, which a person holds, or for which the source has no data any more. A cell of a closed
    /// month, or one the run could not fold, stays as it was.
    /// </summary>
    private async Task SettleBindingsAsync(
        MaterializeTask task,
        int tableDefId,
        List<BindingFold> folds,
        HashSet<(long InstanceId, string RowKey, int ColumnDefId)> toWrite,
        CancellationToken ct)
    {
        var looked = folds
            .Where(f => f.Window.Period.Writable)
            .Select(f => (Period: f.Window.Period.Key, RowKey: f.Window.Cell.Binding.RowKey.ToUpperInvariant(), f.Window.Cell.Binding.ColumnDefId))
            .ToHashSet();
        await SettleAsync(
                await WaitingAsync(task, tableDefId, ct).ConfigureAwait(false),
                w => looked.Contains((w.PeriodKey, w.RowKey.ToUpperInvariant(), w.ColumnDefId))
                     && !toWrite.Contains((w.TableInstanceId, w.RowKey.ToUpperInvariant(), w.ColumnDefId)),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Mapped cells without data in the whole month. A value shared by the months of a year is settled only when the source has no point
    /// for it in any of them: another month may have brought it.
    /// </summary>
    private async Task SettleNoDataAsync(
        MaterializeTask task, IReadOnlyList<BoundInstance> instances, List<(EntityFieldMap Map, int ColumnDefId)> empty, TimeZoneInfo zone,
        CancellationToken ct)
    {
        if (waiting is null || empty.Count == 0)
        {
            return;
        }

        var shared = YearSharedTables.Of(db, monthRouter?.AllVersions == true);
        var table = await db.TableInstances
            .AsNoTracking()
            .Where(i => i.Id == task.TableInstanceId && i.PeriodKeyValue == task.PeriodKey)
            .Select(i => new { i.TableDefId, Shared = shared.Any(t => t.Id == i.TableDefId) })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (table is null)
        {
            return;
        }

        var cells = empty
            .GroupBy(e => (RowKey: e.Map.TargetRowKey!.ToUpperInvariant(), e.ColumnDefId))
            .ToDictionary(g => g.Key, g => g.Select(e => e.Map).ToList());
        var year = task.PeriodKey / 100;
        var documents = instances.Select(i => i.DocumentId).ToHashSet();
        var own = instances.Select(i => i.Id).ToHashSet();
        var stored = (await WaitingAsync(task, table.TableDefId, ct).ConfigureAwait(false))
            .Where(w => documents.Contains(w.DocumentId) && w.PeriodKey / 100 == year
                        && cells.ContainsKey((w.RowKey.ToUpperInvariant(), w.ColumnDefId)))
            .ToList();
        if (stored.Count == 0)
        {
            return;
        }

        var months = new HashSet<int>();
        if (table.Shared)
        {
            var ids = stored.Select(w => w.ColumnDefId).Distinct().ToList();
            months = [.. await db.ColumnDefs.AsNoTracking().Where(c => ids.Contains(c.Id) && c.IsMonthColumn).Select(c => c.Id)
                .ToListAsync(ct).ConfigureAwait(false)];
        }

        var settled = new HashSet<WaitingCellValue>();
        foreach (var value in stored)
        {
            var ofYear = table.Shared && !months.Contains(value.ColumnDefId);
            if (ofYear
                ? !await HasPointsInYearAsync(task.SourceEntityId, cells[(value.RowKey.ToUpperInvariant(), value.ColumnDefId)], year, zone, ct)
                    .ConfigureAwait(false)
                : own.Contains(value.TableInstanceId) || months.Contains(value.ColumnDefId))
            {
                settled.Add(value);
            }
        }

        await SettleAsync(stored, settled.Contains, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a mapping has a usable point in the year. A fold over time also uses the last point before a month, so for it every point
    /// up to the end of the year counts. A day is added on both sides: it is better to leave a line than to lose a value.
    /// </summary>
    private async Task<bool> HasPointsInYearAsync(int sourceEntityId, List<EntityFieldMap> maps, int year, TimeZoneInfo zone, CancellationToken ct)
    {
        var first = TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, 1, 1), zone).AddDays(-1);
        var end = TimeZoneInfo.ConvertTimeToUtc(new DateTime(year + 1, 1, 1), zone).AddDays(1);
        foreach (var map in maps.DistinctBy(m => (m.SourceField, CollectedFold.IsTimeFold(m.Aggregation!.Value))))
        {
            var from = CollectedFold.IsTimeFold(map.Aggregation!.Value) ? DateTime.MinValue : first;
            if (await db.RawDataPoints
                    .AsNoTracking()
                    .AnyAsync(
                        p => p.SourceEntityId == sourceEntityId && p.SourcePath == map.SourceField && p.Timestamp >= from && p.Timestamp < end
                             && p.ValueNumeric != null && (p.Quality == null || p.Quality == "Good"),
                        ct)
                    .ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>How long the same job waits before it comes again after a conflict: the person who edits the row is done by then.</summary>
    public static readonly TimeSpan ConflictRetryDelay = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The rows were changed at every attempt: the values are neither written nor waiting. An ordinary collection queues only the months
    /// of its own window, so for an older month nothing else would bring them. The same job, one per target in the queue.
    /// </summary>
    private async Task ComeAgainAfterConflictAsync(MaterializeTask task, CancellationToken ct)
    {
        if (_conflicts && jobs is not null)
        {
            _ = await jobs
                .EnqueueCoalescedDelayedAsync<IMaterializeCollectedDataJob>(
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"conflict-e{task.SourceEntityId}-{(task.TableDefId is { } table ? $"t{table}-j{task.ProjectId}" : $"i{task.TableInstanceId}")}-p{task.PeriodKey}"),
                    task, ConflictRetryDelay, ct)
                .ConfigureAwait(false);
        }
    }

    private Task<List<WaitingCellValue>> WaitingAsync(MaterializeTask task, int tableDefId, CancellationToken ct)
        => db.WaitingCellValues
            .AsNoTracking()
            .Where(w => w.SourceEntityId == task.SourceEntityId && w.Origin == WaitingValueOrigin.Collection && w.TableDefId == tableDefId)
            .ToListAsync(ct);

    private async Task SettleAsync(
        List<WaitingCellValue> stored, Func<WaitingCellValue, bool> settled, CancellationToken ct)
    {
        if (waiting is null)
        {
            return;
        }

        await waiting.ReleaseAsync(
                [.. stored.Where(settled)
                    .GroupBy(w => (w.DocumentId, w.TableDefId, w.TableInstanceId, w.PeriodKey))
                    .Select(g => new WaitingValueWrite(
                        g.Key.DocumentId, g.Key.TableDefId, g.Key.TableInstanceId, g.Key.PeriodKey, WaitingValueOrigin.Collection,
                        [.. g.Select(w => new WaitingCellOutcome(new WaitingCellAddress(w.RowKey, w.ColumnDefId), WaitingCellResult.Settled))]))],
                _mark,
                ct)
            .ConfigureAwait(false);
    }
}
