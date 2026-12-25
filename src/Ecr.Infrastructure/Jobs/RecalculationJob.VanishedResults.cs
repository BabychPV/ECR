// src/Ecr.Infrastructure/Jobs/RecalculationJob.VanishedResults.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-submitted-number-vanished-mark: a methodology that the run neither works out nor takes over leaves its cells empty, because its binding was removed
/// or switched off. The run compares only what it works out, so these numbers are looked up in the present run before it is replaced.
/// </summary>
public sealed partial class RecalculationJob
{
    /// <summary>A submitted sheet and month.</summary>
    /// <param name="DocumentId">Document.</param>
    /// <param name="SheetDefId">Sheet.</param>
    /// <param name="PeriodKey">Month.</param>
    /// <param name="CopyKey">Copy of the sheet; 0 - the original.</param>
    private sealed record SubmittedMonth(long DocumentId, int SheetDefId, int PeriodKey, long CopyKey);

    /// <summary>How many methodology numbers changed on a submitted sheet, by month: one row of the history for each at the end.</summary>
    private sealed class ChangedNumbers : SortedDictionary<int, Dictionary<(long DocumentId, int SheetDefId, long CopyKey), int>>
    {
        public void Add(int period, (long DocumentId, int SheetDefId, long CopyKey) sheet, int count)
        {
            if (!TryGetValue(period, out var ofMonth))
            {
                this[period] = ofMonth = [];
            }

            ofMonth[sheet] = ofMonth.GetValueOrDefault(sheet) + count;
        }
    }

    /// <summary>A result of the present run that the new one neither works out nor takes over.</summary>
    /// <param name="Instance">Table instance.</param>
    /// <param name="MethodologyId">Methodology.</param>
    /// <param name="OutputCode">Output.</param>
    /// <param name="Row">Row.</param>
    /// <param name="SubstanceEntryId">Substance.</param>
    /// <param name="Kind">Kind.</param>
    private sealed record GoneResult(long Instance, int MethodologyId, string OutputCode, string? Row, long? SubstanceEntryId, CalculationResultKind Kind);

    /// <summary>
    /// Reads the results that go with the switch, by document, into <paramref name="known"/>: the marks of submitted months and the list of changed
    /// results (<see cref="StepResultChangesAsync"/>) take them from there, so a document is read once.
    /// </summary>
    /// <param name="runId">New run, not the present one yet.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="guards">What the run works out; the documents that are already known are left out.</param>
    /// <param name="known">Results by document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// One command for all the documents asks which of them have a result of a methodology that the run doesn't work out; two more for each of those.
    /// </remarks>
    private async Task ReadGoneAsync(
        long runId, int period, IReadOnlyList<SheetGuard> guards, Dictionary<long, List<GoneResult>> known, CancellationToken ct)
    {
        var asked = guards.Where(g => g.DocumentId > 0 && !known.ContainsKey(g.DocumentId)).ToList();
        if (asked.Count == 0)
        {
            return;
        }

        var documents = JsonSerializer.Serialize(asked.Select(g => g.DocumentId));
        var calculatedOf = JsonSerializer.Serialize(asked.SelectMany(
            g => g.Bindings.Select(b => b.MethodologyId).Distinct(), (g, m) => new { d = g.DocumentId, m }));
        var having = (await db.Database
                .SqlQuery<long>($"""
                    SELECT DISTINCT r.DocumentId AS Value
                      FROM OPENJSON({documents}) AS j
                      JOIN calc.CalculationResult AS r ON r.PeriodKey = {period} AND r.DocumentId = CAST(j.[value] AS bigint)
                      JOIN calc.CalculationRun AS cr ON cr.Id = r.CalculationRunId AND cr.Status = {CalculationRun.CurrentStatus}
                      JOIN calc.MethodologyVersion AS v ON v.Id = r.MethodologyVersionId
                      LEFT JOIN OPENJSON({calculatedOf}) WITH (d bigint, m int) AS c ON c.d = r.DocumentId AND c.m = v.MethodologyId
                     WHERE r.TableInstanceId IS NOT NULL AND c.m IS NULL
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToHashSet();
        foreach (var guard in asked)
        {
            known[guard.DocumentId] = having.Contains(guard.DocumentId) ? await GoneOfAsync(runId, period, guard, ct).ConfigureAwait(false) : [];
        }
    }

    private async Task<List<GoneResult>> GoneOfAsync(long runId, int period, SheetGuard guard, CancellationToken ct)
    {
        var runsNow = await PresentRunsAsync(guard.DocumentId, period, ct).ConfigureAwait(false);
        var calculated = guard.Bindings.Select(b => b.MethodologyId).Distinct().ToList();
        var stored = await (
                    from r in db.CalculationResults.AsNoTracking()
                    join v in db.MethodologyVersions.AsNoTracking() on r.MethodologyVersionId equals v.Id
                    where r.PeriodKey == period && r.DocumentId == guard.DocumentId && (r.CalculationRunId == runId || runsNow.Contains(r.CalculationRunId))
                          && r.TableInstanceId != null && !calculated.Contains(v.MethodologyId)
                    select new
                    {
                        IsNew = r.CalculationRunId == runId,
                        Instance = r.TableInstanceId!.Value,
                        v.MethodologyId,
                        r.OutputCode,
                        r.SourceRowKey,
                        r.SubstanceEntryId,
                        r.Kind,
                    })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false);

        // What an approved month holds is in the new run already, whatever its binding is now (HeldYearResultsAsync).
        var results = stored.ConvertAll(r =>
            (r.IsNew, Of: new GoneResult(r.Instance, r.MethodologyId, r.OutputCode, r.SourceRowKey, r.SubstanceEntryId, r.Kind)));
        var kept = results.Where(r => r.IsNew).Select(r => r.Of).ToHashSet();
        return
        [
            .. results
                .Where(r => !r.IsNew && !kept.Contains(r.Of) && !guard.Plan.CarriesOver(period, r.Of.Instance, r.Of.MethodologyId))
                .Select(r => r.Of),
        ];
    }

    /// <summary>
    /// The columns that showed an output nothing works out any more. The binding says where, also when it is switched off. A deleted one says nothing:
    /// then it was a calculated column that has no binding now.
    /// </summary>
    /// <param name="bindings">The bindings of the table, switched off ones too.</param>
    /// <param name="columns">The columns to choose from, with their type.</param>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="output">Output.</param>
    private static List<int> ColumnsOfGone(
        IReadOnlyCollection<TableBinding> bindings, IEnumerable<(int Id, CellDataType Type)> columns, int methodologyId, string output)
    {
        var known = bindings
            .Where(b => b.MethodologyId == methodologyId && string.Equals(b.OutputCode, output, StringComparison.OrdinalIgnoreCase))
            .Select(b => b.ColumnDefId)
            .ToHashSet();
        var filled = bindings.Where(b => b.IsActive).Select(b => b.ColumnDefId).ToHashSet();
        return
        [
            .. columns
                .Where(c => known.Count > 0 ? known.Contains(c.Id) : c.Type == CellDataType.Calculated && !filled.Contains(c.Id))
                .Select(c => c.Id),
        ];
    }

    private sealed record TableBinding(int TableDefId, int ColumnDefId, int MethodologyId, string OutputCode, bool IsActive);

    /// <summary>All bindings of the tables, by table.</summary>
    private async Task<ILookup<int, TableBinding>> BindingsOfTablesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
        => (await db.CalculationBindings
                .AsNoTracking()
                .Where(b => tableDefIds.Contains(b.TableDefId))
                .Select(b => new TableBinding(b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.IsActive))
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(b => b.TableDefId);

    /// <summary>Marks the submitted months that showed a number the new run does not have, because nothing works it out any more.</summary>
    /// <param name="runId">New run, not the present one yet.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="guards">What the run works out, by document.</param>
    /// <param name="submitted">The submitted sheets of the year.</param>
    /// <param name="changes">Where the changed sheets go.</param>
    /// <param name="numbers">Where the count of the numbers goes.</param>
    /// <param name="known">The results that go, by document; filled here for the documents with a submitted sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Some commands more for a document that loses numbers; the others cost none (<see cref="ReadGoneAsync"/>).
    /// After the switch the present run does not have the numbers any more, so the next calculation finds none and gives no second mark.
    /// </remarks>
    private async Task VanishedResultsAsync(
        long runId, int period, IReadOnlyList<SheetGuard> guards, IReadOnlyCollection<SubmittedMonth> submitted, SubmittedSheetChanges changes,
        ChangedNumbers numbers, Dictionary<long, List<GoneResult>> known, CancellationToken ct)
    {
        var concerned = guards.Where(g => submitted.Any(s => s.DocumentId == g.DocumentId)).ToList();
        await ReadGoneAsync(runId, period, concerned, known, ct).ConfigureAwait(false);
        foreach (var guard in concerned)
        {
            var gone = known[guard.DocumentId];
            if (gone.Count == 0)
            {
                continue;
            }

            var ids = gone.Select(r => r.Instance).Distinct().ToList();
            var instances = await db.TableInstances
                .AsNoTracking()
                .Where(i => i.PeriodKeyValue == period && ids.Contains(i.Id))
                .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (i, t) => new { i.Id, i.TableDefId, t.SheetDefId, CopyKey = i.SheetCopyId ?? 0L })
                .ToDictionaryAsync(i => i.Id, ct)
                .ConfigureAwait(false);
            var tableIds = instances.Values.Select(i => i.TableDefId).Distinct().ToList();
            var bindings = await BindingsOfTablesAsync(tableIds, ct).ConfigureAwait(false);
            var replaced = await ReplacedCellsAsync(runId, period, ids, bindings, instances.ToDictionary(i => i.Key, i => i.Value.TableDefId), ct)
                .ConfigureAwait(false);

            foreach (var table in gone.Where(r => instances.ContainsKey(r.Instance)).GroupBy(r => r.Instance))
            {
                var at = instances[table.Key];
                var own = bindings[at.TableDefId].ToList();
                var shown = await ShownResultColumnsAsync(guard.DocumentId, period, at.TableDefId, ofCopy: at.CopyKey != 0, ct).ConfigureAwait(false);
                foreach (var output in table.GroupBy(r => (r.MethodologyId, Output: r.OutputCode.ToUpperInvariant())))
                {
                    var of = ColumnsOfGone(own, shown.Columns.Select(c => (c.Id, c.DataType)), output.Key.MethodologyId, output.Key.Output);
                    var columns = shown.Columns.FindAll(c => of.Contains(c.Id));
                    if (columns.Count == 0)
                    {
                        continue;
                    }

                    var ofYear = shown.FirstMonth && columns.Exists(c => !c.IsMonthColumn);
                    foreach (var month in submitted.Where(s => s.DocumentId == guard.DocumentId && s.SheetDefId == at.SheetDefId && s.CopyKey == at.CopyKey
                                                               && (ofYear || s.PeriodKey == period)))
                    {
                        // A cell that another methodology fills now is counted among the numbers of that one.
                        var count = output.Count(r =>
                            (!shown.MonthOfRow.TryGetValue((at.TableDefId, r.Row ?? string.Empty), out var rowMonth) || rowMonth == month.PeriodKey % 100)
                            && !columns.TrueForAll(c => replaced.Contains((r.Instance, c.Id, r.Row))));
                        if (count == 0)
                        {
                            continue;
                        }

                        changes.Add(month.DocumentId, month.PeriodKey, month.SheetDefId, month.CopyKey == 0 ? null : month.CopyKey);
                        numbers.Add(month.PeriodKey, (month.DocumentId, month.SheetDefId, month.CopyKey), count);
                    }
                }
            }
        }
    }

    /// <summary>The cells that the new run fills by an active binding.</summary>
    private async Task<HashSet<(long Instance, int ColumnDefId, string? Row)>> ReplacedCellsAsync(
        long runId, int period, List<long> instances, ILookup<int, TableBinding> bindings, IReadOnlyDictionary<long, int> tableOf, CancellationToken ct)
    {
        var results = await (
                from r in db.CalculationResults.AsNoTracking()
                join v in db.MethodologyVersions.AsNoTracking() on r.MethodologyVersionId equals v.Id
                where r.PeriodKey == period && r.CalculationRunId == runId && r.TableInstanceId != null && instances.Contains(r.TableInstanceId.Value)
                select new { Instance = r.TableInstanceId!.Value, v.MethodologyId, r.OutputCode, r.SourceRowKey })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. results
                .Where(r => tableOf.ContainsKey(r.Instance))
                .SelectMany(
                    r => bindings[tableOf[r.Instance]].Where(b =>
                        b.IsActive && b.MethodologyId == r.MethodologyId && string.Equals(b.OutputCode, r.OutputCode, StringComparison.OrdinalIgnoreCase)),
                    (r, b) => (r.Instance, b.ColumnDefId, r.SourceRowKey)),
        ];
    }

    /// <summary>The columns for results that show the run of this month (the rule of the grid, <see cref="IMonthColumnRouter"/>).</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="ofCopy">A copy of a sheet shows its own results.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The columns, whether every month of the year shows those without a month, and the months of the rows.</returns>
    private async Task<(List<ColumnDef> Columns, bool FirstMonth, IReadOnlyDictionary<(int TableDefId, string RowKey), byte> MonthOfRow)>
        ShownResultColumnsAsync(long documentId, int period, int tableDefId, bool ofCopy, CancellationToken ct)
    {
        var month = new PeriodKey(period);
        var version = await db.TableDefs
            .AsNoTracking()
            .Where(t => t.Id == tableDefId)
            .Join(db.SheetDefs, t => t.SheetDefId, s => s.Id, (_, s) => s.TemplateVersionId)
            .SingleAsync(ct)
            .ConfigureAwait(false);
        var table = (await VersionTablesAsync(version, ct).ConfigureAwait(false)).Single(t => t.Id == tableDefId);
        var columns = table.Columns.Where(c => c is { DataType: CellDataType.Calculated or CellDataType.Formula, IsDeleted: false }).ToList();
        if (ofCopy || monthRouter is not { Enabled: true } || !month.IsValid || !monthRouter.AppliesToTable(table)
            || !monthRouter.RoutesComputedVersion(version)
            || await monthRouter.GetDocumentAsync(documentId, month, ct).ConfigureAwait(false) is not { } document)
        {
            return (columns, false, RowMonths.Resolve([]));
        }

        var elsewhere = (await monthRouter.ForeignColumnsAsync(document, table, month, ct).ConfigureAwait(false)).Select(c => c.Column.Id).ToHashSet();
        return (
            columns.FindAll(c => !elsewhere.Contains(c.Id)),
            await monthRouter.AnchorOfAsync(document.ProjectId, month.Year, ct).ConfigureAwait(false) == month,
            RowMonths.Resolve(table.Rows));
    }
}
