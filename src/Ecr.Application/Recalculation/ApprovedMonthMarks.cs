// src/Ecr.Application/Recalculation/ApprovedMonthMarks.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Recalculation;

/// <summary>
/// fx-approved-month-mark: a value of an open month may be changed while a later month that takes it over is approved (owner, 24.12). The number
/// of the approved month stays; the cell gets a mark. ⛔ By value, not by dependency: the calculation works the approved cells out anyway and
/// drops them, so a mark means "today this would be another number", and it goes as soon as the numbers agree or the month is written again.
/// </summary>
/// <param name="Stored">Marks of the period, as stored.</param>
/// <param name="Outcomes">Every cell this pass worked out.</param>
/// <param name="ChangedIn">The value whose change started the pass; <c>null</c> - not one, or not known.</param>
/// <param name="IsGone">
/// Whether the formula of a cell this pass did not work out would have been calculated by it, or does not exist any more: then the mark is of a
/// cell that is not calculated now. Never true for a pass over a part of the cells.
/// </param>
/// <param name="HasNumber">Whether a cell has a stored number: without one there is nothing approved that could stay.</param>
/// <param name="HasError">Whether a cell has a stored error of its own, which says already that it can't be calculated; <c>null</c> - none has.</param>
/// <param name="Rows">Kept rows of approved months, and kept numbers of the year; <c>null</c> - the pass has none.</param>
/// <param name="Sums">What the relations of the pass gave; <c>null</c> - it has none.</param>
internal sealed record ApprovedMonthMarks(
    IReadOnlyList<FormulaErrorRow> Stored,
    IReadOnlyDictionary<CellAddress, FormulaCellOutcome> Outcomes,
    (int PeriodKey, int TableDefId, int ColumnDefId)? ChangedIn,
    Func<int, bool> IsGone,
    Func<FormulaCellOutcome, bool> HasNumber,
    ApprovedRows? Rows = null,
    Func<CellAddress, bool>? HasError = null,
    RelationSums? Sums = null)
{
    /// <summary>Some mark was worked out again or lost its cell: it may have to go, although nothing is written.</summary>
    public bool Touched => Stored.Any(m => IsWorkedOut(m) || IsLeftOver(m)) || Rows?.Different.Values.Any(cells => cells.Count > 0) == true
                           || NotCalculable().Any();

    /// <summary>What to write and what to remove.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="different">Cells whose number differs from the stored one.</param>
    /// <param name="kept">Whether a cell is not written because its month is approved.</param>
    /// <param name="instances">Instances of the pass.</param>
    /// <param name="now">Moment of the pass.</param>
    public (IReadOnlyList<FormulaErrorRow> Upserts, IReadOnlyList<CellAddress> Deletes) Change(
        long documentId, IReadOnlyDictionary<long, Dictionary<CellAddress, CellRecord>> different, Func<long, CellRecord, bool> kept,
        IReadOnlyList<TableInstanceRef> instances, DateTime now)
    {
        var known = Stored.ToDictionary(m => m.Address);
        var still = new HashSet<CellAddress>();
        var upserts = new List<FormulaErrorRow>();
        var notWritten = different.Select(i => (i.Key, Cells: i.Value.Values.Where(c => kept(i.Key, c)).Select(c => c.Address)));
        if (Rows is not null)
        {
            notWritten = notWritten.Concat(Rows.Different.Select(i => (i.Key, Cells: i.Value.Keys.AsEnumerable())))
                .Concat(NotCalculable().GroupBy(o => o.TableDefId).SelectMany(t => instances.Where(i => i.TableDefId == t.Key).Take(1)
                    .Select(i => (i.TableInstanceId, Cells: t.Select(o => o.Address)))));
        }

        foreach (var (instanceId, cells) in notWritten)
        {
            foreach (var address in cells)
            {
                still.Add(address);
                if (OutcomeOf(address) is not { } outcome)
                {
                    continue;
                }

                var code = Rows?.OfYear.Contains(address) == true ? FormulaError.YearApprovedCode
                    : HasNumber(outcome) || Sums?.WithNumber.Contains(address) == true ? FormulaError.ApprovedCode : FormulaError.NotCalculatedCode;
                if (known.TryGetValue(address, out var mark) && mark.ErrorCode == code)
                {
                    continue;
                }

                upserts.Add(new FormulaErrorRow(
                    documentId, address.PeriodKey.Value, instanceId, outcome.TableDefId,
                    instances.FirstOrDefault(i => i.TableInstanceId == instanceId)?.SheetCopyId, address.TableRowId, outcome.RowKey,
                    address.ColumnDefId, outcome.FormulaDefId, FormulaError.BlockedKind, code, InputsJson: null,
                    ChangedIn?.PeriodKey, ChangedIn?.TableDefId, ChangedIn is null ? null : outcome.RowKey, ChangedIn?.ColumnDefId, now));
            }
        }

        return (upserts, [.. Stored.Where(m => IsLeftOver(m) || (IsWorkedOut(m) && !still.Contains(m.Address))).Select(m => m.Address)]);
    }

    /// <summary>
    /// Kept numbers of the year that can't be calculated today: the number, or the empty cell, stands there, and nothing else would say so. The
    /// error of an empty cell from before the approval stays and says it.
    /// </summary>
    private IEnumerable<FormulaCellOutcome> NotCalculable()
        => Rows is null ? [] : Rows.WorkedOut.Outcomes.Values.Where(o => o.Kind is not null && Rows.OfYear.Contains(o.Address)
                                                                          && (HasNumber(o) || HasError?.Invoke(o.Address) != true));

    private bool IsLeftOver(FormulaErrorRow mark)
        => OutcomeOf(mark.Address) is null && Sums?.NotKnown.Contains(mark.Address) != true && IsGone(mark.FormulaDefId);

    private bool IsWorkedOut(FormulaErrorRow mark) => OutcomeOf(mark.Address) is { Kind: null };

    private FormulaCellOutcome? OutcomeOf(CellAddress address)
        => Outcomes.GetValueOrDefault(address) ?? Rows?.WorkedOut.Outcomes.GetValueOrDefault(address) ?? Sums?.WorkedOut.GetValueOrDefault(address);
}

/// <summary>
/// The cells that a relation between two tables writes. They have no formula, so no outcome of one: without this an approved sum would stay without a
/// mark next to a formula that has it.
/// </summary>
internal sealed class RelationSums
{
    /// <summary>What a mark of such a cell has for a formula: no formula has this id.</summary>
    public const int NoFormula = 0;

    /// <summary>The cells whose number of today is known.</summary>
    public Dictionary<CellAddress, FormulaCellOutcome> WorkedOut { get; } = [];

    /// <summary>The cells that agree with an approved source which this pass did not work out: a stored mark stays, and none is written.</summary>
    public HashSet<CellAddress> NotKnown { get; } = [];

    /// <summary>The cells that have a stored number.</summary>
    public HashSet<CellAddress> WithNumber { get; } = [];

    /// <summary>Takes one cell in.</summary>
    /// <param name="write">What the relation gave.</param>
    /// <param name="rowKey">Row of the cell.</param>
    /// <param name="sourceIsKnown">Whether every marked number of the source was worked out by this pass.</param>
    public void Add(RelationCellWrite write, string rowKey, bool sourceIsKnown)
    {
        var address = write.Record.Address;
        if (write.HadNumber)
        {
            WithNumber.Add(address);
        }

        if (write.Unchanged && !sourceIsKnown)
        {
            NotKnown.Add(address);
            return;
        }

        var table = write.Record.TableDefId;
        WorkedOut[address] = new FormulaCellOutcome(
            new CellKey(0, table, rowKey, address.ColumnDefId), address, table, rowKey, NoFormula, Kind: null, ErrorCode: null, Source: null, InputsJson: null);
    }
}

/// <summary>
/// What an approved month keeps in a table that is kept once for the year: rows of the month, and numbers all months share. ⛔ They are worked
/// out apart from the pass: neither their numbers nor their errors get into it, because what is calculated after them reads the approved number.
/// </summary>
/// <param name="Keys">The rows of approved months.</param>
internal sealed record ApprovedRows(IReadOnlySet<(int TableDefId, string RowKey)> Keys)
{
    /// <summary>Kept cells that all months share (<see cref="SharedNumberLocks"/>).</summary>
    public HashSet<CellAddress> OfYear { get; } = [];

    /// <summary>What the cells would be today.</summary>
    public FormulaErrorTracker WorkedOut { get; } = new();

    /// <summary>Cells whose number differs from the stored one, by instance.</summary>
    public Dictionary<long, Dictionary<CellAddress, CellRecord>> Different { get; } = [];

    /// <summary>Forgets the cells that are no part of what was approved.</summary>
    /// <param name="isNoPart">Whether a cell of an instance is one of them.</param>
    public void LeaveOut(Func<long, CellRecord, bool> isNoPart)
    {
        foreach (var (instanceId, cells) in Different)
        {
            foreach (var address in cells.Where(c => isNoPart(instanceId, c.Value)).Select(c => c.Key).ToList())
            {
                cells.Remove(address);
            }
        }
    }

    /// <summary>A number of the year is written after all, by what comes after its formula: it is no kept cell any more.</summary>
    /// <param name="instanceId">Instance.</param>
    /// <param name="address">Cell.</param>
    public void Release(long instanceId, CellAddress address)
    {
        OfYear.Remove(address);
        WorkedOut.Outcomes.Remove(address);
        if (Different.TryGetValue(instanceId, out var cells))
        {
            cells.Remove(address);
        }
    }

    /// <summary>The cells of one instance.</summary>
    /// <param name="instanceId">Instance.</param>
    public Dictionary<CellAddress, CellRecord> CellsOf(long instanceId)
        => Different.TryGetValue(instanceId, out var cells) ? cells : Different[instanceId] = [];
}
