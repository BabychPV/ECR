// src/Ecr.Infrastructure/Persistence/RowMonthAnchors.cs
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="IRowMonthAnchors"/>.</summary>
/// <remarks>
/// A row without a month of its own has the month of a row above it in the same table (<c>RowMonths.Resolve</c>), so the months of the rows that
/// have one are all the months of the table.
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
        var kept = (await (
                    from i in db.TableInstances.AsNoTracking()
                    where keys.Contains(i.PeriodKeyValue) && documents.Contains(i.DocumentId) && i.SheetCopyId == null
                    join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                    where !t.IsDeleted && t.LayoutKind == TableLayoutKind.PerPeriodInstance
                          && (sheetDefId == null || t.SheetDefId == sheetDefId)
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                    where v.Layout == TemplateLayout.YearWithMonthColumns
                    join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                    where !db.Periods.Any(p => p.ProjectId == d.ProjectId && p.PeriodKeyValue < i.PeriodKeyValue
                                               && p.PeriodKeyValue > i.PeriodKeyValue / 100 * 100)
                          && db.RowDefs.Any(r => r.TableDefId == t.Id && !r.IsDeleted && r.MonthNumber != null)
                    select new { i.DocumentId, i.PeriodKeyValue, i.TableDefId, t.SheetDefId, d.ProjectId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .FindAll(k => asked.Contains(new CalculationTarget(k.DocumentId, new PeriodKey(k.PeriodKeyValue))));
        if (kept.Count == 0)
        {
            return open;
        }

        var tables = kept.Select(k => k.TableDefId).Distinct().ToList();
        var months = (await db.RowDefs.AsNoTracking()
                .Where(r => tables.Contains(r.TableDefId) && !r.IsDeleted && r.MonthNumber != null)
                .Select(r => new { r.TableDefId, Month = (int)r.MonthNumber!.Value })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(r => r.TableDefId, r => r.Month);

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
            .Where(k => months[k.TableDefId]
                .Select(month => (k.PeriodKeyValue / 100 * 100) + month)
                .Any(period => calendar.Contains((k.ProjectId, period)) && !closed.Contains((k.DocumentId, k.SheetDefId, period))))
            .Select(k => new CalculationTarget(k.DocumentId, new PeriodKey(k.PeriodKeyValue))));
        return open;
    }

    /// <inheritdoc />
    public async Task<PeriodKey?> KeeperOfRowsAsync(int projectId, int sheetDefId, PeriodKey month, CancellationToken ct)
    {
        if (!router.Enabled)
        {
            return null;
        }

        var ofYear = month.Sequence;
        var keeper = await PeriodCalendar.YearPeriods(db, projectId, month.Year)
            .Where(_ => db.TableDefs.Any(t =>
                t.SheetDefId == sheetDefId && !t.IsDeleted && t.LayoutKind == TableLayoutKind.PerPeriodInstance
                && db.SheetDefs.Any(s => s.Id == t.SheetDefId && db.TemplateVersions.Any(v =>
                    v.Id == s.TemplateVersionId && v.Layout == TemplateLayout.YearWithMonthColumns))
                && db.RowDefs.Any(r => r.TableDefId == t.Id && !r.IsDeleted && r.MonthNumber == ofYear)))
            .MinAsync(p => (int?)p.PeriodKeyValue, ct)
            .ConfigureAwait(false);
        return keeper is { } key && key != month.Value ? new PeriodKey(key) : null;
    }
}
