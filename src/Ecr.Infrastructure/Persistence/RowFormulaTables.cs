using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Tables whose rows are filled by formulas of rows: the query form of the rule in <c>FormulaOutputs.SourcedColumnsOf</c>.</summary>
internal static class RowFormulaTables
{
    /// <summary>
    /// Ids of the tables where every row of data has a formula that names no column and people add no rows. Headings and notes need none.
    /// </summary>
    /// <param name="db">Context.</param>
    public static IQueryable<int> EveryRowHasOwn(EcrDbContext db)
        => from t in db.TableDefs.AsNoTracking()
           where t.RowMode == TableRowMode.Fixed
                 && db.RowDefs.Any(r => r.TableDefId == t.Id && !r.IsDeleted && (r.RowKind == RowKind.Item || r.RowKind == RowKind.Balance))
                 && !db.RowDefs.Any(r =>
                     r.TableDefId == t.Id && !r.IsDeleted && (r.RowKind == RowKind.Item || r.RowKind == RowKind.Balance)
                     && !db.FormulaDefs.Any(f =>
                         f.TableDefId == t.Id && f.RowDefId == r.Id && !f.IsDeleted && f.ColumnDefId == null && f.Scope == FormulaScope.Row))
           select t.Id;
}
