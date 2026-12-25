// src/Ecr.Application/Recalculation/SheetCopyReaders.cs
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Recalculation;

/// <summary>fx-copy-reads-edited-sheet: which formulas of a copied sheet read what has changed in the originals of other sheets.</summary>
internal static class SheetCopyReaders
{
    private const byte CellKind = 0;

    /// <summary>A number of one column that a rollup makes of the columns of another table; no dependency of a formula knows of it.</summary>
    /// <param name="Source">Table of the summed column.</param>
    /// <param name="Columns">The summed column and those the rows are matched by.</param>
    /// <param name="Target">Table and column of the number.</param>
    internal sealed record Rollup(int Source, IReadOnlySet<int> Columns, (int Table, int Column) Target);

    /// <summary>The active rollups of a version. One that can't be read is left out, as the calculation leaves it out.</summary>
    /// <param name="relations">Relations of the version.</param>
    /// <param name="snapshot">Version.</param>
    public static IReadOnlyList<Rollup> RollupsOf(IEnumerable<TableRelationDef> relations, TemplateVersionSnapshot snapshot)
    {
        var result = new List<Rollup>();
        var columns = snapshot.ColumnsById.Values.Where(c => !c.IsDeleted).ToLookup(c => c.TableDefId);
        foreach (var relation in relations.Where(r => r.IsActive && r.RelationKind == TableRelationKind.Rollup))
        {
            if (RelationSpecParser.ParseRollup(relation.MapJson) is { IsOk: true, Value: { } spec }
                && RelationSpecParser.ParseMatch(relation.MatchJson) is { IsOk: true, Value: { } match }
                && columns[relation.TargetTableDefId].FirstOrDefault(c => c.Code == spec.TargetColumn) is { } target)
            {
                result.Add(new Rollup(
                    relation.SourceTableDefId,
                    columns[relation.SourceTableDefId]
                        .Where(c => c.Code == spec.SourceColumn || match.Keys.Any(k => k.Source == c.Code)).Select(c => c.Id).ToHashSet(),
                    (relation.TargetTableDefId, target.Id)));
            }
        }

        return result;
    }

    /// <summary>
    /// The live formulas that read, in their own month and from a table of another sheet, one of the columns or a number made of them.
    /// </summary>
    /// <remarks>
    /// What is made of them counts whether or not it has changed: when a job starts again after the original was written, nothing changes in the
    /// original any more, and the copy still has the old number.
    /// </remarks>
    /// <param name="dependencies">What the formulas of the version read.</param>
    /// <param name="changed">Changed columns of the month.</param>
    /// <param name="index">Tables and formulas of the version.</param>
    /// <param name="rollups">Active rollups of the version (<see cref="RollupsOf"/>).</param>
    public static HashSet<int> Of(
        IReadOnlyList<FormulaDependency> dependencies, IReadOnlyCollection<(int TableDefId, int ColumnDefId)> changed,
        RecalculationPlanBuilder.SnapshotIndex index, IReadOnlyList<Rollup> rollups)
    {
        var edges = dependencies
            .Where(d => d.DependsOnKind == CellKind && (d.PeriodOffset is null or 0))
            .Select(d => (Formula: d.FormulaDefId ?? 0, Table: d.TableDefId ?? 0,

                // A predicate may stand on any column of its table; without a column the whole table is read.
                Column: d.FilterJson is null ? d.ColumnDefId : null))
            .Where(e => index.Formulas.ContainsKey(e.Formula) && index.Tables.ContainsKey(e.Table))
            .ToLookup(e => e.Table);

        var result = new HashSet<int>();
        var followed = new HashSet<int>();
        var seen = new HashSet<(int Table, int? Column)>();
        var next = new Queue<(int Table, int? Column)>(changed.Select(c => (c.TableDefId, (int?)c.ColumnDefId)));
        while (next.TryDequeue(out var column))
        {
            if (!seen.Add(column))
            {
                continue;
            }

            foreach (var rollup in rollups.Where(r => r.Source == column.Table && (column.Column is not { } id || r.Columns.Contains(id))))
            {
                next.Enqueue((rollup.Target.Table, rollup.Target.Column));
            }

            foreach (var (formula, table, _) in edges[column.Table].Where(e => e.Column is null || column.Column is null || e.Column == column.Column))
            {
                var owner = index.Formulas[formula];
                if (owner.Table.SheetDefId != index.Tables[table].SheetDefId)
                {
                    _ = result.Add(formula);
                }

                // A formula of a row without a column writes any column of its table.
                if (followed.Add(formula))
                {
                    next.Enqueue((owner.Table.Id, owner.Formula.ColumnDefId));
                }
            }
        }

        return result;
    }
}
