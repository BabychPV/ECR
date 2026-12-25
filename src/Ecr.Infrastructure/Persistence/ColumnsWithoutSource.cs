// src/Ecr.Infrastructure/Persistence/ColumnsWithoutSource.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The one meaning of "nothing fills this column" in a query: the nightly check, the publication and the screen of a source ask here. In memory it is
/// <c>FormulaOutputs.SourcedColumnsOf</c>.
/// </summary>
internal static class ColumnsWithoutSource
{
    /// <summary>
    /// Columns of a computed type with no active binding and no formula that names them. Of every template: the caller chooses the versions. Formulas of
    /// rows count for <see cref="CellDataType.Formula"/> only (<see cref="RowFormulaTables.EveryRowHasOwn"/>): they never write a calculated column.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="type"><see cref="CellDataType.Calculated"/> or <see cref="CellDataType.Formula"/>.</param>
    public static IQueryable<ColumnDef> Of(EcrDbContext db, CellDataType type)
        => db.ColumnDefs
            .AsNoTracking()
            .Where(c => c.DataType == type && !c.IsDeleted
                        && !db.CalculationBindings.Any(b => b.ColumnDefId == c.Id && b.IsActive)
                        && !db.FormulaDefs.Any(f => f.TableDefId == c.TableDefId && f.ColumnDefId == c.Id && !f.IsDeleted));

    /// <summary>
    /// Ids of the columns that formulas fill. A formula of one cell fills a computed column, where nobody can type, but an input only together with
    /// those of all other rows: until then a person or a source fills the rest.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <remarks>A row whose formula names no column does not make up for a cell without one: such an input counts as not filled.</remarks>
    public static IQueryable<int> FilledByFormulas(EcrDbContext db, IReadOnlyCollection<int> tableDefIds)
    {
        var columns = db.ColumnDefs.Where(c => tableDefIds.Contains(c.TableDefId) && !c.IsDeleted);
        var named = from f in db.FormulaDefs
                    join c in columns on f.ColumnDefId equals (int?)c.Id
                    where !f.IsDeleted
                          && (f.Scope == FormulaScope.Column || c.DataType == CellDataType.Formula || c.DataType == CellDataType.Calculated)
                    select c.Id;
        var dataRows = db.RowDefs.Where(r => !r.IsDeleted && (r.RowKind == RowKind.Item || r.RowKind == RowKind.Balance));
        var cellByCell = from f in db.FormulaDefs
                         join c in columns on f.ColumnDefId equals (int?)c.Id
                         join r in dataRows on f.RowDefId equals (int?)r.Id
                         join t in db.TableDefs on c.TableDefId equals t.Id
                         where !f.IsDeleted && f.Scope != FormulaScope.Column && t.RowMode == TableRowMode.Fixed
                         group r.Id by new { c.Id, c.TableDefId } into rows
                         where rows.Distinct().Count() == dataRows.Count(r => r.TableDefId == rows.Key.TableDefId)
                         select rows.Key.Id;
        var ofEveryRow = RowFormulaTables.EveryRowHasOwn(db);
        var byRows = columns
            .Where(c => ofEveryRow.Contains(c.TableDefId)
                        && (c.DataType == CellDataType.Formula || c.DataType == CellDataType.Decimal || c.DataType == CellDataType.Int))
            .Select(c => c.Id);
        return named.Concat(cellByCell).Concat(byRows).Distinct();
    }
}
