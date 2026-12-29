// src/Ecr.Application/Sources/CellFillerRefusals.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;

namespace Ecr.Application.Sources;

/// <summary>The refusal of a second machine on a cell (<c>409 ECR-INT-0409</c>): it names the column, the row and what fills them.</summary>
internal static class CellFillerRefusals
{
    /// <summary>
    /// Refuses if something of the asked kinds fills one of the cells already. In the transaction that saves the filler, before it is saved: nobody else sets
    /// one up in this table until the commit, and what was committed meanwhile is seen.
    /// </summary>
    /// <param name="fillers">Port; <c>null</c> - no check (a handler built by hand in a test).</param>
    /// <param name="columnDefIds">Columns of one table.</param>
    /// <param name="rowKey">Row; <c>null</c> - the rows of the whole column.</param>
    /// <param name="counts">Which kinds count.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="sooner">
    /// The refusal the handler gives before its transaction, asked again when something is found: an equal request saved between the two would
    /// otherwise be told as a stranger that fills the cell. <c>null</c> from it - the general refusal.
    /// </param>
    /// <exception cref="BusinessRuleException">The cell is filled.</exception>
    public static async Task HoldFreeAsync(
        ICellFillers? fillers, IReadOnlyCollection<int> columnDefIds, string? rowKey, Func<CellFillerKind, bool> counts, CancellationToken ct,
        Func<IReadOnlyList<CellFiller>, CancellationToken, Task<BusinessRuleException?>>? sooner = null)
    {
        if (fillers is null || columnDefIds.Count == 0)
        {
            return;
        }

        await fillers.HoldAsync(columnDefIds, ct).ConfigureAwait(false);
        var found = await fillers.FindAsync(columnDefIds, rowKey, ct).ConfigureAwait(false);
        if (found.FirstOrDefault(f => counts(f.Kind)) is { } first)
        {
            throw (sooner is null ? null : await sooner(found, ct).ConfigureAwait(false)) ?? Of(first, rowKey);
        }
    }

    /// <summary>The refusal for one thing found.</summary>
    /// <param name="filler">What fills the cell.</param>
    /// <param name="rowKey">The asked row; <c>null</c> - the whole column.</param>
    public static BusinessRuleException Of(CellFiller filler, string? rowKey)
    {
        var row = rowKey ?? filler.RowKey;
        var key = (filler.Kind, row) switch
        {
            (CellFillerKind.Formula, not null) => "err.ECR-INT-0409.cellFilledByFormula",
            (CellFillerKind.Formula, null) => "err.ECR-INT-0409.columnFilledByFormula",
            (CellFillerKind.Binding, _) => "err.ECR-INT-0409.cellFilledByBinding",
            (CellFillerKind.Mapping, _) => "err.ECR-INT-0409.cellFilledByMapping",
            (CellFillerKind.RowWindow, not null) => "err.ECR-INT-0409.cellFilledByRowWindow",
            (CellFillerKind.RowWindow, null) => "err.ECR-INT-0409.columnFilledByRowWindow",
            _ => "err.ECR-INT-0409.columnFilledByEvents",
        };
        var details = new Dictionary<string, object?> { ["messageKey"] = key, ["column"] = filler.Column };
        if (row is not null)
        {
            details["rowKey"] = row;
        }

        return new BusinessRuleException(
            ErrorCodes.EntityFieldMapStateConflict,
            $"Column \"{filler.Column}\"{(row is null ? string.Empty : $", row \"{row}\"")} is filled already ({filler.Kind}).",
            details);
    }
}
