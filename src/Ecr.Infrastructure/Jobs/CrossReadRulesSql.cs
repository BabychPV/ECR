// src/Ecr.Infrastructure/Jobs/CrossReadRulesSql.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>The dependencies of the formulas of template versions that can cross months: the statement behind <c>CrossReadRulesAsync</c>.</summary>
internal static class CrossReadRulesSql
{
    /// <summary>The dependencies of the given versions, each different one once.</summary>
    /// <param name="db">Context.</param>
    /// <param name="versionIds">Template versions.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<List<RecalculationJob.CrossReadDependency>> ReadAsync(EcrDbContext db, IReadOnlyCollection<int> versionIds, CancellationToken ct)
    {
        const CellDataType formula = CellDataType.Formula;
        const CellDataType calculated = CellDataType.Calculated;
        var routedTables =
            from x in db.ColumnDefs.AsNoTracking()
            where !x.IsDeleted && x.IsMonthColumn
            group x by x.TableDefId into g
            select new
            {
                TableDefId = (int?)g.Key,
                HasComputed = g.Max(x => x.DataType == formula || x.DataType == calculated ? 1 : 0),
            };
        var found = await (
                from d in db.FormulaDependencies.AsNoTracking()
                join f in db.FormulaDefs.AsNoTracking() on d.FormulaDefId equals f.Id
                join t in db.TableDefs.AsNoTracking() on f.TableDefId equals t.Id
                join sh in db.SheetDefs.AsNoTracking() on t.SheetDefId equals sh.Id
                where versionIds.Contains(sh.TemplateVersionId) && !f.IsDeleted
                join c in db.ColumnDefs.AsNoTracking() on d.ColumnDefId equals (int?)c.Id into cs
                from c in cs.DefaultIfEmpty()
                join rf in routedTables on d.TableDefId equals rf.TableDefId into rfs
                from rf in rfs.DefaultIfEmpty()
                join rc in routedTables on (int?)c.TableDefId equals rc.TableDefId into rcs
                from rc in rcs.DefaultIfEmpty()
                select new
                {
                    Kind = d.DependsOnKind,
                    Offset = d.PeriodOffset,
                    Column = (int?)c.Id,
                    Computed = c == null || c.DataType == formula || c.DataType == calculated,
                    MonthColumn = c != null && c.IsMonthColumn,
                    Month = c == null ? null : c.MonthNumber,
                    TableHasComputedMonths = d.TableDefId != null && rf.TableDefId != null && rf.HasComputed == 1,
                    AnnualOfRoutedTable = c != null && !c.IsMonthColumn && rc.TableDefId != null,
                })
            .Where(x => x.Computed && ((x.Offset != null && x.Offset != 0) || x.MonthColumn || x.AnnualOfRoutedTable
                                       || (x.Column == null && x.TableHasComputedMonths)))
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. found.Select(x => new RecalculationJob.CrossReadDependency(
            x.Kind, x.Offset, x.Column, x.MonthColumn, x.Month, x.TableHasComputedMonths, x.AnnualOfRoutedTable))];
    }
}
