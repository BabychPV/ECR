using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Recalculation;

/// <summary>
/// The approved months a pass over the first month of a year has to respect: every month shows the numbers the year shares, so such a number
/// may not change without a word while a month that shows it is approved (owner, 22.12). Which of them are kept says
/// <see cref="SheetWriteRule.KeepsShared"/>.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ The states are read BEFORE the pass, like <see cref="RowMonthLocks"/>: the numbers after a kept one are calculated with the kept one. The
/// write asks the states again under the locks (<see cref="IsNewApproval"/>).
/// </para>
/// <para>
/// "Unchanged since the approval" is told by what is recorded (<see cref="ISharedReadChanges"/>), never by a comparison of the numbers alone:
/// for a cell the old and the new value in the journal since the approval, for a registry the moment of its last change of data against the last
/// calculation that is known from before the approval: a month may be approved with a number that is older than the registry. What is recorded
/// nowhere for the document (another document, another year), and everything after a lost job of formulas, counts as changed. A formula itself changes only with the version, and the move is refused then.
/// </para>
/// </remarks>
internal sealed class SharedNumberLocks
{
    private static readonly IReadOnlyDictionary<int, long> NoMirrors = new Dictionary<int, long>();

    private readonly Dictionary<int, List<SheetMonthApproval>> _approvals;
    private readonly Dictionary<int, Changes> _changes = [];

    /// <summary>Approved months and the columns that were added after their approval.</summary>
    private readonly HashSet<(int PeriodKey, int ColumnDefId)> _withoutColumn;

    /// <summary>Formulas whose inputs were asked for; any other one counts as changed.</summary>
    private readonly HashSet<int> _asked = [];

    private SharedNumberLocks(
        SharedNumberKinds kinds, Dictionary<int, List<SheetMonthApproval>> approvals, HashSet<(int PeriodKey, int ColumnDefId)> withoutColumn)
    {
        _withoutColumn = withoutColumn;
        Kinds = kinds;
        _approvals = approvals;
    }

    /// <summary>The kinds of the version.</summary>
    public SharedNumberKinds Kinds { get; }

    /// <summary>Cells this pass kept: neither their numbers nor their errors are written.</summary>
    public HashSet<CellAddress> Kept { get; } = [];

    /// <summary>Kept cells with a number: an old error of the cell goes, as the number stays because of the approval and not because of it.</summary>
    public HashSet<CellAddress> WithoutError { get; } = [];

    /// <summary>
    /// Whether the error state of a cell stays as it is. ⛔ With <see cref="Kept"/> this keeps such a cell out of everything a pass would write:
    /// who asks "would the year change" must not find it there each time.
    /// </summary>
    /// <param name="address">Cell.</param>
    public bool KeepsError(CellAddress address) => Kept.Contains(address) && !WithoutError.Contains(address);

    /// <summary>Whether any month of any sheet is approved.</summary>
    public bool HasAny => _approvals.Count > 0;

    /// <summary>Whether any month of the sheet is approved.</summary>
    /// <param name="sheetDefId">Sheet.</param>
    public bool HasApproved(int sheetDefId) => _approvals.ContainsKey(sheetDefId);

    /// <summary>The approvals of the year, and what changed since the oldest of each sheet.</summary>
    /// <param name="kinds">The kinds of the version.</param>
    /// <param name="states">States of the sheets by month.</param>
    /// <param name="targets">Sheets and formulas of the pass.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="firstPeriodKey">First month of the year.</param>
    /// <param name="changes">What changed since a moment; <c>null</c> - nobody can tell, and everything counts as changed.</param>
    /// <param name="lateColumns">Reads the columns that were added after the approval of the given months.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The late columns are one command when a month is approved, and none otherwise. The oldest approval counts for a late column too, though it
    /// doesn't cover it: that keeps a number too many and never lets one change.
    /// One command for each sheet that has an approved month and a formula of months that reads something else, and none for the others. Each sheet
    /// has its own oldest approval: one moment for all would keep numbers that were approved after the change.
    /// </remarks>
    public static async Task<SharedNumberLocks> ReadAsync(
        SharedNumberKinds kinds, IReadOnlyDictionary<int, IReadOnlyList<ApprovalState>> states, IEnumerable<(int SheetDefId, int FormulaDefId)> targets,
        long documentId, int firstPeriodKey, ISharedReadChanges? changes,
        Func<IReadOnlyCollection<int>, CancellationToken, Task<IReadOnlyList<LateColumnOfMonth>>> lateColumns, CancellationToken ct)
    {
        var approved = states.SelectMany(m => m.Value).Where(s => s is { SheetCopyId: null, Status: DocumentStatus.Approved }).ToList();
        var late = approved.Count == 0 ? [] : await lateColumns([.. approved.Select(s => s.PeriodKey).Distinct()], ct).ConfigureAwait(false);
        var locks = new SharedNumberLocks(
            kinds,
            approved.GroupBy(s => s.SheetDefId).ToDictionary(
                g => g.Key,
                g => g.Select(s => new SheetMonthApproval(s.SheetDefId, null, s.PeriodKey, s.Status, WorkflowMode.SubmitApprove, s.ApprovedRowMark)).ToList()),
            late.Where(c => c.SheetCopyId is null).Select(c => (c.PeriodKey, c.ColumnDefId)).ToHashSet());

        foreach (var sheet in targets.Where(t => locks.HasApproved(t.SheetDefId) && kinds.Kind(t.FormulaDefId) == SharedNumberKind.OfMonths).GroupBy(t => t.SheetDefId))
        {
            var inputs = sheet.Select(t => t.FormulaDefId).Distinct().Select(kinds.InputsOf).Where(i => !i.Unknown).ToList();
            var calculated = inputs.SelectMany(i => i.CalculatedColumns).ToHashSet();
            var entered = inputs.SelectMany(i => i.Cells.Concat(i.ManualCells)).Select(c => c.ColumnDefId).Where(c => !calculated.Contains(c)).ToHashSet();
            var formulas = inputs.SelectMany(i => i.RegistryFormulas).ToHashSet();
            if (calculated.Count == 0 && entered.Count == 0 && formulas.Count == 0)
            {
                continue;
            }

            var oldest = approved.Where(s => s.SheetDefId == sheet.Key).Select(s => s.ApprovedAt).ToList();
            if (changes is null || oldest.Contains(null))
            {
                continue;
            }

            var sheets = inputs.SelectMany(i => i.Sheets).Distinct()
                .Select(id => new SharedReadSheet(
                    id,
                    states.GetValueOrDefault(firstPeriodKey)?.FirstOrDefault(s => s.SheetDefId == id && s.SheetCopyId is null)?.SubmittedAt))
                .ToList();
            var found = await changes
                .FindAsync(
                    new SharedReadQuestion(
                        documentId, firstPeriodKey, oldest.Min()!.Value, entered, calculated, formulas, sheet.Key, sheets, inputs.Exists(i => i.FarSheets)),
                    ct)
                .ConfigureAwait(false);
            if (!found.Unknown)
            {
                locks._changes[sheet.Key] = new Changes(found.Cells, found.Cells.Select(c => c.ColumnDefId).ToHashSet(), found.Formulas);
                locks._asked.UnionWith(sheet.Select(t => t.FormulaDefId));
            }
        }

        return locks;
    }

    /// <summary>
    /// Whether an approved month shows the cell. A row or a column that was added after the approval is no part of what was approved
    /// (<see cref="LateRowRule"/>, <see cref="LateColumnRule"/>).
    /// </summary>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="columnDefId">Column.</param>
    /// <param name="rowId">Row in the first month.</param>
    /// <param name="isTemplateRow">The template defines the row.</param>
    public bool IsApproved(int sheetDefId, int columnDefId, long rowId, bool isTemplateRow)
        => _approvals.TryGetValue(sheetDefId, out var approvals)
           && approvals.Exists(a => !_withoutColumn.Contains((a.PeriodKey, columnDefId))
                                   && !LateRowRule.IsLate(a, new RowOfYear(sheetDefId, null, rowId, NoMirrors) { IsTemplateRow = isTemplateRow }));

    /// <summary>
    /// Whether a rollup into the cell is kept: the cell is a number of the year an approved month shows, and the rollup is made of more than months
    /// (<see cref="SharedNumberKinds.IsMadeOfMonths(RollupRelation)"/>). What else it reads isn't followed, so it counts as changed.
    /// </summary>
    /// <param name="rollup">The rollup; <c>null</c> - not known.</param>
    /// <param name="table">Table of the cell; <c>null</c> - not known.</param>
    /// <param name="address">Cell.</param>
    /// <param name="rowKey">Its row; <c>null</c> - not known.</param>
    /// <param name="hasMonth">Whether a row belongs to one month.</param>
    /// <param name="isTemplateRow">Whether the template defines a row.</param>
    public bool KeepsRelation(
        RollupRelation? rollup, TableDef? table, CellAddress address, string? rowKey, Func<string, bool> hasMonth, Func<string, bool> isTemplateRow)
        => (rollup is null || !Kinds.IsMadeOfMonths(rollup)) && Shows(table, address, rowKey, hasMonth, isTemplateRow);

    /// <summary>Whether the cell is a number of the year that an approved month shows.</summary>
    /// <param name="table">Table of the cell; <c>null</c> - not known.</param>
    /// <param name="address">Cell.</param>
    /// <param name="rowKey">Its row; <c>null</c> - not known.</param>
    /// <param name="hasMonth">Whether a row belongs to one month.</param>
    /// <param name="isTemplateRow">Whether the template defines a row.</param>
    public bool Shows(TableDef? table, CellAddress address, string? rowKey, Func<string, bool> hasMonth, Func<string, bool> isTemplateRow)
        => table is not null && rowKey is not null
           && AnnualPeriodRule.IsKeptOnce(table.LayoutKind)
           && table.Columns.Any(c => c.Id == address.ColumnDefId && !c.IsMonthColumn)
           && !hasMonth(rowKey)
           && IsApproved(table.SheetDefId, address.ColumnDefId, address.TableRowId, isTemplateRow(rowKey));

    /// <summary>Whether something a number of months reads beside the months is another one than at the approval, in any row the number may take it from.</summary>
    /// <param name="sheetDefId">Sheet of the number.</param>
    /// <param name="formulaDefId">Its formula.</param>
    /// <param name="writtenNow">Whether this pass itself writes another value into a shared cell; a row of <c>null</c> - in any row.</param>
    public bool ChangedForEveryRow(int sheetDefId, int formulaDefId, Func<SharedRead, bool> writtenNow)
    {
        ArgumentNullException.ThrowIfNull(writtenNow);

        var inputs = Kinds.InputsOf(formulaDefId);
        if (inputs.Unknown)
        {
            return true;
        }

        if (inputs.Cells.Count == 0 && inputs.ManualCells.Count == 0 && inputs.RegistryFormulas.Count == 0)
        {
            return false;
        }

        return !_asked.Contains(formulaDefId)
               || !_changes.TryGetValue(sheetDefId, out var changes)
               || inputs.RegistryFormulas.Overlaps(changes.Formulas)
               || inputs.Cells.Any(c => !c.OwnRow && writtenNow(c))
               || inputs.Cells.Concat(inputs.ManualCells).Any(c => !c.OwnRow
                   && (c.RowKey is null ? changes.Columns.Contains(c.ColumnDefId) : changes.Cells.Contains((c.RowKey, c.ColumnDefId))));
    }

    /// <summary>The same for what it takes from its own row.</summary>
    /// <param name="sheetDefId">Sheet of the number.</param>
    /// <param name="formulaDefId">Its formula.</param>
    /// <param name="rowKey">Row of the number.</param>
    /// <param name="writtenNow">As in <see cref="ChangedForEveryRow"/>.</param>
    public bool ChangedForRow(int sheetDefId, int formulaDefId, string rowKey, Func<SharedRead, bool> writtenNow)
        => Kinds.InputsOf(formulaDefId).Cells.Any(c => c.OwnRow && writtenNow(c with { RowKey = rowKey, OwnRow = false }))
           || (_changes.TryGetValue(sheetDefId, out var changes)
               && Kinds.InputsOf(formulaDefId).Cells.Concat(Kinds.InputsOf(formulaDefId).ManualCells)
                   .Any(c => c.OwnRow && changes.Cells.Contains((rowKey, c.ColumnDefId))));

    /// <summary>Whether a month was approved after the states were read: the numbers were calculated without knowing it.</summary>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Month that is approved now.</param>
    public bool IsNewApproval(int sheetDefId, int periodKey)
        => !_approvals.TryGetValue(sheetDefId, out var approvals) || !approvals.Exists(a => a.PeriodKey == periodKey);

    /// <summary>What changed since the oldest approval of a sheet.</summary>
    private sealed record Changes(IReadOnlySet<(string RowKey, int ColumnDefId)> Cells, IReadOnlySet<int> Columns, IReadOnlySet<int> Formulas);
}

/// <summary>Which cells of one formula the pass keeps. Made where the formula is calculated: everything it reads is worked out by then.</summary>
internal sealed class SharedNumberGuard
{
    private readonly SharedNumberLocks _locks;
    private readonly TableDef _table;
    private readonly int _formulaDefId;
    private readonly SharedNumberKind _kind;
    private readonly bool _changed;
    private readonly HashSet<int> _sharedColumns;
    private readonly Func<string, bool> _hasMonth;
    private readonly IReadOnlySet<CellAddress> _marked;
    private readonly Func<SharedRead, bool> _writtenNow;

    private SharedNumberGuard(
        SharedNumberLocks locks, TableDef table, int formulaDefId, SharedNumberKind kind, Func<string, bool> hasMonth,
        IReadOnlySet<CellAddress> marked, Func<SharedRead, bool> writtenNow)
    {
        (_locks, _table, _formulaDefId, _kind, _hasMonth, _marked, _writtenNow) = (locks, table, formulaDefId, kind, hasMonth, marked, writtenNow);
        _changed = kind == SharedNumberKind.OfMonths && locks.ChangedForEveryRow(table.SheetDefId, formulaDefId, writtenNow);
        _sharedColumns = table.Columns.Where(c => !c.IsDeleted && !c.IsMonthColumn).Select(c => c.Id).ToHashSet();
    }

    /// <summary>The guard of a formula; <c>null</c> - it writes no shared number that has to be kept.</summary>
    /// <param name="locks">Approved months; <c>null</c> - the pass has none to respect.</param>
    /// <param name="table">Table of the formula.</param>
    /// <param name="formulaDefId">Formula.</param>
    /// <param name="hasMonth">Whether a row of the table belongs to one month.</param>
    /// <param name="marked">Shared cells that were kept already.</param>
    /// <param name="writtenNow">As in <see cref="SharedNumberLocks.ChangedForEveryRow"/>.</param>
    public static SharedNumberGuard? For(
        SharedNumberLocks? locks, TableDef table, int formulaDefId, Func<string, bool> hasMonth, IReadOnlySet<CellAddress> marked,
        Func<SharedRead, bool> writtenNow)
        => locks is not null && AnnualPeriodRule.IsKeptOnce(table.LayoutKind) && locks.HasApproved(table.SheetDefId)
           && locks.Kinds.Kind(formulaDefId) is var kind and not (SharedNumberKind.None or SharedNumberKind.Total)
            ? new SharedNumberGuard(locks, table, formulaDefId, kind, hasMonth, marked, writtenNow)
            : null;

    /// <summary>Whether the cell keeps its number.</summary>
    /// <param name="address">Cell.</param>
    /// <param name="rowKey">Its row.</param>
    /// <param name="isTemplateRow">The template defines the row.</param>
    public bool Keeps(CellAddress address, string rowKey, bool isTemplateRow)
        => _sharedColumns.Contains(address.ColumnDefId)
           && !_hasMonth(rowKey)
           && _locks.IsApproved(_table.SheetDefId, address.ColumnDefId, address.TableRowId, isTemplateRow)
           && SheetWriteRule.KeepsShared(
               _kind,
               _changed || _marked.Contains(address)
               || (_kind == SharedNumberKind.OfMonths && _locks.ChangedForRow(_table.SheetDefId, _formulaDefId, rowKey, _writtenNow)));
}
