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
    /// <summary>
    /// The computed columns of the version that neither a formula nor a rollup nor a methodology fills. Without a column that has no formula nothing is asked
    /// of the database, and the answer is good for the revision; a binding or a relation may change without a new one, so then it is kept for the short time.
    /// </summary>
    private async Task<IReadOnlyList<ColumnWithoutFormula>> ColumnsWithoutFormulaAsync(TemplateVersionSnapshot snapshot, CancellationToken ct)
    {
        if (formulaOverrides is null)
        {
            return [];
        }

        var unfilled = await metadata
            .GetDerivedAsync(
                snapshot.TemplateVersionId, "p61-columns-without-formula",
                async token => ColumnsWithoutFormula.In(snapshot) is { Count: > 0 } columns
                    ? new UnfilledColumns(await formulaOverrides.WithoutFillerAsync(columns, token).ConfigureAwait(false), HaveAllFormulas: false)
                    : new UnfilledColumns([], HaveAllFormulas: true),
                ct, shortLived: answer => !answer.HaveAllFormulas)
            .ConfigureAwait(false);
        return unfilled.Columns;
    }

    private sealed record UnfilledColumns(IReadOnlyList<ColumnWithoutFormula> Columns, bool HaveAllFormulas);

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
