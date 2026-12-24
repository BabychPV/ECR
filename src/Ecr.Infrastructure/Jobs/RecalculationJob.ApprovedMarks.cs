\xef\xbb\xbf// src/Ecr.Infrastructure/Jobs/RecalculationJob.ApprovedMarks.cs
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

public sealed partial class RecalculationJob
{
    /// <summary>A methodology number of a month that this run really changed.</summary>
    private sealed record ChangedResult(long DocumentId, int PeriodKey, int MethodologyId);

    /// <summary>The methodology numbers the new run changes, asked before it becomes current (afterwards there is nothing to compare).</summary>
    private async Task ChangedForMarksAsync(
        long runId, int period, IReadOnlyList<SheetGuard> guards, Dictionary<long, bool> markable, List<ChangedResult> into,
        CancellationToken ct)
    {
        if (audit is null)
        {
            return;
        }

        foreach (var byDocument in guards.Where(g => g.Bindings.Count > 0).GroupBy(g => g.DocumentId))
        {
            if (!markable.TryGetValue(byDocument.Key, out var any))
            {
                any = (await ApprovedReadsMark.UnmarkedAsync(db, byDocument.Key, ct).ConfigureAwait(false)).Count > 0;
                markable[byDocument.Key] = any;
            }

            if (!any)
            {
                continue;
            }

            var methodologies = byDocument.SelectMany(g => g.Bindings).Select(b => b.MethodologyId).Distinct().ToList();
            var changed = await runs.ChangedResultsAsync(runId, byDocument.Key, methodologies, ct).ConfigureAwait(false);
            into.AddRange(changed.Select(c => c.MethodologyId).Distinct().Select(m => new ChangedResult(byDocument.Key, period, m)));
        }
    }

    /// <summary>
    /// fx-approved-month-mark: marks the approved sheets whose methodologies read a value of an earlier month of the year that was changed after
    /// the approval. Only a real change counts: the journal of cell changes (values that came from people, imports, collection and formulas)
    /// and the methodology numbers that differ from the previous run.
    /// </summary>
    private async Task MarkApprovedReadersAsync(
        RecalculationRequest request, IEnumerable<long> documents, IReadOnlyCollection<ChangedResult> results, CancellationToken ct)
    {
        if (audit is null)
        {
            return;
        }

        foreach (var documentId in documents.Append(request.DocumentId).Where(d => d > 0).Distinct().ToList())
        {
            var unmarked = await ApprovedReadsMark.UnmarkedAsync(db, documentId, ct).ConfigureAwait(false);
            if (unmarked.Count == 0)
            {
                continue;
            }

            var cells = await ApprovedReadsMark.ChangedCellsAsync(db, documentId, unmarked, ct).ConfigureAwait(false);
            var marked = new List<ApprovedReadsMark.Target>();
            foreach (var ofVersion in unmarked.GroupBy(t => t.TemplateVersionId))
            {
                var tables = await VersionTablesAsync(ofVersion.Key, ct).ConfigureAwait(false);
                var tableIds = tables.Select(t => t.Id).ToList();
                var bound = (await db.CalculationBindings
                        .AsNoTracking()
                        .Where(b => b.IsActive && tableIds.Contains(b.TableDefId))
                        .Select(b => new { b.TableDefId, b.ColumnDefId, b.MethodologyId })
                        .ToListAsync(ct)
                        .ConfigureAwait(false))
                    .Select(b => new OwnerReaderBinding(b.TableDefId, b.ColumnDefId, b.MethodologyId))
                    .ToList();
                var columns = tables.SelectMany(t => t.Columns).ToDictionary(c => c.Id);

                // A changed result is a change of the columns its methodology writes.
                var changes = cells
                    .Concat(results
                        .Where(r => r.DocumentId == documentId)
                        .SelectMany(r => bound.Where(b => b.MethodologyId == r.MethodologyId)
                            .Select(b => new ApprovedReadsMark.Change(r.PeriodKey, b.ColumnDefId, clock.UtcNow))))
                    .Where(c => columns.ContainsKey(c.ColumnDefId))
                    .ToList();

                foreach (var target in ofVersion)
                {
                    // Never a month at or before the change, never another year, never a change older than the approval.
                    var changed = changes
                        .Where(c => c.PeriodKey < target.PeriodKey
                                    && new PeriodKey(c.PeriodKey).Year == new PeriodKey(target.PeriodKey).Year
                                    && c.LastAt >= target.ApprovedAt)
                        .Select(c => c.ColumnDefId)
                        .Distinct()
                        .Select(id => columns[id])
                        .ToList();
                    if (changed.Count > 0
                        && await ReadsChangedAsync(tables, bound, target.SheetDefId, changed, ct).ConfigureAwait(false))
                    {
                        marked.Add(target);
                    }
                }
            }

            await ApprovedReadsMark
                .WriteAsync(audit, clock, documentId, marked, request.TriggeredByUserId ?? 0, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a methodology bound on the sheet reads one of the changed columns from another month: a table it reads by name, a source
    /// methodology of its own table, or a field of its own table. A script whose reads are not known counts as reading it.
    /// </summary>
    private async Task<bool> ReadsChangedAsync(
        IReadOnlyList<Domain.Entities.Configuration.TableDef> tables, IReadOnlyList<OwnerReaderBinding> bound, int sheetDefId,
        IReadOnlyList<Domain.Entities.Configuration.ColumnDef> changed, CancellationToken ct)
    {
        var sheetTables = tables.Where(t => t.SheetDefId == sheetDefId).Select(t => t.Id).ToHashSet();
        var onSheet = bound.Where(b => sheetTables.Contains(b.TableDefId)).ToList();
        if (onSheet.Count == 0)
        {
            return false;
        }

        var methodologies = onSheet.Select(b => b.MethodologyId).Distinct().ToList();
        var changedTableIds = changed.Select(c => c.TableDefId).ToHashSet();
        var runtime = new ScriptRuntimeStore(db);
        var readers = await runtime
            .GetReadersOfTablesAsync([.. tables.Where(t => changedTableIds.Contains(t.Id)).Select(t => t.Code).Distinct()], ct)
            .ConfigureAwait(false);
        if (readers.Any(r => methodologies.Contains(r.MethodologyId)))
        {
            return true;
        }

        var sources = bound.Where(b => changed.Any(c => c.Id == b.ColumnDefId)).Select(b => b.MethodologyId).ToHashSet();
        var edges = await runtime.GetDependencyEdgesAsync(ct).ConfigureAwait(false);
        if (edges.Any(e => methodologies.Contains(e.FromMethodologyId) && sources.Contains(e.ToMethodologyId)))
        {
            return true;
        }

        var fieldReads = await ScriptFieldReadsAsync(methodologies, ct).ConfigureAwait(false);
        var links = (await db.MonthInputAliases
                .AsNoTracking()
                .Where(a => changedTableIds.Contains(a.TableDefId))
                .Select(a => new { a.TableDefId, a.Alias, a.MonthNumber, a.ColumnDefId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(a => a.TableDefId, a => new MonthLink(a.Alias, a.MonthNumber, a.ColumnDefId));

        return changed.Any(column =>
        {
            var names = new MonthColumnNames(links[column.TableDefId], monthCodes ?? MonthColumnCodes.Default).NamesOf(column);
            return onSheet.Any(b => b.TableDefId == column.TableDefId
                                    && (fieldReads.TryGetValue(b.MethodologyId, out var reads)
                                        ? reads.ReadsForeign(column, names)
                                        : !column.IsMonthColumn));
        });
    }
}
