// src/Ecr.Application/Recalculation/ApprovedMonthMarks.cs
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
/// <param name="Rows">Rows of approved months in tables that hold their months in rows; <c>null</c> - the pass has none.</param>
internal sealed record ApprovedMonthMarks(
    IReadOnlyList<FormulaErrorRow> Stored,
    IReadOnlyDictionary<CellAddress, FormulaCellOutcome> Outcomes,
    (int PeriodKey, int TableDefId, int ColumnDefId)? ChangedIn,
    Func<int, bool> IsGone,
    Func<FormulaCellOutcome, bool> HasNumber,
    ApprovedRows? Rows = null)
{
    /// <summary>Some mark was worked out again or lost its cell: it may have to go, although nothing is written.</summary>
    public bool Touched => Stored.Any(m => IsWorkedOut(m) || IsLeftOver(m)) || Rows?.Different.Values.Any(cells => cells.Count > 0) == true;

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
            notWritten = notWritten.Concat(Rows.Different.Select(i => (i.Key, Cells: i.Value.Keys.AsEnumerable())));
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

                var code = HasNumber(outcome) ? FormulaError.ApprovedCode : FormulaError.NotCalculatedCode;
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

    private bool IsLeftOver(FormulaErrorRow mark) => OutcomeOf(mark.Address) is null && IsGone(mark.FormulaDefId);

    private bool IsWorkedOut(FormulaErrorRow mark) => OutcomeOf(mark.Address) is { Kind: null };

    private FormulaCellOutcome? OutcomeOf(CellAddress address)
        => Outcomes.GetValueOrDefault(address) ?? Rows?.WorkedOut.Outcomes.GetValueOrDefault(address);
}

/// <summary>
/// Rows of approved months in a table that is kept once for the year. ⛔ They are worked out apart from the pass: neither their numbers nor their
/// errors get into it, because the rows after them calculate with the approved number.
/// </summary>
/// <param name="Keys">The rows.</param>
internal sealed record ApprovedRows(IReadOnlySet<(int TableDefId, string RowKey)> Keys)
{
    /// <summary>What the rows would be today.</summary>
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

    /// <summary>The cells of one instance.</summary>
    /// <param name="instanceId">Instance.</param>
    public Dictionary<CellAddress, CellRecord> CellsOf(long instanceId)
        => Different.TryGetValue(instanceId, out var cells) ? cells : Different[instanceId] = [];
}
