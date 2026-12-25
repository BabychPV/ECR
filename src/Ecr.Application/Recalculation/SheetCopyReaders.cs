// src/Ecr.Application/Recalculation/SheetCopyReaders.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Recalculation;

/// <summary>fx-copy-reads-edited-sheet: which formulas of a copied sheet read what has changed in the originals of other sheets.</summary>
internal static class SheetCopyReaders
{
    private const byte CellKind = 0;

    /// <summary>The live formulas that read one of the columns in their own month and from a table of another sheet.</summary>
    /// <param name="dependencies">What the formulas of the version read.</param>
    /// <param name="changed">Changed columns of the month.</param>
    /// <param name="index">Tables and formulas of the version.</param>
    public static HashSet<int> Of(
        IReadOnlyList<FormulaDependency> dependencies, IReadOnlyCollection<(int TableDefId, int ColumnDefId)> changed,
        RecalculationPlanBuilder.SnapshotIndex index)
    {
        var columns = changed as IReadOnlySet<(int, int)> ?? changed.ToHashSet();
        var tables = changed.Select(c => c.TableDefId).ToHashSet();
        return
        [
            .. from dependency in dependencies
               where dependency.DependsOnKind == CellKind && (dependency.PeriodOffset is null or 0)
               let formula = dependency.FormulaDefId ?? 0
               let table = dependency.TableDefId ?? 0
               where tables.Contains(table)

                     // A predicate may stand on any column of its table; without a column the whole table is read.
                     && (dependency.ColumnDefId is not { } column || dependency.FilterJson is not null || columns.Contains((table, column)))
                     && index.Formulas.TryGetValue(formula, out var owner)
                     && index.Tables.TryGetValue(table, out var read)
                     && owner.Table.SheetDefId != read.SheetDefId
               select formula,
        ];
    }
}
