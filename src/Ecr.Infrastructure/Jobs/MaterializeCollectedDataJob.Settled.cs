// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.Settled.cs
using System.Globalization;
using Ecr.Application.Sources;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Whether the bound cells of a table have already got the answer of a reading.</summary>
public sealed partial class MaterializeCollectedDataJob
{
    // Of ONE run: cells of a table instance that the sheet did not take, though no row was being changed.
    private readonly Dictionary<long, HashSet<(string RowKey, int ColumnDefId)>> _refused = [];

    /// <summary>What the bindings fold, as text.</summary>
    private static string TextOf(IEnumerable<BoundCell> cells)
        => string.Join(
            ';',
            cells.OrderBy(c => c.Binding.Id).Select(c => string.Create(
                CultureInfo.InvariantCulture,
                $"{c.Binding.Id}|{Convert.ToHexString(c.Binding.RowVersion)}|{c.Field}|{c.SourceUnitId}|{c.TargetUnitId}|{c.DataType}|{c.Scale}")));

    /// <summary>
    /// Whether the bound cells of the table instance are done with a reading that ended at <paramref name="readAt"/>: each has the value, or a
    /// person holds it, or the reading had nothing for it, or the sheet refused the value. That they are folded is not enough: the fold is stored
    /// before the cells are written, and that write may still go on, or have met a row that was being changed.
    /// </summary>
    /// <returns><c>null</c> - not done; otherwise the bindings whose value cannot be converted, for the same failure as at the fold.</returns>
    private async Task<IReadOnlyList<string>?> SettledAsync(
        MaterializeTask task, IReadOnlyList<BoundCell> bound, SourceFoldMarks.Mark? mark, DateTime readAt, CancellationToken ct)
    {
        var folded = mark is not null && mark.StartedAt >= readAt && mark.Bindings == TextOf(bound) && mark.Instances.Contains(task.TableInstanceId);
        var bindings = bound.Select(b => b.Binding.Id).ToList();
        var cells = await (
                from v in db.CellSourceValues.AsNoTracking()
                where v.TableInstanceId == task.TableInstanceId && v.PeriodKey == task.PeriodKey && bindings.Contains(v.BindingId)
                join b in db.CellSourceBindings.AsNoTracking() on v.BindingId equals b.Id
                join c in db.ColumnDefs.AsNoTracking() on b.ColumnDefId equals c.Id
                select new
                {
                    v.FoldedAt,
                    v.Value,
                    b.RowKey,
                    b.ColumnDefId,
                    c.DataType,
                    c.Scale,
                    Held = db.TableRows.Any(r => r.PeriodKeyValue == v.PeriodKey && r.TableInstanceId == v.TableInstanceId
                                                 && r.RowKeyValue == b.RowKey && !r.IsDeleted
                                                 && db.CellFormulaOverrides.Any(o => o.PeriodKeyValue == v.PeriodKey && o.TableRowId == r.Id
                                                                                     && o.ColumnDefId == b.ColumnDefId)),
                    Cell = (from r in db.TableRows
                            where r.PeriodKeyValue == v.PeriodKey && r.TableInstanceId == v.TableInstanceId && r.RowKeyValue == b.RowKey && !r.IsDeleted
                            join x in db.CellValues on new { r.PeriodKeyValue, r.Id } equals new { x.PeriodKeyValue, Id = x.TableRowId }
                            where x.ColumnDefId == b.ColumnDefId && !x.IsEmpty && !x.IsCalculated
                            select x.ValueNumeric).FirstOrDefault(),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        // Without the mark every binding must have its stored answer: one that was added since then has none.
        if (!folded && (cells.Count < bound.Count || cells.Exists(c => c.FoldedAt < readAt)))
        {
            return null;
        }

        var refused = folded ? mark!.Refused.GetValueOrDefault(task.TableInstanceId) : null;
        var open = cells.FindAll(c =>
            !c.Held
            && !(c.Value is { } value
                ? c.Cell == IntegrationValueScale.Round(value, c.DataType, c.Scale)

                // Nothing was read. Without the mark an emptied cell may still have its old number: the points were removed in the source.
                : folded || c.Cell is null));
        if (open.Count > 0)
        {
            if (refused is null || !open.TrueForAll(c => refused.Contains((c.RowKey, c.ColumnDefId))))
            {
                return null;
            }

            // The sheet may take the value now: a period was opened or a month was returned to work since then, perhaps in another document that
            // takes part in the cell.
            var since = mark!.StartedAt;
            if (await db.Periods.AsNoTracking().AnyAsync(p => p.ProjectId == task.ProjectId && p.StateChangedAt >= since, ct).ConfigureAwait(false)
                || await db.ApprovalStates.AsNoTracking()
                    .AnyAsync(a => a.ReopenedAt >= since && db.Documents.Any(d => d.Id == a.DocumentId && d.ProjectId == task.ProjectId), ct)
                    .ConfigureAwait(false))
            {
                return null;
            }
        }

        return folded ? mark!.Failures : [];
    }

    /// <summary>Keeps what the fold came to, for the refreshes that use the same reading.</summary>
    private void Remember(
        SourceFoldMarks.Key key, DateTime startedAt, List<BoundCell> cells, List<BoundInstance> instances, List<string> failures)
        => marks?.Set(
            key,
            new SourceFoldMarks.Mark(
                startedAt, TextOf(cells),
                instances.Where(i => i.PeriodKey == key.PeriodKey && !_busy.Contains(i.Id)).Select(i => i.Id).ToHashSet(),
                _refused.ToDictionary(r => r.Key, r => r.Value), [.. failures]));
}
