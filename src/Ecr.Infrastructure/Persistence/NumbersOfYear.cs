// src/Ecr.Infrastructure/Persistence/NumbersOfYear.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Which tables have numbers of the year made by formulas or by a sum of another table: the one rule for the calculation, its triggers and the
/// return of a month. Such a number is kept in the first month and follows while any month is open.
/// </summary>
internal static class NumbersOfYear
{
    /// <summary>Ids of the tables where a live formula or an active Rollup writes a live column without a month, with repeats.</summary>
    /// <param name="formulas">Formulas to look at, of the database or loaded.</param>
    /// <param name="columns">Columns to look at.</param>
    /// <param name="relations">Relations to look at.</param>
    /// <remarks>
    /// A formula of a row without a column writes into every column of the row, as in <c>FormulaOutputs.ColumnsOf</c>. Such a row counts also when the
    /// only shared column is a text, which takes no number: that costs a calculation of the first month and changes nothing.
    /// <para>
    /// The column a Rollup writes is named in its JSON only, and it is always a column that takes calculated numbers (<c>RelationSpecValidator</c>), so
    /// every such column of the target table counts: at most a calculation that changes nothing.
    /// </para>
    /// <para>⛔ Separate parts, not one join with an <c>OR</c>: with 100,000 formulas the server compared every formula with every column of its table.</para>
    /// </remarks>
    public static IQueryable<int> TablesOf(
        IQueryable<FormulaDef> formulas, IQueryable<ColumnDef> columns, IQueryable<TableRelationDef> relations)
        => (from f in formulas
            join c in columns on f.ColumnDefId equals (int?)c.Id
            where !f.IsDeleted && !c.IsDeleted && !c.IsMonthColumn
            select f.TableDefId)
            .Concat(
                from f in formulas
                join c in columns on f.TableDefId equals c.TableDefId
                where !f.IsDeleted && f.ColumnDefId == null && f.Scope == FormulaScope.Row && !c.IsDeleted && !c.IsMonthColumn
                select f.TableDefId)
            .Concat(
                from r in relations
                join c in columns on r.TargetTableDefId equals c.TableDefId
                where r.IsActive && r.RelationKind == TableRelationKind.Rollup
                      && !c.IsDeleted && !c.IsMonthColumn && c.DataType == CellDataType.Formula
                select r.TargetTableDefId);

    /// <summary>Whether one of the loaded tables may have such a number; the exact answer about relations takes the database.</summary>
    /// <param name="snapshot">Version of the tables: it knows whether there is an active Rollup, not where it writes.</param>
    /// <param name="tables">Tables with their columns and formulas.</param>
    public static bool AnyIn(TemplateVersionSnapshot snapshot, IReadOnlyCollection<TableDef> tables)
        => snapshot.HasActiveRollupOrCheck
           || TablesOf(
                   tables.SelectMany(t => t.Formulas).AsQueryable(), tables.SelectMany(t => t.Columns).AsQueryable(),
                   Enumerable.Empty<TableRelationDef>().AsQueryable())
               .Any();
}
