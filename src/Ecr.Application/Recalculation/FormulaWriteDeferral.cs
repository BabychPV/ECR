namespace Ecr.Application.Recalculation;

/// <summary>
/// integ-recalc-atomic-visibility (DESIGN 1, 5; human decision 21.12): formula passes of a recalculation step that are
/// computed but not yet written. They are written in the period's switch transaction
/// (<see cref="RecalculationService.ApplyDeferredAsync"/>), so a reader sees either the previous full state of the period or
/// the new one; disposing the scope without applying (cancel, failure) leaves the previous state.
/// </summary>
/// <remarks>
/// Lives one job execution (one chain step, or one Quartz job). Values are also put into <see cref="FormulaOverlay"/>, so the
/// step's methodologies and later formulas read them. The cell-edit path (<c>FormulaRecalculationJob</c>) never opens this
/// scope: formulas after an edit stay visible at once (human decision 21.12, quiz 2).
/// </remarks>
public sealed class FormulaWriteDeferral : IDisposable
{
    private static readonly AsyncLocal<FormulaWriteDeferral?> Scope = new();

    private readonly Lock _gate = new();
    private readonly SortedDictionary<int, List<RecalculationService.PendingFormulaWrite>> _byPeriod = [];
    private readonly IDisposable _overlay;
    private readonly Dictionary<int, HashSet<int>> _overlaid = [];
    private readonly int _maxCells;
    private Dictionary<int, HashSet<int>> _neverWritten = [];
    private long _cells;
    private bool _disposed;

    private FormulaWriteDeferral(IDisposable overlay, int maxCells)
    {
        _overlay = overlay;
        _maxCells = maxCells;
    }

    /// <summary>Configuration key of the pending cell limit (DESIGN 2).</summary>
    public const string MaxCellsKey = "Recalculation:PendingFormulaMaxCells";

    /// <summary>Default of <see cref="MaxCellsKey"/>: one million unwritten cells per step.</summary>
    public const int DefaultMaxCells = 1_000_000;

    /// <summary>Periods with formula passes still to be written, ascending.</summary>
    public IReadOnlyList<int> PendingPeriods
    {
        get
        {
            lock (_gate)
            {
                return [.. _byPeriod.Keys];
            }
        }
    }

    internal static FormulaWriteDeferral? Current => Scope.Value;

    /// <summary>
    /// Sheets of a period whose computed values are never written by this job (approved sheets the run skips): their values
    /// stay out of the overlay, so other readers of the step keep seeing what stays in the database.
    /// </summary>
    /// <param name="sheetsByPeriod">Period key to sheet definition ids.</param>
    public void NeverWritten(IReadOnlyDictionary<int, HashSet<int>> sheetsByPeriod)
    {
        ArgumentNullException.ThrowIfNull(sheetsByPeriod);
        lock (_gate)
        {
            _neverWritten = sheetsByPeriod.ToDictionary(pair => pair.Key, pair => new HashSet<int>(pair.Value));
        }
    }

    /// <summary>Whether a period has formula passes still to be written.</summary>
    /// <param name="periodKey">Period.</param>
    /// <returns><c>true</c> if there is something to write.</returns>
    public bool HasPending(int periodKey)
    {
        lock (_gate)
        {
            return _byPeriod.ContainsKey(periodKey);
        }
    }

    /// <summary>
    /// Whether the step's readers (methodologies, later formulas) saw the sheet's unwritten values of the period through the
    /// overlay (review MED-3): such a sheet must be written in the switch, or the switch must not happen.
    /// </summary>
    /// <param name="periodKey">Period.</param>
    /// <param name="sheetDefId">Sheet definition.</param>
    /// <returns><c>true</c> if a value of the sheet was put into the overlay.</returns>
    public bool Overlaid(int periodKey, int sheetDefId)
    {
        lock (_gate)
        {
            return _overlaid.TryGetValue(periodKey, out var sheets) && sheets.Contains(sheetDefId);
        }
    }

    /// <summary>The period's passes were written and committed (or discarded): forget them.</summary>
    /// <param name="month">Period key of the committed month.</param>
    public void Committed(int month)
    {
        lock (_gate)
        {
            _byPeriod.Remove(month);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (ReferenceEquals(Scope.Value, this))
        {
            Scope.Value = null;
        }

        _overlay.Dispose();
        lock (_gate)
        {
            _byPeriod.Clear();
        }
    }

    internal static FormulaWriteDeferral Begin(int maxCells)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCells);
        if (Scope.Value is { _disposed: false })
        {
            throw new InvalidOperationException("A formula write deferral is already active in this execution context.");
        }

        var deferral = new FormulaWriteDeferral(FormulaOverlay.Begin(), maxCells);
        Scope.Value = deferral;
        return deferral;
    }

    internal void Add(RecalculationService.PendingFormulaWrite pending)
    {
        var period = pending.PeriodKey.Value;
        HashSet<int>? hidden;
        lock (_gate)
        {
            // DESIGN 2 (review LOW-1): the unwritten cells live in memory until the switch - fail closed past the limit;
            // disposing the scope discards them and nothing is written.
            _cells += pending.ByInstance.Values.Sum(cells => (long)cells.Count);
            if (_cells > _maxCells)
            {
                throw new InvalidOperationException(
                    $"The recalculation step holds more than {_maxCells.ToString(System.Globalization.CultureInfo.InvariantCulture)} "
                    + $"unwritten formula cells ({MaxCellsKey}). Nothing was written; recalculate fewer months at once or raise the limit.");
            }

            if (!_byPeriod.TryGetValue(period, out var list))
            {
                _byPeriod[period] = list = [];
            }

            list.Add(pending);
            hidden = _neverWritten.GetValueOrDefault(period);
        }

        var sheetOfInstance = pending.Instances.ToDictionary(
            i => i.TableInstanceId,
            i => pending.Tables.TryGetValue(i.TableDefId, out var table) ? table.SheetDefId : (int?)null);
        foreach (var (instanceId, cells) in pending.ByInstance)
        {
            if (cells.Count == 0
                || (hidden is not null
                    && sheetOfInstance.GetValueOrDefault(instanceId) is { } sheet
                    && hidden.Contains(sheet)))
            {
                continue;
            }

            FormulaOverlay.Put(instanceId, cells.Values);
            if (sheetOfInstance.GetValueOrDefault(instanceId) is { } overlaidSheet)
            {
                lock (_gate)
                {
                    if (!_overlaid.TryGetValue(period, out var sheets))
                    {
                        _overlaid[period] = sheets = [];
                    }

                    sheets.Add(overlaidSheet);
                }
            }
        }
    }

    internal IReadOnlyList<RecalculationService.PendingFormulaWrite> Pending(int periodKey)
    {
        lock (_gate)
        {
            return _byPeriod.TryGetValue(periodKey, out var list) ? [.. list] : [];
        }
    }
}

/// <summary>
/// integ-recalc-atomic-visibility: what one write of deferred formula passes produced - filled only from cells actually
/// written, fresh for every attempt of the switch transaction.
/// </summary>
public sealed class FormulaWriteOutputs
{
    /// <summary>Changed (table, column) pairs - for readers of other periods.</summary>
    public HashSet<(int TableDefId, int ColumnDefId)> ChangedColumns { get; } = [];

    /// <summary>Submitted sheets (sheet, copy) that received a written value.</summary>
    public HashSet<(int SheetDefId, long? CopyId)> SubmittedWritten { get; } = [];

    /// <summary>Submitted months of the year (period, sheet) whose non-month value was written.</summary>
    public HashSet<(int PeriodKey, int SheetDefId)> SubmittedYearWritten { get; } = [];
}
