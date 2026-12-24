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
internal sealed record ApprovedMonthMarks(
    IReadOnlyList<FormulaErrorRow> Stored,
    IReadOnlyDictionary<CellAddress, FormulaCellOutcome> Outcomes,
    (int PeriodKey, int TableDefId, int ColumnDefId)? ChangedIn,
    Func<int, bool> IsGone)
{
    /// <summary>Some mark was worked out again or lost its cell: it may have to go, although nothing is written.</summary>
    public bool Touched => Stored.Any(m => IsWorkedOut(m) || IsLeftOver(m));

    /// <summary>What to write and what to remove.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="different">Cells whose number differs from the stored one.</param>
    /// <param name="kept">Whether a cell is not written because its month is approved.</param>
    /// <param name="instances">Instances of the pass.</param>
    /// <param name="now">Moment of the pass.</param>
    public (IReadOnlyList<FormulaErrorRow> Upserts, IReadOnlyList<CellAddress> Deletes) Change(
        long documentId, IReadOnlyDictionary<long, Dictionary<CellAddress, CellRecord>> different, Func<long, int, bool> kept,
        IReadOnlyList<TableInstanceRef> instances, DateTime now)
    {
        var known = Stored.ToDictionary(m => m.Address);
        var still = new HashSet<CellAddress>();
        var upserts = new List<FormulaErrorRow>();
        foreach (var (instanceId, cells) in different)
        {
            foreach (var address in cells.Keys.Where(a => kept(instanceId, a.ColumnDefId)))
            {
                still.Add(address);
                if (known.ContainsKey(address) || !Outcomes.TryGetValue(address, out var outcome))
                {
                    continue;
                }

                upserts.Add(new FormulaErrorRow(
                    documentId, address.PeriodKey.Value, instanceId, outcome.TableDefId,
                    instances.FirstOrDefault(i => i.TableInstanceId == instanceId)?.SheetCopyId, address.TableRowId, outcome.RowKey,
                    address.ColumnDefId, outcome.FormulaDefId, FormulaError.BlockedKind, FormulaError.ApprovedCode, InputsJson: null,
                    ChangedIn?.PeriodKey, ChangedIn?.TableDefId, ChangedIn is null ? null : outcome.RowKey, ChangedIn?.ColumnDefId, now));
            }
        }

        return (upserts, [.. Stored.Where(m => IsLeftOver(m) || (IsWorkedOut(m) && !still.Contains(m.Address))).Select(m => m.Address)]);
    }

    private bool IsLeftOver(FormulaErrorRow mark) => !Outcomes.ContainsKey(mark.Address) && IsGone(mark.FormulaDefId);

    private bool IsWorkedOut(FormulaErrorRow mark) => Outcomes.TryGetValue(mark.Address, out var outcome) && outcome.Kind is null;
}
