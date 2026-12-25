// src/Ecr.Infrastructure/Jobs/RecalculationJob.YearResults.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-year-result-approved-month: a methodology result in a column without a month is one number for the whole year. It is worked out in the
/// first month and shown in every month, so an approved month of the sheet keeps it as it is, like a typed shared value
/// (<see cref="DependentMonthsRule"/>). The run goes on: only these cells get their present number again.
/// </summary>
/// <remarks>
/// Other sheets do not count: a template formula never reads a methodology result, and an approved sheet with a methodology that reads
/// this one is left out of the run with its own numbers.
/// </remarks>
public sealed partial class RecalculationJob
{
    /// <summary>What one document's run of the first month has to keep, and the sheets that decide it.</summary>
    /// <param name="DocumentId">Document.</param>
    /// <param name="Sheets">Sheets and months whose approval holds a result, in the order of locking.</param>
    /// <param name="Approvals">Their approvals when the run was planned.</param>
    /// <param name="Results">Held results.</param>
    /// <param name="Outputs">All results of the year that the run works out or keeps.</param>
    private sealed record YearResultHold(
        long DocumentId, IReadOnlyList<SheetPeriod> Sheets, IReadOnlySet<SheetMonthApproval> Approvals, IReadOnlyList<HeldYearResults> Results,
        IReadOnlyList<YearOutput> Outputs);

    /// <summary>A bound output of the whole year in one table instance of the first month.</summary>
    /// <param name="TableInstanceId">Table instance.</param>
    /// <param name="Table">Its table.</param>
    /// <param name="MethodologyId">Methodology.</param>
    /// <param name="Output">Output, in capitals.</param>
    /// <param name="ColumnDefId">Column.</param>
    /// <param name="ColumnCode">Its code.</param>
    /// <param name="BindingChanged">The column is bound differently than an approved month holds it.</param>
    /// <param name="Waits">The binding is newer than the approval that decides the column.</param>
    /// <param name="Unused">No other column shows the output, so nobody would see a number that is not held.</param>
    private sealed record YearOutput(
        long TableInstanceId, TableDef Table, int MethodologyId, string Output, int ColumnDefId, string ColumnCode, bool BindingChanged,
        bool Waits, bool Unused);

    /// <summary>
    /// The results of the year this run may not change; <c>null</c> - the run works out no result of the year and no approved month holds one.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="bindings">What the run computes in this month.</param>
    /// <param name="plan">What the run takes over from the present one: that is not held a second time.</param>
    /// <param name="request">Request: an administrator may write approved months too.</param>
    /// <param name="approved">
    /// Approved sheets by month as the run has read them for all months of the document; <c>null</c> - not read. An approval that came later
    /// is found under the locks of the switch (<see cref="GuardYearResultsAsync"/>).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The number of commands does not depend on rows, columns or months. A column may be bound to something else than on the day of the
    /// approval, or to nothing: the number of the methodology of that time stays, the new one waits. "Approved too" does not bring the new
    /// one either: the approval names the methodology it was approved with, as for a month's own columns.
    /// </remarks>
    private async Task<YearResultHold?> HeldYearResultsAsync(
        long documentId, int period, IReadOnlyList<CalculationBindingRef> bindings, BindingPlan plan, RecalculationRequest request,
        Dictionary<int, HashSet<int>>? approved, CancellationToken ct)
    {
        var month = new PeriodKey(period);
        if (documentId <= 0 || monthRouter is not { Enabled: true } || !month.IsValid
            || await monthRouter.GetDocumentAsync(documentId, month, ct).ConfigureAwait(false) is not { } document
            || !monthRouter.RoutesComputedVersion(document.TemplateVersionId)
            || await monthRouter.AnchorOfAsync(document.ProjectId, month.Year, ct).ConfigureAwait(false) != month)
        {
            return null;
        }

        var tables = (await VersionTablesAsync(document.TemplateVersionId, ct).ConfigureAwait(false))
            .Where(t => monthRouter.AppliesToTable(t))
            .ToDictionary(t => t.Id);
        var columns = tables.Values
            .SelectMany(t => t.Columns)
            .Where(c => c is { DataType: CellDataType.Calculated, IsMonthColumn: false, IsDeleted: false })
            .ToDictionary(c => c.Id, c => c.Code);
        if (columns.Count == 0)
        {
            return null;
        }

        var computed = bindings.ToHashSet();
        var lines = await ApprovedBindingReads.OfYearColumnsAsync(db, documentId, period, columns.Keys, ct).ConfigureAwait(false);
        bool IsComputed(ApprovedBindingReads.YearLine l) => computed.Contains(new CalculationBindingRef(l.TableInstanceId, l.MethodologyId));
        var outputs = YearOutputs(
            lines.FindAll(l => tables.ContainsKey(l.TableDefId)), tables, columns,
            l => IsComputed(l) || (l.Held && !plan.CarriesOver(period, l.TableInstanceId, l.MethodologyId)));
        if (outputs.Count == 0)
        {
            return null;
        }

        var year = await OwnerYearKeysAsync(document.ProjectId, month.Year, ct).ConfigureAwait(false);
        var sheets = outputs.Select(o => o.Table.SheetDefId).Distinct().Order().ToList();
        List<SheetPeriod> locks = [.. sheets.SelectMany(s => year.Order().Select(p => new SheetPeriod(s, null, p)))];

        var noneApproved = approved is not null && !year.Exists(p => approved.TryGetValue(p, out var of) && of.Overlaps(sheets));
        var approvals = noneApproved ? [] : await HoldingApprovalsAsync(documentId, sheets, year, request, ct).ConfigureAwait(false);
        List<HeldYearResults> results = [];
        if (request.IncludeApproved && outputs.Exists(o => o.BindingChanged))
        {
            // The run works out an approved month with the methodology of its approval; what it does not work out stays. An output that
            // stays for one column stays as a whole: it is one number in the run.
            var staying = outputs
                .Where(o => o.BindingChanged
                            && (o.Waits || !computed.Contains(new CalculationBindingRef(o.TableInstanceId, o.MethodologyId))))
                .Select(o => (o.TableInstanceId, o.MethodologyId, o.Output))
                .ToHashSet();
            var all = await HoldingApprovalsAsync(documentId, sheets, year, request with { IncludeApproved = false }, ct).ConfigureAwait(false);
            results.AddRange(await HeldResultsAsync(
                    documentId, period, outputs.FindAll(o => staying.Contains((o.TableInstanceId, o.MethodologyId, o.Output))), all, request, ct)
                .ConfigureAwait(false));
            results.AddRange(await HeldResultsAsync(
                    documentId, period, outputs.FindAll(o => !staying.Contains((o.TableInstanceId, o.MethodologyId, o.Output))), approvals,
                    request, ct)
                .ConfigureAwait(false));
        }
        else if (approvals.Count > 0)
        {
            results.AddRange(await HeldResultsAsync(documentId, period, outputs, approvals, request, ct).ConfigureAwait(false));
        }

        return new YearResultHold(documentId, locks, approvals.ToHashSet(), results, [.. outputs.Where(o => !o.Waits)]);
    }

    /// <summary>
    /// The outputs of the run for the columns of the whole year. A column that an approved month decides takes the held ones; a present
    /// binding that the approval does not hold waits.
    /// </summary>
    /// <param name="lines">All present and held bindings of these columns: they decide together whether the binding has changed.</param>
    /// <param name="tables">Tables.</param>
    /// <param name="columns">Codes of the columns.</param>
    /// <param name="ofRun">Whether the run writes the result; what it takes over whole from the present run needs no holding.</param>
    private static List<YearOutput> YearOutputs(
        List<ApprovedBindingReads.YearLine> lines, Dictionary<int, TableDef> tables, Dictionary<int, string> columns,
        Func<ApprovedBindingReads.YearLine, bool> ofRun)
    {
        static (int, string, string) Binding(ApprovedBindingReads.YearLine l) => (l.MethodologyId, l.OutputCode.ToUpperInvariant(), l.MatchJson);

        List<YearOutput> outputs = [];
        foreach (var column in lines.GroupBy(l => (l.TableInstanceId, l.ColumnDefId)))
        {
            var held = column.Where(l => l.Held).Select(Binding).ToHashSet();
            var present = column.Where(l => !l.Held).Select(Binding).ToHashSet();
            var changed = held.Count > 0 && !held.SetEquals(present);
            outputs.AddRange(column
                .Where(l => l.MethodologyId != 0 && ofRun(l))
                .Select(l => new YearOutput(
                    l.TableInstanceId, tables[l.TableDefId], l.MethodologyId, l.OutputCode.ToUpperInvariant(), l.ColumnDefId,
                    columns[l.ColumnDefId], changed, Waits: held.Count > 0 && !held.Contains(Binding(l)), Unused: changed && !l.Used))
                .Distinct());
        }

        return outputs;
    }

    /// <summary>
    /// The approvals that hold a result: of the original sheets (a copy keeps results of its own), and when an administrator confirmed
    /// "approved too" only the later ones, which nobody confirmed (<see cref="ApprovedAfterConfirmationAsync"/>).
    /// </summary>
    private async Task<List<SheetMonthApproval>> HoldingApprovalsAsync(
        long documentId, List<int> sheets, List<int> months, RecalculationRequest request, CancellationToken ct)
    {
        if (request is { IncludeApproved: true, OverrideConfirmedAt: null })
        {
            return [];
        }

        var approvals = await SheetMonthApprovals.OfOriginalsAsync(db, documentId, sheets, months, ct).ConfigureAwait(false);
        if (approvals.Count == 0 || request is not { IncludeApproved: true, OverrideConfirmedAt: { } confirmedAt })
        {
            return approvals;
        }

        var later = (await db.ApprovalStates
                .AsNoTracking()
                .Where(a => a.DocumentId == documentId && a.SheetCopyId == null && a.Status == DocumentStatus.Approved
                            && a.ApprovedAt > confirmedAt && sheets.Contains(a.SheetDefId) && months.Contains(a.PeriodKey))
                .Select(a => new { a.SheetDefId, a.PeriodKey })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(a => (a.SheetDefId, a.PeriodKey))
            .ToHashSet();
        return approvals.FindAll(a => later.Contains((a.SheetDefId, a.PeriodKey)));
    }

    /// <summary>The held results with their present numbers.</summary>
    private async Task<List<HeldYearResults>> HeldResultsAsync(
        long documentId, int period, List<YearOutput> outputs, List<SheetMonthApproval> approvals, RecalculationRequest request,
        CancellationToken ct)
    {
        if (approvals.Count == 0 || outputs.Count == 0)
        {
            return [];
        }

        // A column added after an approval is not held by it. An output that one covered column shows is held for all: it is one number.
        var notCovered = await ColumnsAddedAfterAsync(documentId, outputs, approvals, ct).ConfigureAwait(false);
        bool Holds(SheetMonthApproval a, YearOutput o)
            => a.SheetDefId == o.Table.SheetDefId && !notCovered.Contains((a.SheetDefId, a.PeriodKey, o.ColumnDefId));

        var held = outputs
            .GroupBy(o => (o.TableInstanceId, o.MethodologyId, o.Output))
            .Where(g => g.Any(o => approvals.Exists(a => Holds(a, o))))
            .SelectMany(g => g)
            .GroupBy(o => (o.TableInstanceId, o.MethodologyId))
            .ToList();
        var tableOf = held.Select(g => g.First()).DistinctBy(o => o.TableInstanceId).ToDictionary(o => o.TableInstanceId, o => o.Table);
        var late = await LateRowsAsync(documentId, period, tableOf, approvals, ct).ConfigureAwait(false);
        var monthOf = RowMonths.Resolve(tableOf.Values.DistinctBy(t => t.Id).Where(RowMonths.Has).SelectMany(t => t.Rows));

        // A row that no approved month shows: it belongs to another month, or it was added after every approval.
        bool IsFree(TableDef table, long instance, string row)
        {
            var holding = approvals.Where(a => a.SheetDefId == table.SheetDefId);
            if (monthOf.TryGetValue((table.Id, row), out var ofRow))
            {
                holding = holding.Where(a => a.PeriodKey % 100 == ofRow);
            }

            if (late.TryGetValue((instance, row), out var added))
            {
                var year = new RowOfYear(table.SheetDefId, null, added.RowId, added.Mirrors);
                holding = holding.Where(a => !LateRowRule.IsLate(a, year));
            }

            return !holding.Any();
        }

        var numbers = await PresentNumbersAsync(documentId, period, [.. held.SelectMany(g => g)], ct).ConfigureAwait(false);
        var results = new List<HeldYearResults>(held.Count);
        foreach (var group in held)
        {
            var (instance, methodology) = group.Key;
            var table = tableOf[instance];
            HashSet<string> free =
            [
                .. monthOf.Keys.Where(k => k.TableDefId == table.Id).Select(k => k.RowKey)
                    .Concat(late.Keys.Where(k => k.TableInstanceId == instance).Select(k => k.RowKey))
                    .Where(r => IsFree(table, instance, r)),
            ];
            List<int> months = [.. approvals.Where(a => group.Any(o => Holds(a, o))).Select(a => a.PeriodKey % 100).Distinct().Order()];
            results.Add(new HeldYearResults(
                instance, methodology, ColumnsOf(group.Where(o => !o.Waits)), free, [.. numbers[group.Key]], months,
                group.Where(o => o.BindingChanged).Select(o => o.ColumnCode).ToHashSet(StringComparer.OrdinalIgnoreCase),
                ColumnsOf(group.Where(o => o.Waits)),
                group.GroupBy(o => o.Output).Where(o => o.All(x => x.Unused)).Select(o => o.Key).ToHashSet(StringComparer.OrdinalIgnoreCase),
                Told: request.SheetDefId is not { } scope || scope == table.SheetDefId));
        }

        return results;

        static Dictionary<string, IReadOnlyList<string>> ColumnsOf(IEnumerable<YearOutput> outputs)
            => outputs
                .GroupBy(o => o.Output, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(o => o.Key, o => (IReadOnlyList<string>)[.. o.Select(x => x.ColumnCode).Distinct()], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The columns of the outputs that were added to the template after an approval (<see cref="LateColumnRule"/>), with its sheet and month;
    /// one command.
    /// </summary>
    private async Task<HashSet<(int SheetDefId, int PeriodKey, int ColumnDefId)>> ColumnsAddedAfterAsync(
        long documentId, List<YearOutput> outputs, List<SheetMonthApproval> approvals, CancellationToken ct)
    {
        var columns = outputs.Select(o => o.ColumnDefId).Distinct().ToList();
        var months = approvals.Select(a => a.PeriodKey).Distinct().ToList();
        return (await (
                    from m in db.ApprovedLateColumns.AsNoTracking()
                    join a in db.ApprovalStates.AsNoTracking() on m.ApprovalStateId equals a.Id
                    where a.DocumentId == documentId && a.SheetCopyId == null && a.Status == DocumentStatus.Approved
                          && months.Contains(a.PeriodKey) && columns.Contains(m.ColumnDefId)
                    select new { a.SheetDefId, a.PeriodKey, m.ColumnDefId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(m => (m.SheetDefId, m.PeriodKey, m.ColumnDefId))
            .ToHashSet();
    }

    /// <summary>
    /// Rows that may be newer than an approval of the year, with the ids of their mirrors in the approved months
    /// (<see cref="LateRowRule"/>); no command when no approval has a row mark.
    /// </summary>
    private async Task<Dictionary<(long TableInstanceId, string RowKey), (long RowId, IReadOnlyDictionary<int, long> Mirrors)>> LateRowsAsync(
        long documentId, int period, Dictionary<long, TableDef> tableOf, List<SheetMonthApproval> approvals, CancellationToken ct)
    {
        if (!approvals.Exists(a => a.RowMark is not null))
        {
            return [];
        }

        var mark = approvals.Min(a => a.RowMark ?? long.MaxValue);
        var ids = tableOf.Keys.ToList();
        var months = approvals.Select(a => a.PeriodKey).Distinct().ToList();
        var rows = await db.TableRows
            .AsNoTracking()
            .Where(r => r.PeriodKeyValue == period && ids.Contains(r.TableInstanceId) && !r.IsDeleted && r.RowDefId == null && r.Id > mark)
            .Select(r => new { r.TableInstanceId, r.RowKeyValue, r.Id })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var tables = tableOf.Values.Select(t => t.Id).Distinct().ToList();
        var keys = rows.Select(r => r.RowKeyValue).Distinct().ToList();
        var mirrors = (await (
                    from i in db.TableInstances.AsNoTracking()
                    join m in db.TableRows.AsNoTracking()
                        on new { i.PeriodKeyValue, TableInstanceId = i.Id } equals new { m.PeriodKeyValue, m.TableInstanceId }
                    where i.DocumentId == documentId && i.SheetCopyId == null && tables.Contains(i.TableDefId)
                          && months.Contains(i.PeriodKeyValue) && !m.IsDeleted && keys.Contains(m.RowKeyValue)
                    select new { i.TableDefId, m.RowKeyValue, m.PeriodKeyValue, m.Id })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(m => (m.TableDefId, m.RowKeyValue));
        return rows.ToDictionary(
            r => (r.TableInstanceId, r.RowKeyValue),
            r => (r.Id, (IReadOnlyDictionary<int, long>)mirrors[(tableOf[r.TableInstanceId].Id, r.RowKeyValue)]
                .ToDictionary(m => m.PeriodKeyValue, m => m.Id)));
    }

    /// <summary>The numbers of the present run of the month.</summary>
    private async Task<ILookup<(long TableInstanceId, int MethodologyId), KeptYearResult>> PresentNumbersAsync(
        long documentId, int period, IReadOnlyList<YearOutput> of, CancellationToken ct)
    {
        var runs = await PresentRunsAsync(documentId, period, ct).ConfigureAwait(false);
        return await NumbersOfRunsAsync(documentId, period, runs, of, ct).ConfigureAwait(false);
    }

    private async Task<List<long>> PresentRunsAsync(long documentId, int period, CancellationToken ct)
        =>
        [
            .. CurrentRunSelection
                .Effective(await CurrentRunSelection.RunsOfDocumentAsync(db, documentId, ct).ConfigureAwait(false), documentId, period)
                .Select(r => r.Id),
        ];

    private async Task<ILookup<(long TableInstanceId, int MethodologyId), KeptYearResult>> NumbersOfRunsAsync(
        long documentId, int period, List<long> runs, IReadOnlyList<YearOutput> of, CancellationToken ct)
    {
        var instances = of.Select(o => o.TableInstanceId).Distinct().ToList();
        var outputs = of.Select(o => o.Output).Distinct().ToList();
        return (await (
                    from r in db.CalculationResults.AsNoTracking()
                    join v in db.MethodologyVersions.AsNoTracking() on r.MethodologyVersionId equals v.Id
                    where r.PeriodKey == period && r.DocumentId == documentId && runs.Contains(r.CalculationRunId)
                          && r.TableInstanceId != null && instances.Contains(r.TableInstanceId.Value) && outputs.Contains(r.OutputCode)
                    select new
                    {
                        Instance = r.TableInstanceId!.Value,
                        v.MethodologyId,
                        r.SourceRowKey,
                        r.MethodologyVersionId,
                        r.SubstanceEntryId,
                        r.OutputCode,
                        r.Value,
                        r.UnitId,
                        r.Kind,
                    })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(
                r => (r.Instance, r.MethodologyId),
                r => new KeptYearResult(
                    r.SourceRowKey,
                    new CalculationOutputValue(
                        r.MethodologyVersionId, (int?)r.SubstanceEntryId, r.OutputCode, r.Value, r.UnitId, r.Kind)));
    }

    /// <summary>
    /// Takes the calculation steps of the numbers that stay over from the present runs, before they are replaced and removed: the origin of
    /// an approved number stays readable.
    /// </summary>
    /// <param name="runId">New run, not the present one yet.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="holds">The results of the year of the run's documents.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task CarryOverHeldStepsAsync(long runId, int period, List<YearResultHold> holds, CancellationToken ct)
    {
        foreach (var hold in holds.Where(h => h.Results.Any(r => r.Kept.Count > 0)))
        {
            _ = await HeldStepCarryOver
                .CopyAsync(
                    db, runId, hold.DocumentId, period, await PresentRunsAsync(hold.DocumentId, period, ct).ConfigureAwait(false), hold.Results, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The months whose sheet shows a result of the year that the new run changes: the submitted ones, for the mark "recalculated after
    /// submission", and with "approved too" the approved ones, for their journal. The month of the run itself is compared with all its
    /// results by <see cref="ResultChangesAsync"/>.
    /// </summary>
    /// <param name="runId">New run, not the present one yet.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="holds">The results of the year of the run's documents.</param>
    /// <param name="request">Request of the run.</param>
    /// <param name="held">States of the sheets the switch holds.</param>
    /// <param name="changes">Where the changed sheets go.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task YearResultChangesAsync(
        long runId, int period, List<YearResultHold> holds, RecalculationRequest request, HeldSheetStates held, SubmittedSheetChanges changes,
        CancellationToken ct)
    {
        var numbers = new Dictionary<int, Dictionary<(long DocumentId, int SheetDefId, long CopyKey), int>>();
        foreach (var hold in holds)
        {
            var shown = (await StatesOfYearAsync(hold, held, ct).ConfigureAwait(false))
                .FindAll(s => s.PeriodKey != period
                              && (s.Status == DocumentStatus.Submitted || (request.IncludeApproved && s.Status == DocumentStatus.Approved)));
            if (shown.Count == 0)
            {
                continue;
            }

            var before = await PresentNumbersAsync(hold.DocumentId, period, hold.Outputs, ct).ConfigureAwait(false);
            var after = await NumbersOfRunsAsync(hold.DocumentId, period, [runId], hold.Outputs, ct).ConfigureAwait(false);
            var monthOf = RowMonths.Resolve(hold.Outputs.Select(o => o.Table).DistinctBy(t => t.Id).Where(RowMonths.Has).SelectMany(t => t.Rows));
            var changed = hold.Outputs
                .GroupBy(o => (o.TableInstanceId, o.MethodologyId))
                .SelectMany(g =>
                {
                    var now = after[g.Key].Select(Number).ToHashSet();
                    now.SymmetricExceptWith(before[g.Key].Select(Number));
                    return now.Select(n => (g.First().Table, n.Row, n.Output)).Distinct();
                })
                .ToList();
            foreach (var month in shown)
            {
                var count = changed.Count(c => c.Table.SheetDefId == month.SheetDefId
                                               && (!monthOf.TryGetValue((c.Table.Id, c.Row), out var of) || of == month.PeriodKey % 100));
                if (count == 0)
                {
                    continue;
                }

                changes.Add(hold.DocumentId, month.PeriodKey, month.SheetDefId, sheetCopyId: null);
                if (month.Status == DocumentStatus.Submitted)
                {
                    if (!numbers.TryGetValue(month.PeriodKey, out var ofMonth))
                    {
                        numbers[month.PeriodKey] = ofMonth = [];
                    }

                    ofMonth[(hold.DocumentId, month.SheetDefId, 0L)] = count;
                }
            }
        }

        foreach (var (month, ofMonth) in numbers.OrderBy(n => n.Key))
        {
            await SubmittedSheetResultNote.WriteAsync(db, clock.UtcNow, month, ofMonth, ct).ConfigureAwait(false);
        }

        static (string Row, string Output, long? Substance, decimal Value, int UnitId) Number(KeptYearResult r)
            => (r.RowKey ?? string.Empty, r.Value.OutputCode.ToUpperInvariant(), r.Value.SubstanceEntryId, r.Value.Value, r.Value.UnitId);
    }

    /// <summary>
    /// Locks the sheets that decide about the results of the year for all months, together with the sheets of the run, in one sorted pass,
    /// and refuses when a month was approved since the run was planned: its numbers would change behind the approval. Only the first sheet is
    /// waited for: a month that is being submitted must not keep the editors of the others waiting; the switch is repeated.
    /// </summary>
    /// <param name="period">Month of the run.</param>
    /// <param name="guards">Sheets of the run.</param>
    /// <param name="holds">What the documents of the run hold.</param>
    /// <param name="request">Request of the run.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The states of all locked sheets, read after the last lock. No sheet is submitted, approved or rejected until the switch ends; a month
    /// may still be reopened or recalled meanwhile. A reopening commits a recalculation of the first month with itself
    /// (<see cref="UnlockedMonthRecalculation.MarkAsync"/>); a recalled month held no number and shows no mark until it is submitted again.
    /// </returns>
    private async Task<HeldSheetStates> GuardYearResultsAsync(
        int period, IReadOnlyList<SheetGuard> guards, List<YearResultHold> holds, RecalculationRequest request, CancellationToken ct)
    {
        var held = new HeldSheetStates();
        foreach (var hold in holds.OrderBy(h => h.DocumentId))
        {
            var own = guards
                .Where(g => g.DocumentId == hold.DocumentId)
                .SelectMany(g => g.Sheets.Select(s => new SheetPeriod(s, null, period)));
            List<SheetPeriod> locks =
            [
                .. hold.Sheets.Union(own).OrderBy(s => s.SheetDefId).ThenBy(s => s.PeriodKey),
            ];
            if (sheetGate is not null)
            {
                var states = await sheetGate.EnterSheetsWaitingForFirstAsync(hold.DocumentId, locks, held.Count > 0, ct).ConfigureAwait(false);
                foreach (var (sheet, state) in locks.Zip(states))
                {
                    held[(hold.DocumentId, sheet)] = state;
                }

                if (!hold.Sheets.Any(s => held[(hold.DocumentId, s)] == DocumentStatus.Approved))
                {
                    continue;
                }
            }

            // Read under the locks. A month reopened meanwhile only keeps the number until its own recalculation; one approved again has
            // another row mark and may hold other rows.
            var sheets = hold.Sheets.Select(s => s.SheetDefId).Distinct().ToList();
            var months = hold.Sheets.Select(s => s.PeriodKey).Distinct().ToList();
            var now = await HoldingApprovalsAsync(hold.DocumentId, sheets, months, request, ct).ConfigureAwait(false);
            if (now.Find(a => !hold.Approvals.Contains(a)) is { } approvedMeanwhile)
            {
                throw StateChanged(hold.DocumentId, approvedMeanwhile.PeriodKey, approvedMeanwhile.SheetDefId);
            }
        }

        return held;
    }

    /// <summary>States of the original sheets that show the results of the year, by month; no command when the switch holds them.</summary>
    private async Task<List<(int SheetDefId, int PeriodKey, DocumentStatus Status)>> StatesOfYearAsync(
        YearResultHold hold, HeldSheetStates held, CancellationToken ct)
    {
        if (hold.Sheets.All(s => held.ContainsKey((hold.DocumentId, s))))
        {
            return [.. hold.Sheets.Select(s => (s.SheetDefId, s.PeriodKey, held[(hold.DocumentId, s)]))];
        }

        var sheets = hold.Sheets.Select(s => s.SheetDefId).Distinct().ToList();
        var months = hold.Sheets.Select(s => s.PeriodKey).Distinct().ToList();
        return
        [
            .. (await db.ApprovalStates
                .AsNoTracking()
                .ExceptWorkflowNone(db)
                .Where(a => a.DocumentId == hold.DocumentId && a.SheetCopyId == null && sheets.Contains(a.SheetDefId) && months.Contains(a.PeriodKey))
                .Select(a => new { a.SheetDefId, a.PeriodKey, a.Status })
                .ToListAsync(ct)
                .ConfigureAwait(false))
                .Select(a => (a.SheetDefId, a.PeriodKey, a.Status)),
        ];
    }

    /// <summary>States of the sheets a switch holds, by document and sheet; empty when it holds none in one pass.</summary>
    private sealed class HeldSheetStates : Dictionary<(long DocumentId, SheetPeriod Sheet), DocumentStatus>;
}
