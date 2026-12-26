// src/Ecr.Infrastructure/Jobs/YearSharedTables.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Tables kept once a year: a value of theirs without a month is one cell for all months.</summary>
/// <remarks>
/// The rule in SQL. In memory <c>MonthColumnRouter.AppliesToTable</c> says the same, and the marks of an edit ask there (<c>SharedMonthColumns</c>):
/// a change of one belongs into the other.
/// </remarks>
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

    /// <summary>Statement of <see cref="SheetsReadByAsync"/>; parameter <c>@sheet</c>.</summary>
    /// <remarks>
    /// From the formulas of the sheet to their dependencies, one seek per formula, whatever the size of <c>cfg.FormulaDependency</c>.
    /// <c>cfg.FormulaDef</c> has no index by table: it is read once.
    /// </remarks>
    internal const string SheetsReadSql =
        """
        SELECT DISTINCT src.SheetDefId AS Value
          FROM (SELECT DISTINCT d.TableDefId
                  FROM cfg.TableDef AS r
                 INNER HASH JOIN cfg.FormulaDef AS f ON f.TableDefId = r.Id
                 INNER LOOP JOIN cfg.FormulaDependency AS d WITH (FORCESEEK (IX_FormulaDependency_Formula (FormulaDefId))) ON d.FormulaDefId = f.Id
                 WHERE r.SheetDefId = @sheet AND f.IsDeleted = 0 AND d.DependsOnKind IN (0, 3, 5) AND d.TableDefId IS NOT NULL) AS used
         INNER LOOP JOIN cfg.TableDef AS src WITH (FORCESEEK) ON src.Id = used.TableDefId
        """;

    /// <summary>The sheets whose tables the formulas of a sheet read (its own too, if they do).</summary>
    /// <param name="db">Context.</param>
    /// <param name="sheetDefId">The sheet with the formulas.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<List<int>> SheetsReadByAsync(EcrDbContext db, int sheetDefId, CancellationToken ct)
        => db.Database
            .SqlQueryRaw<int>(SheetsReadSql, new Microsoft.Data.SqlClient.SqlParameter("@sheet", sheetDefId))
            .ToListAsync(ct);
}
