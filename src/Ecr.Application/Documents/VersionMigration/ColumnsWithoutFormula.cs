// src/Ecr.Application/Documents/VersionMigration/ColumnsWithoutFormula.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>A computed column of the target version that no formula fills any more.</summary>
/// <param name="TableDefId">Table of the target version.</param>
/// <param name="ColumnDefId">Column of the target version.</param>
/// <param name="FilledRows">Rows of the template that a formula of a single cell still fills.</param>
public sealed record ColumnWithoutFormula(int TableDefId, int ColumnDefId, IReadOnlyList<int> FilledRows);

/// <summary>A number a formula has given, taken away with it.</summary>
/// <param name="PeriodKey">Month that keeps the cell.</param>
/// <param name="TableRowId">Row.</param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="RowKey">Key of the row.</param>
/// <param name="ValueNumeric">The number.</param>
/// <param name="ValueString">The error in its place.</param>
public sealed record NumberWithoutFormula(
    int PeriodKey, long TableRowId, int ColumnDefId, long DocumentId, string RowKey, decimal? ValueNumeric, string? ValueString);

/// <summary>
/// Point 61: the new version has taken a formula away and nobody can type into its column. The number it left would be shown and reported for ever, and no
/// calculation would change it.
/// </summary>
internal static class ColumnsWithoutFormula
{
    /// <summary>The computed columns whose formula the target version does not have. An input column keeps its number: a person can correct it.</summary>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="plan">Which column becomes which.</param>
    public static IReadOnlyList<ColumnWithoutFormula> Of(TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan)
    {
        var calculatedBefore = Formulas(from).Where(f => f.ColumnDefId is not null).Select(f => f.ColumnDefId!.Value).ToHashSet();
        if (calculatedBefore.Count == 0)
        {
            return [];
        }

        var now = Formulas(to).Where(f => f.ColumnDefId is not null).ToLookup(f => f.ColumnDefId!.Value, f => f.RowDefId);
        return
        [
            .. plan.Columns.Select(c => (c.SourceColumnDefId, c.TargetColumnDefId))
                .Concat(plan.MonthColumns.Select(c => (c.SourceColumnDefId, c.TargetColumnDefId)))
                .Where(c => calculatedBefore.Contains(c.SourceColumnDefId))
                .Select(c => c.TargetColumnDefId)
                .Distinct()
                .Order()
                .Where(id => to.ColumnsById.TryGetValue(id, out var column) && column is { IsDeleted: false, IsComputed: true } && !now[id].Contains(null))
                .Select(id => new ColumnWithoutFormula(to.ColumnsById[id].TableDefId, id, [.. now[id].Select(row => row!.Value).Distinct().Order()])),
        ];
    }

    private static IEnumerable<FormulaDef> Formulas(TemplateVersionSnapshot version)
        => version.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Formulas).Where(f => !f.IsDeleted);
}
