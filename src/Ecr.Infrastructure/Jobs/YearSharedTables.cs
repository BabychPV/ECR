// src/Ecr.Infrastructure/Jobs/YearSharedTables.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Tables kept once a year: a value of theirs without a month is one cell for all months.</summary>
internal static class YearSharedTables
{
    /// <summary>The tables as a query, to be joined or narrowed by the caller.</summary>
    /// <param name="db">Context.</param>
    /// <param name="allMonthTables">The installation keeps every table with months in columns once a year (the old flag).</param>
    public static IQueryable<TableDef> Of(EcrDbContext db, bool allMonthTables)
        => from t in db.TableDefs
           join s in db.SheetDefs on t.SheetDefId equals s.Id
           join v in db.TemplateVersions on s.TemplateVersionId equals v.Id
           where !t.IsDeleted
                 && (v.Layout == TemplateLayout.YearWithMonthColumns
                     || (allMonthTables && t.LayoutKind == TableLayoutKind.MonthsInColumns))
           select t;
}
