// src/Ecr.Infrastructure/Persistence/NumbersOfYear.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Which tables have numbers of the year made by formulas: the one rule for the calculation, its triggers and the return of a month. Such a number is
/// kept in the first month and follows while any month is open.
/// </summary>
internal static class NumbersOfYear
{
    /// <summary>Ids of the tables where a live formula writes a live column without a month, with repeats.</summary>
    /// <param name="formulas">Formulas to look at, of the database or loaded.</param>
    /// <param name="columns">Columns to look at.</param>
    /// <remarks>
    /// A formula of a row without a column writes into every column of the row, as in <c>FormulaOutputs.ColumnsOf</c>. Such a row counts also when the
    /// only shared column is a text, which takes no number: that costs a calculation of the first month and changes nothing.
    /// </remarks>
    public static IQueryable<int> TablesOf(IQueryable<FormulaDef> formulas, IQueryable<ColumnDef> columns)
        => from f in formulas
           join c in columns on f.TableDefId equals c.TableDefId
           where !f.IsDeleted && !c.IsDeleted && !c.IsMonthColumn
                 && (f.ColumnDefId == c.Id || (f.ColumnDefId == null && f.Scope == FormulaScope.Row))
           select f.TableDefId;

    /// <summary>The same for loaded tables: whether one of them has such a number.</summary>
    /// <param name="tables">Tables with their columns and formulas.</param>
    public static bool AnyIn(IReadOnlyCollection<TableDef> tables)
        => TablesOf(tables.SelectMany(t => t.Formulas).AsQueryable(), tables.SelectMany(t => t.Columns).AsQueryable()).Any();
}
