// src/Ecr.Infrastructure/Jobs/RecalculationJob.VanishedResults.cs
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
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

    /// <summary>Marks the submitted months that showed a number the new run does not have, because nothing works it out any more.</summary>
    /// <param name="runId">New run, not the present one yet.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="guards">What the run works out, by document.</param>
    /// <param name="submitted">The submitted sheets of the year.</param>
    /// <param name="changes">Where the changed sheets go.</param>
    /// <param name="numbers">Where the count of the numbers goes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Two commands for a document with a submitted sheet, two more for one that loses numbers. After the switch the present run does not have the numbers
    /// any more, so the next calculation finds none and gives no second mark.
    /// </remarks>
    private async Task VanishedResultsAsync(
        long runId, int period, IReadOnlyList<SheetGuard> guards, IReadOnlyCollection<SubmittedMonth> submitted, SubmittedSheetChanges changes,
        ChangedNumbers numbers, CancellationToken ct)
    {
        foreach (var guard in guards.Where(g => submitted.Any(s => s.DocumentId == g.DocumentId)))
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
                            Of = new { Instance = r.TableInstanceId!.Value, v.MethodologyId, r.OutputCode, Row = r.SourceRowKey, r.SubstanceEntryId, r.Kind },
                        })
                    .Distinct()
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            // What an approved month holds is in the new run already, whatever its binding is now (HeldYearResultsAsync).
            var kept = stored.Where(r => r.IsNew).Select(r => r.Of).ToHashSet();
            var gone = stored
                .Where(r => !r.IsNew && !kept.Contains(r.Of) && !guard.Plan.CarriesOver(period, r.Of.Instance, r.Of.MethodologyId))
                .Select(r => r.Of)
                .ToList();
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
            var bindings = (await db.CalculationBindings
                    .AsNoTracking()
                    .Where(b => tableIds.Contains(b.TableDefId))
                    .Select(b => new { b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.IsActive })
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .ToLookup(b => b.TableDefId);

            foreach (var table in gone.Where(r => instances.ContainsKey(r.Instance)).GroupBy(r => r.Instance))
            {
                var at = instances[table.Key];
                var own = bindings[at.TableDefId].ToList();
                var shown = await ShownResultColumnsAsync(guard.DocumentId, period, at.TableDefId, ofCopy: at.CopyKey != 0, ct).ConfigureAwait(false);
                var filled = own.Where(b => b.IsActive).Select(b => b.ColumnDefId).ToHashSet();
                foreach (var output in table.GroupBy(r => (r.MethodologyId, Output: r.OutputCode.ToUpperInvariant())))
                {
                    // The binding says where the number was shown, also when it is switched off. A deleted one says nothing: then it was a column
                    // that has no binding now.
                    var known = own
                        .Where(b => b.MethodologyId == output.Key.MethodologyId
                                    && string.Equals(b.OutputCode, output.Key.Output, StringComparison.OrdinalIgnoreCase))
                        .Select(b => b.ColumnDefId)
                        .ToHashSet();
                    var columns = shown.Columns.FindAll(c =>
                        known.Count > 0 ? known.Contains(c.Id) : c.DataType == CellDataType.Calculated && !filled.Contains(c.Id));
                    if (columns.Count == 0)
                    {
                        continue;
                    }

                    var ofYear = shown.FirstMonth && columns.Exists(c => !c.IsMonthColumn);
                    foreach (var month in submitted.Where(s => s.DocumentId == guard.DocumentId && s.SheetDefId == at.SheetDefId && s.CopyKey == at.CopyKey
                                                               && (ofYear || s.PeriodKey == period)))
                    {
                        var count = output.Count(r => !shown.MonthOfRow.TryGetValue((at.TableDefId, r.Row ?? string.Empty), out var of)
                                                      || of == month.PeriodKey % 100);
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
