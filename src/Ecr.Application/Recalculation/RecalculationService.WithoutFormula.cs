// src/Ecr.Application/Recalculation/RecalculationService.WithoutFormula.cs
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Recalculation;

/// <content>
/// Point 61: a computed column that nothing fills yields nothing, like a formula without a result. A move takes such numbers out of the open months; those of
/// a month that was submitted, approved or closed then are emptied here, when the month is open again and calculated.
/// </content>
public sealed partial class RecalculationService
{
    /// <summary><see cref="UnfilledColumns"/>; without the store of the typed numbers none.</summary>
    private Task<IReadOnlyList<ColumnWithoutFormula>> ColumnsWithoutFormulaAsync(
        long documentId, TemplateVersionSnapshot snapshot, CancellationToken ct)
        => formulaOverrides is null
            ? Task.FromResult<IReadOnlyList<ColumnWithoutFormula>>([])
            : UnfilledColumns.OfAsync(metadata, formulaOverrides, snapshot, () => periods.FindPeriodKindAsync(documentId, ct), ct);

    /// <summary>Their numbers in this month. A closed month keeps its own, and a number of the year stays while one month of it is closed.</summary>
    private async Task<IReadOnlyList<NumberWithoutFormula>> NumbersWithoutFormulaAsync(
        long documentId, PeriodKey periodKey, PeriodState? state, bool approvals, IReadOnlyList<ColumnWithoutFormula> columns, CancellationToken ct)
    {
        if (state is null or PeriodState.Closed)
        {
            return [];
        }

        var numbers = await formulaOverrides!.ReadNumbersWithoutFormulaAsync(documentId, periodKey, approvals, columns, ct).ConfigureAwait(false);
        var ofYear = columns.Where(c => c.OnceForYear).Select(c => c.TargetColumnDefId).ToHashSet();
        if (!numbers.Any(n => ofYear.Contains(n.ColumnDefId)))
        {
            return numbers;
        }

        // A month the project does not have is no month of the year.
        var year = Enumerable.Range(1, 12).Select(month => (periodKey.Year * 100) + month).ToList();
        var states = await periods.FindPeriodStatesAsync(documentId, year, ct).ConfigureAwait(false);
        return states.Values.Contains(PeriodState.Closed)
            ? [.. numbers.Where(n => !ofYear.Contains(n.ColumnDefId))]
            : numbers;
    }

    /// <summary>Puts them into the pass as empty, before any formula reads them. A cell of another page than this pass writes is left out.</summary>
    /// <returns>The cells that are emptied.</returns>
    private static HashSet<CellAddress> Empty(
        IReadOnlyList<NumberWithoutFormula> numbers, TemplateVersionSnapshot snapshot, PeriodKey periodKey, Dictionary<int, long> instanceByTable,
        Dictionary<int, IReadOnlyDictionary<string, long>> rowIdsByTable, Dictionary<CellKey, ExpressionValue> values,
        Dictionary<long, Dictionary<CellAddress, CellRecord>> byInstance)
    {
        var emptied = new HashSet<CellAddress>();
        foreach (var number in numbers)
        {
            var table = snapshot.ColumnsById[number.ColumnDefId].TableDefId;
            if (!instanceByTable.TryGetValue(table, out var instance)
                || !rowIdsByTable[table].TryGetValue(number.RowKey, out var row) || row != number.TableRowId)
            {
                continue;
            }

            var address = new CellAddress(periodKey, number.TableRowId, number.ColumnDefId);
            values[new CellKey(0, table, number.RowKey, number.ColumnDefId)] = ExpressionValue.Null;
            if (!byInstance.TryGetValue(instance, out var cells))
            {
                byInstance[instance] = cells = [];
            }

            cells[address] = new CellRecord(address, table, new CellValueData { IsEmpty = true, IsCalculated = true });
            emptied.Add(address);
        }

        return emptied;
    }

    /// <summary>
    /// The same question under the locks of the write: a sheet submitted or a month closed since keeps its numbers, and what was calculated after them is
    /// wrong, so the job starts again.
    /// </summary>
    private async Task EnsureStillWithoutFormulaAsync(PendingFormulaWrite pending, CancellationToken ct)
    {
        if (pending.WithoutFormula is not { } without)
        {
            return;
        }

        var (document, period) = (pending.Instance.DocumentId, pending.PeriodKey);
        var state = await periods.FindPeriodStateAsync(document, period.Value, ct).ConfigureAwait(false);
        var now = await NumbersWithoutFormulaAsync(document, period, state, without.Approvals, without.Columns, ct).ConfigureAwait(false);
        var still = now.Select(n => new CellAddress(period, n.TableRowId, n.ColumnDefId)).ToHashSet();
        if (without.Cells.FirstOrDefault(c => !still.Contains(c)) is { ColumnDefId: > 0 } kept)
        {
            var sheet = pending.Tables.Values.First(t => t.Columns.Any(c => c.Id == kept.ColumnDefId)).SheetDefId;
            throw StateChanged(document, period.Value, sheet);
        }
    }
}
