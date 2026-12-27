using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>F268: the cells of the target version that a move gives another number, for <see cref="IApprovedMarkForecast"/>.</summary>
internal static class MovedNumbers
{
    /// <summary>The question about a planned move.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="plan">Which column becomes which.</param>
    /// <param name="signed">Submitted and approved sheets.</param>
    /// <param name="periodKeys">All months of the project.</param>
    /// <param name="closed">Months nobody may type into.</param>
    /// <param name="fillers">What fills the columns besides the formulas.</param>
    /// <param name="typedGone">Columns of the target version in which a typed number goes.</param>
    /// <param name="bindings">Active bindings of both versions.</param>
    public static ApprovedMarkQuestion Of(
        int projectId, TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan,
        IReadOnlyList<VersionMigrationLockedSheet> signed, IReadOnlyList<int> periodKeys, IReadOnlyCollection<CalculationTarget> closed, ColumnFillers fillers,
        IReadOnlyCollection<int> typedGone, IReadOnlyList<VersionMigrationBinding> bindings)
    {
        var tables = Live(from).ToDictionary(t => t.Id);
        var paired = plan.Tables.Where(t => tables.ContainsKey(t.Key)).ToDictionary(t => t.Value, t => tables[t.Key]);
        var lost = ColumnsWithoutFormula.Of(from, to, plan);
        var calculated = new HashSet<MovedCells>(typedGone.Select(c => new MovedCells(c, null)));
        var emptied = new HashSet<MovedCells>();
        foreach (var column in lost)
        {
            var cells = fillers.Replaces(column.TargetColumnDefId) ? calculated : emptied;
            cells.UnionWith(column.AllRows ? [new MovedCells(column.TargetColumnDefId, null)] : column.Rows.Select(r => new MovedCells(column.TargetColumnDefId, r)));
        }

        var newRows = plan.NewRows.ToLookup(r => r.TargetTableDefId, r => r.RowKey);
        foreach (var table in Live(to))
        {
            var columns = table.Columns.Where(c => !c.IsDeleted).ToDictionary(c => c.Id);
            var source = paired.GetValueOrDefault(table.Id);
            var formulas = source is null
                ? table.Formulas.Where(f => !f.IsDeleted)
                : VersionMigrationPlanner.ChangedFormulas(source, table, plan.Columns, plan.Rows);
            foreach (var formula in formulas)
            {
                var row = formula.Scope == FormulaScope.Column ? null : FormulaOutputs.RowKeyOf(table, formula);
                calculated.UnionWith(VersionMigrationPlanner.TargetColumnsOf(formula, columns).Select(c => new MovedCells(c.Id, row)));
            }

            // A new row gets its numbers, and a sum over the rows another one; a row that goes takes its own away.
            var filled = FormulaOutputs.ColumnsOf(table);
            calculated.UnionWith(newRows[table.Id].SelectMany(r => columns.Keys.Where(filled.Contains).Select(c => new MovedCells(c, r))));
            emptied.UnionWith((source?.Rows ?? []).Where(r => !r.IsDeleted && !plan.Rows.ContainsKey(r.Id))
                .SelectMany(r => columns.Keys.Select(c => new MovedCells(c, r.RowKeyValue))));
        }

        return new ApprovedMarkQuestion(
            projectId, from.TemplateVersionId, to.TemplateVersionId, periodKeys, plan.FromPeriodKey, closed, signed, plan.Sheets,
            plan.Columns.Select(c => (c.TargetColumnDefId, c.SourceColumnDefId))
                .Concat(plan.MonthColumns.Select(c => (c.TargetColumnDefId, c.SourceColumnDefId)))
                .DistinctBy(c => c.TargetColumnDefId)
                .ToDictionary(c => c.TargetColumnDefId, c => c.SourceColumnDefId))
        {
            Calculated = calculated,
            Emptied = emptied,
            Results =
            [
                .. VersionMigrationBindings.ChangedColumns(bindings, plan.Columns)
                    .Union(VersionMigrationBindings.AddedColumns(bindings, plan.Columns, to, [.. plan.Tables.Values])),
            ],
            TypedGone = typedGone,
            Late = [.. plan.LateColumns.Select(c => (c.ColumnDefId, c.SheetDefId)).Union(plan.LateColumnReaders)],
        };
    }

    private static IEnumerable<TableDef> Live(TemplateVersionSnapshot version)
        => version.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).Where(t => !t.IsDeleted);
}
