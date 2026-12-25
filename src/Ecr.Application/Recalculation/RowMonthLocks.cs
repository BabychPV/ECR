// src/Ecr.Application/Recalculation/RowMonthLocks.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Recalculation;

/// <summary>
/// fx-month-rows-two-numbers: a year table with its months in rows is kept once and calculated in one pass, but each row is protected by its
/// own month. ⛔ The states are read BEFORE the pass: a row of an approved month keeps its number, and the rows after it calculate with that
/// number, not with the one it would have today. The write asks the states again under the locks.
/// </summary>
/// <param name="PeriodOfRow">Rows with a month of the project's year; the others are shared by the year.</param>
/// <param name="Kept">Rows this pass must not write.</param>
/// <param name="Approved">Those of <paramref name="Kept"/> whose month is approved: they get a mark when today they would have another number.</param>
/// <param name="LatePeriods">Months a value is written to late (<see cref="PeriodState.Grace"/>).</param>
internal sealed record RowMonthLocks(
    IReadOnlyDictionary<(int TableDefId, string RowKey), int> PeriodOfRow,
    IReadOnlySet<(int TableDefId, string RowKey)> Kept,
    IReadOnlySet<(int TableDefId, string RowKey)> Approved,
    IReadOnlySet<int> LatePeriods)
{
    /// <summary>The locks of the pass; <c>null</c> - no table of it holds months in rows, and nothing was read.</summary>
    /// <param name="snapshot">Version.</param>
    /// <param name="tables">Tables of the pass that are kept once for the year.</param>
    /// <param name="year">Months of the year.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="workflow">States of the sheets.</param>
    /// <param name="periods">States of the months.</param>
    /// <param name="writable">Whether this pass writes a sheet in that state.</param>
    /// <param name="submitted">
    /// The sheet and the month being submitted: the pass writes no row of its other months, so what is worked out from them has to take the
    /// numbers they show.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>Two commands, however many rows and months there are.</remarks>
    public static async Task<RowMonthLocks?> ReadAsync(
        TemplateVersionSnapshot snapshot, IEnumerable<TableDef> tables, IReadOnlyList<int> year, long documentId,
        IWorkflowStore? workflow, IPeriodStore periods, Func<DocumentStatus, int, bool> writable,
        (int SheetDefId, int PeriodKey)? submitted, CancellationToken ct)
    {
        var periodOfRow = new Dictionary<(int, string), int>();
        var sheetOf = new Dictionary<int, int>();
        foreach (var table in tables)
        {
            foreach (var row in table.Rows)
            {
                if (RowMonths.Of(snapshot, table.Id, row.RowKeyValue) is { } month
                    && year.FirstOrDefault(p => p % 100 == month) is var period and not 0)
                {
                    periodOfRow[(table.Id, row.RowKeyValue)] = period;
                    sheetOf[table.Id] = table.SheetDefId;
                }
            }
        }

        if (periodOfRow.Count == 0)
        {
            return null;
        }

        var months = periodOfRow.Values.Distinct().Order().ToList();
        var sheets = workflow is null
            ? new Dictionary<int, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>()
            : await workflow.GetSheetsForPeriodsAsync(documentId, months, ct).ConfigureAwait(false);
        var kept = sheets
            .SelectMany(m => m.Value.Where(s => s.SheetCopyId is null && !writable(s.Status, s.SheetDefId)).Select(s => (Key: (s.SheetDefId, Period: m.Key), s.Status)))
            .ToDictionary(s => s.Key, s => s.Status);
        var states = await periods.FindPeriodStatesAsync(documentId, months, ct).ConfigureAwait(false);

        return new RowMonthLocks(
            periodOfRow,
            periodOfRow
                .Where(r => kept.ContainsKey((sheetOf[r.Key.Item1], r.Value))
                            || (submitted is { } own && own.SheetDefId == sheetOf[r.Key.Item1] && own.PeriodKey != r.Value))
                .Select(r => r.Key).ToHashSet(),
            periodOfRow.Where(r => kept.TryGetValue((sheetOf[r.Key.Item1], r.Value), out var status) && status == DocumentStatus.Approved)
                .Select(r => r.Key).ToHashSet(),
            states.Where(s => s.Value == PeriodState.Grace).Select(s => s.Key).ToHashSet());
    }
}
