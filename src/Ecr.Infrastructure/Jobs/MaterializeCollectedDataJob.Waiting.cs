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
        DateTime plannedAt,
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
                plannedAt,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Mapped cells without data in the whole month. A value shared by the months of a year is left alone: another month may have
    /// brought it.
    /// </summary>
    private async Task SettleNoDataAsync(MaterializeTask task, List<(string RowKey, int ColumnDefId)> cells, CancellationToken ct)
    {
        if (waiting is null || cells.Count == 0)
        {
            return;
        }

        var plannedAt = waiting.Now;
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

        var ids = cells.Select(c => c.ColumnDefId).Distinct().ToList();
        var ofMonth = table.Shared
            ? (await db.ColumnDefs.AsNoTracking().Where(c => ids.Contains(c.Id) && c.IsMonthColumn).Select(c => c.Id).ToListAsync(ct)
                .ConfigureAwait(false)).ToHashSet()
            : [.. ids];
        var empty = cells.Where(c => ofMonth.Contains(c.ColumnDefId)).Select(c => (c.RowKey.ToUpperInvariant(), c.ColumnDefId)).ToHashSet();
        await SettleAsync(
                await WaitingAsync(task, table.TableDefId, ct).ConfigureAwait(false),
                w => w.TableInstanceId == task.TableInstanceId && w.PeriodKey == task.PeriodKey
                     && empty.Contains((w.RowKey.ToUpperInvariant(), w.ColumnDefId)),
                plannedAt,
                ct)
            .ConfigureAwait(false);
    }

    private Task<List<WaitingCellValue>> WaitingAsync(MaterializeTask task, int tableDefId, CancellationToken ct)
        => db.WaitingCellValues
            .AsNoTracking()
            .Where(w => w.SourceEntityId == task.SourceEntityId && w.Origin == WaitingValueOrigin.Collection && w.TableDefId == tableDefId)
            .ToListAsync(ct);

    private async Task SettleAsync(
        List<WaitingCellValue> stored, Func<WaitingCellValue, bool> settled, DateTime plannedAt, CancellationToken ct)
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
                plannedAt,
                ct)
            .ConfigureAwait(false);
    }
}
