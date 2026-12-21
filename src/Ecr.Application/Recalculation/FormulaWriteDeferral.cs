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
    private Dictionary<int, HashSet<int>> _neverWritten = [];
    private bool _disposed;

    private FormulaWriteDeferral(IDisposable overlay) => _overlay = overlay;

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

    /// <summary>The period's passes were written and committed: forget them.</summary>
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

    internal static FormulaWriteDeferral Begin()
    {
        if (Scope.Value is { _disposed: false })
        {
            throw new InvalidOperationException("A formula write deferral is already active in this execution context.");
        }

        var deferral = new FormulaWriteDeferral(FormulaOverlay.Begin());
        Scope.Value = deferral;
        return deferral;
    }

    internal void Add(RecalculationService.PendingFormulaWrite pending)
    {
        var period = pending.PeriodKey.Value;
        HashSet<int>? hidden;
        lock (_gate)
        {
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
