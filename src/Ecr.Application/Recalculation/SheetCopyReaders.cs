// src/Ecr.Application/Recalculation/SheetCopyReaders.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Recalculation;

/// <summary>fx-copy-reads-edited-sheet: which formulas of a copied sheet read what has changed in the originals of other sheets.</summary>
internal static class SheetCopyReaders
{
    private const byte CellKind = 0;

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
    public static HashSet<int> Of(
        IReadOnlyList<FormulaDependency> dependencies, IReadOnlyCollection<(int TableDefId, int ColumnDefId)> changed,
        RecalculationPlanBuilder.SnapshotIndex index)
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
