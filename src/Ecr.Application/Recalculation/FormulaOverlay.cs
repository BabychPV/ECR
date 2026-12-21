using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Recalculation;

/// <summary>
/// integ-recalc-atomic-visibility (DESIGN 1, step 2): formula values of a recalculation pass that are computed but not yet
/// written to the cell table - they become visible together with the methodology results in the period switch
/// transaction. While the pass runs, its methodologies and later formulas must read these values, not the stored ones.
/// </summary>
/// <remarks>
/// The scope is an <see cref="AsyncLocal{T}"/>: only calls that inherit the job's execution context see the layer
/// (orchestrator branches do). API requests in the same process do not - they read the previous full state.
/// Only slice reads of the cell port apply the layer (<see cref="ICellStore"/>: <c>ReadSlice*</c>, <c>ReadSlices*</c>);
/// <c>ReadCellsAsync</c> (old values for the audit) reads the database as is. Guard: <c>FormulaOverlayPortGuardTests</c>.
/// Orchestrator branches read in parallel, so the layer is accessed under a lock.
/// </remarks>
public static class FormulaOverlay
{
    private static readonly AsyncLocal<Layer?> Current = new();

    /// <summary>Whether a layer is active in the current execution context.</summary>
    public static bool IsActive => Current.Value is not null;

    /// <summary>
    /// Starts a layer for the current execution context (a recalculation job step); <c>Dispose</c> removes it. A nested
    /// call keeps the existing layer: a step has one layer.
    /// </summary>
    /// <returns>End of the scope.</returns>
    public static IDisposable Begin()
    {
        if (Current.Value is not null)
        {
            return NoScope.Instance;
        }

        var layer = new Layer();
        Current.Value = layer;
        return new Scope(layer);
    }

    /// <summary>Adds (or replaces by address) values of a table instance; no-op without a layer.</summary>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="records">Computed cells.</param>
    public static void Put(long tableInstanceId, IEnumerable<CellRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        Current.Value?.Put(tableInstanceId, records);
    }

    /// <summary>The instance slice with the layer applied; the same object without a layer or values for the instance.</summary>
    /// <param name="tableInstanceId">Instance.</param>
    /// <param name="slice">Slice read from the database.</param>
    /// <param name="rowFilter">Only these rows (partial slice read); <c>null</c> - all.</param>
    /// <param name="periodKey">
    /// Period of the read; layer cells of another period are not added (review LOW-2). <c>null</c> - the read has no period
    /// filter (the instance's own period).
    /// </param>
    /// <returns>The slice where layer values take precedence over stored ones.</returns>
    public static IReadOnlyList<CellRecord> Apply(
        long tableInstanceId, IReadOnlyList<CellRecord> slice, IReadOnlySet<long>? rowFilter = null, int? periodKey = null)
    {
        ArgumentNullException.ThrowIfNull(slice);
        return Current.Value is { } layer ? layer.Apply(tableInstanceId, slice, rowFilter, periodKey) : slice;
    }

    /// <summary>Several slices with the layer applied (see <see cref="Apply(long, IReadOnlyList{CellRecord}, IReadOnlySet{long}?, int?)"/>).</summary>
    /// <param name="requested">Requested instances (an instance with no stored cells may still have layer values).</param>
    /// <param name="slices">Slices read from the database.</param>
    /// <param name="periodKey">Period of the read; <c>null</c> - no period filter.</param>
    /// <returns>Slices with the layer applied.</returns>
    public static IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> Apply(
        IReadOnlyList<long> requested, IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> slices, int? periodKey = null)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(slices);
        if (Current.Value is not { } layer || !layer.Touches(requested))
        {
            return slices;
        }

        var result = new Dictionary<long, IReadOnlyList<CellRecord>>(slices);
        foreach (var id in requested)
        {
            var slice = slices.TryGetValue(id, out var found) ? found : [];
            var applied = layer.Apply(id, slice, rowFilter: null, periodKey);
            if (!ReferenceEquals(applied, slice) || found is not null)
            {
                result[id] = applied;
            }
        }

        return result;
    }

    /// <summary>
    /// Layer cells of the given periods and tables, whatever their instance (review MED-4: owner reads that select cells by
    /// period, table and row key rather than by instance - <c>MonthRoutedCellStore</c>); empty without a layer.
    /// </summary>
    /// <param name="periodKeys">Periods.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <returns>The cells.</returns>
    public static IReadOnlyList<CellRecord> PendingIn(IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int> tableDefIds)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        ArgumentNullException.ThrowIfNull(tableDefIds);
        return Current.Value is { } layer ? layer.PendingIn(periodKeys, tableDefIds) : [];
    }

    private sealed class Layer
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<long, Dictionary<CellAddress, CellRecord>> _byInstance = [];

        public void Put(long tableInstanceId, IEnumerable<CellRecord> records)
        {
            lock (_gate)
            {
                if (!_byInstance.TryGetValue(tableInstanceId, out var cells))
                {
                    _byInstance[tableInstanceId] = cells = [];
                }

                foreach (var record in records)
                {
                    cells[record.Address] = record;
                }
            }
        }

        public bool Touches(IReadOnlyList<long> ids)
        {
            lock (_gate)
            {
                return ids.Any(_byInstance.ContainsKey);
            }
        }

        public IReadOnlyList<CellRecord> PendingIn(IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int> tableDefIds)
        {
            lock (_gate)
            {
                return
                [
                    .. _byInstance.Values
                        .SelectMany(cells => cells.Values)
                        .Where(r => periodKeys.Contains(r.Address.PeriodKey.Value) && tableDefIds.Contains(r.TableDefId)),
                ];
            }
        }

        public IReadOnlyList<CellRecord> Apply(
            long tableInstanceId, IReadOnlyList<CellRecord> slice, IReadOnlySet<long>? rowFilter, int? periodKey)
        {
            Dictionary<CellAddress, CellRecord> pending;
            lock (_gate)
            {
                if (!_byInstance.TryGetValue(tableInstanceId, out var cells) || cells.Count == 0)
                {
                    return slice;
                }

                pending = new Dictionary<CellAddress, CellRecord>(cells);
            }

            var merged = new List<CellRecord>(slice.Count + pending.Count);
            foreach (var stored in slice)
            {
                if (pending.Remove(stored.Address, out var replacement))
                {
                    merged.Add(replacement);
                }
                else
                {
                    merged.Add(stored);
                }
            }

            // Cells not yet in the database (first evaluation of a formula) go last, in a stable address order.
            merged.AddRange(pending.Values
                .Where(r => (rowFilter is null || rowFilter.Contains(r.Address.TableRowId))
                            && (periodKey is null || r.Address.PeriodKey.Value == periodKey))
                .OrderBy(r => r.Address.TableRowId)
                .ThenBy(r => r.Address.ColumnDefId));
            return merged;
        }
    }

    private sealed class Scope(Layer layer) : IDisposable
    {
        public void Dispose()
        {
            if (ReferenceEquals(Current.Value, layer))
            {
                Current.Value = null;
            }
        }
    }

    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();

        public void Dispose()
        {
        }
    }
}
