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
    private readonly Dictionary<int, HashSet<(int SheetDefId, long? CopyId)>> _overlaid = [];
    private readonly int _maxCells;
    private HashSet<(int PeriodKey, int SheetDefId, long? CopyId)> _neverWritten = [];
    private long _cells;
    private bool _disposed;

    private FormulaWriteDeferral(IDisposable overlay, int maxCells)
    {
        _overlay = overlay;
        _maxCells = maxCells;
    }

    /// <summary>Configuration key of the pending cell limit (DESIGN 2).</summary>
    public const string MaxCellsKey = "Recalculation:PendingFormulaMaxCells";

    /// <summary>
    /// Default of <see cref="MaxCellsKey"/>: one million unwritten cells per step. It guards the memory of the service, not a rule
    /// of the data: measured 22.12.2026, the largest document has 147 827 calculated cells in a whole year, and a step holds at
    /// most the months it computes at once, so the margin is more than six times.
    /// </summary>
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
    /// <remarks>
    /// A sheet and each of its copies are approved on their own: one says nothing about the other. A copy that is returned to work before the switch
    /// is written, though its values were left out: only its own later months read a copy, and they are calculated after the switch of this one
    /// (the job opens the scope for one month). What reads an original in the same month is why a returned original starts the job again.
    /// </remarks>
    /// <param name="originals">Period key to sheet definition ids of originals.</param>
    /// <param name="copies">Approved copies.</param>
    public void NeverWritten(
        IReadOnlyDictionary<int, HashSet<int>> originals, IEnumerable<(int PeriodKey, int SheetDefId, long CopyId)> copies)
    {
        ArgumentNullException.ThrowIfNull(originals);
        ArgumentNullException.ThrowIfNull(copies);
        lock (_gate)
        {
            _neverWritten =
            [
                .. originals.SelectMany(pair => pair.Value.Select(sheet => (pair.Key, sheet, (long?)null))),
                .. copies.Select(c => (c.PeriodKey, c.SheetDefId, (long?)c.CopyId)),
            ];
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
    /// <param name="sheet">Sheet definition and copy; no copy - the original.</param>
    /// <returns><c>true</c> if a value of the sheet was put into the overlay.</returns>
    public bool Overlaid(int periodKey, (int SheetDefId, long? CopyId) sheet)
    {
        lock (_gate)
        {
            return _overlaid.TryGetValue(periodKey, out var sheets) && sheets.Contains(sheet);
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
        HashSet<(int PeriodKey, int SheetDefId, long? CopyId)> hidden;
        lock (_gate)
        {
            // DESIGN 2 (review LOW-1): the unwritten cells live in memory until the switch - fail closed past the limit;
            // disposing the scope discards them and nothing is written.
            _cells += pending.ByInstance.Values.Sum(cells => (long)cells.Count);
            if (_cells > _maxCells)
            {
                // A rule of the product, not a crash: the text of the job names the setting, and a repeat (it would end the same)
                // is not made (JobRetryPolicy).
                var max = _maxCells.ToString(System.Globalization.CultureInfo.InvariantCulture);
                throw new Errors.BusinessRuleException(
                    "ECR-CALC-0422",
                    $"The recalculation has more than {max} calculated cells in one step, so the step was not written. Raise {MaxCellsKey}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-CALC-0422.recalcTooLarge",
                        ["max"] = max,
                    });
            }

            if (!_byPeriod.TryGetValue(period, out var list))
            {
                _byPeriod[period] = list = [];
            }

            list.Add(pending);
            hidden = _neverWritten;
        }

        var sheetOfInstance = pending.Instances.ToDictionary(
            i => i.TableInstanceId,
            i => pending.Tables.TryGetValue(i.TableDefId, out var table) ? (table.SheetDefId, i.SheetCopyId) : ((int SheetDefId, long? CopyId)?)null);
        foreach (var (instanceId, cells) in pending.ByInstance)
        {
            if (cells.Count == 0
                || (sheetOfInstance.GetValueOrDefault(instanceId) is { } sheet
                    && hidden.Contains((period, sheet.SheetDefId, sheet.CopyId))))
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
    /// <summary>Start of the calculation that writes; the records of its cells say so (<see cref="Calculations.CalculationMark"/>). <c>null</c> - not known.</summary>
    public DateTime? StartedAt { get; init; }

    /// <summary>Changed (table, column) pairs - for readers of other periods.</summary>
    public HashSet<(int TableDefId, int ColumnDefId)> ChangedColumns { get; } = [];

    /// <summary>Submitted sheets (sheet, copy) that received a written value.</summary>
    public HashSet<(int SheetDefId, long? CopyId)> SubmittedWritten { get; } = [];

    /// <summary>Submitted months of the year (period, sheet) whose non-month value was written.</summary>
    public HashSet<(int PeriodKey, int SheetDefId)> SubmittedYearWritten { get; } = [];

    /// <summary>A number all months share would be another one today and was left as it is for an approved month (<c>FormulaError.YearApprovedCode</c>).</summary>
    public bool KeptYearNumbers { get; set; }
}
