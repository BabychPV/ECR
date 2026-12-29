// src/Ecr.Infrastructure/Persistence/RowMonthAnchors.cs
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="IRowMonthAnchors"/>.</summary>
/// <remarks>
/// A row without a month of its own has the month of a row above it in the same table (<c>RowMonths.Resolve</c>), so the months of the rows that
/// have one are all the months of the table. Only in a project of months: a quarter keeps its own copy of the table and has no rows of others.
/// </remarks>
public sealed class RowMonthAnchors(EcrDbContext db, IMonthColumnRouter router) : IRowMonthAnchors
{
    /// <inheritdoc />
    public async Task<IReadOnlySet<CalculationTarget>> WithOpenRowsAsync(
        IReadOnlyCollection<CalculationTarget> approved, int? sheetDefId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(approved);
        var open = new HashSet<CalculationTarget>();
        if (approved.Count == 0 || !router.Enabled)
        {
            return open;
        }

        var asked = approved.ToHashSet();
        var documents = asked.Select(t => t.DocumentId).Distinct().ToList();
        var keys = asked.Select(t => t.PeriodKey.Value).Distinct().ToList();

        // Which tables count is asked once for the tables of all documents. Asked inside the query of the instances, the server looked through the
        // formulas and relations again for every document: 440,000 pages for 1,000 documents.
        var candidates = (await (
                    from i in db.TableInstances.AsNoTracking()
                    where keys.Contains(i.PeriodKeyValue) && documents.Contains(i.DocumentId) && i.SheetCopyId == null
                    join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                    where !t.IsDeleted && (t.LayoutKind == TableLayoutKind.PerPeriodInstance || t.LayoutKind == TableLayoutKind.MonthsInColumns)
                          && (sheetDefId == null || t.SheetDefId == sheetDefId)
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                    where v.Layout == TemplateLayout.YearWithMonthColumns
                    select new { t.Id, t.SheetDefId, t.LayoutKind })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(t => t.Id);
        if (candidates.Count == 0)
        {
            return open;
        }

        var ids = candidates.Keys.ToList();
        var withRows = candidates.Values.Where(t => t.LayoutKind == TableLayoutKind.PerPeriodInstance).Select(t => t.Id).ToList();
        const int WholeYear = 0;
        var months = (await NumbersOfYear
                .TablesOf(
                    db.FormulaDefs.Where(f => ids.Contains(f.TableDefId)), db.ColumnDefs,
                    db.TableRelations.Where(r => ids.Contains(r.TargetTableDefId)))
                .Select(id => new { TableDefId = id, Month = WholeYear })
                .Concat(db.RowDefs
                    .Where(r => withRows.Contains(r.TableDefId) && !r.IsDeleted && r.MonthNumber != null)
                    .Select(r => new { r.TableDefId, Month = (int)r.MonthNumber!.Value }))
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(r => r.TableDefId, r => r.Month);
        if (months.Count == 0)
        {
            return open;
        }

        var tables = months.Select(m => m.Key).ToList();
        var kept = (await (
                    from i in db.TableInstances.AsNoTracking()
                    where keys.Contains(i.PeriodKeyValue) && documents.Contains(i.DocumentId) && i.SheetCopyId == null && tables.Contains(i.TableDefId)
                    join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                    join ofMonths in db.Projects.AsNoTracking() on d.ProjectId equals ofMonths.Id
                    where ofMonths.PeriodKind == PeriodKind.Monthly && !db.Periods.Any(p => p.ProjectId == d.ProjectId && p.PeriodKeyValue < i.PeriodKeyValue
                                               && p.PeriodKeyValue > i.PeriodKeyValue / 100 * 100)
                    select new { i.DocumentId, i.PeriodKeyValue, i.TableDefId, d.ProjectId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Where(k => asked.Contains(new CalculationTarget(k.DocumentId, new PeriodKey(k.PeriodKeyValue))))
            .Select(k => new { k.DocumentId, k.PeriodKeyValue, k.TableDefId, candidates[k.TableDefId].SheetDefId, k.ProjectId })
            .ToList();
        if (kept.Count == 0)
        {
            return open;
        }

        var projects = kept.Select(k => k.ProjectId).Distinct().ToList();
        var first = kept.Min(k => k.PeriodKeyValue) / 100 * 100;
        var last = (kept.Max(k => k.PeriodKeyValue) / 100 * 100) + PeriodCalendar.MonthsInYear;
        var calendar = (await db.Periods.AsNoTracking()
                .Where(p => projects.Contains(p.ProjectId) && p.PeriodKeyValue > first && p.PeriodKeyValue <= last)
                .Select(p => new { p.ProjectId, p.PeriodKeyValue })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(p => (p.ProjectId, p.PeriodKeyValue))
            .ToHashSet();

        var keepers = kept.Select(k => k.DocumentId).Distinct().ToList();
        var sheets = kept.Select(k => k.SheetDefId).Distinct().ToList();
        var closed = (await db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db)
                .Where(a => keepers.Contains(a.DocumentId) && a.PeriodKey > first && a.PeriodKey <= last && sheets.Contains(a.SheetDefId)
                            && a.SheetCopyId == null && a.Status == DocumentStatus.Approved)
                .Select(a => new { a.DocumentId, a.SheetDefId, a.PeriodKey })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(a => (a.DocumentId, a.SheetDefId, a.PeriodKey))
            .ToHashSet();

        open.UnionWith(kept
            .Where(k => (months[k.TableDefId].Contains(WholeYear) ? Enumerable.Range(1, PeriodCalendar.MonthsInYear) : months[k.TableDefId])
                .Select(month => (k.PeriodKeyValue / 100 * 100) + month)
                .Any(period => calendar.Contains((k.ProjectId, period)) && !closed.Contains((k.DocumentId, k.SheetDefId, period))))
            .Select(k => new CalculationTarget(k.DocumentId, new PeriodKey(k.PeriodKeyValue))));
        return open;
    }
}
