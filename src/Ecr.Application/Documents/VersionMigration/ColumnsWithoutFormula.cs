// src/Ecr.Application/Documents/VersionMigration/ColumnsWithoutFormula.cs
using Ecr.Application.Documents.FormulaOverride;
using Ecr.Application.Recalculation;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>A computed column that has lost its formula with the target version: where its numbers are before the move and after it.</summary>
/// <param name="SourceColumnDefId">Column of the source version.</param>
/// <param name="TargetColumnDefId">Column of the target version.</param>
/// <param name="Month">The only month (1..12) whose numbers go to this column; 0 - every month.</param>
/// <param name="OnceForYear">The target version shows its number in all months of the year (in a project of months, <see cref="ColumnsWithoutFormula.OfProjectAsync"/>).</param>
/// <param name="AllRows">A formula of the column filled every row: <paramref name="Rows"/> are the exceptions. Otherwise they are the only rows.</param>
/// <param name="Rows">Keys of rows.</param>
public sealed record ColumnWithoutFormula(
    int SourceColumnDefId, int TargetColumnDefId, int Month, bool OnceForYear, bool AllRows, IReadOnlyList<string> Rows);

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

/// <summary>How many numbers of a column a move would take away in a month.</summary>
/// <param name="SourceColumnDefId">Column of the source version.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="Held">The month is submitted, approved or closed (of a number of the year: some month of it), so the numbers stay.</param>
/// <param name="Numbers">Numbers.</param>
public sealed record NumbersWithoutFormulaCount(int SourceColumnDefId, int PeriodKey, bool Held, long Numbers);

/// <summary>
/// What gives columns of a version their numbers besides the formulas of the template (<see cref="FormulaOverridePolicy"/>, <see cref="FormulaOutputs"/>): the one
/// answer to "who fills this column" for the preview, the marks of typed numbers and the numbers that are taken away.
/// </summary>
/// <param name="Totals">A rollup of another table writes the cell, over the calculated number that stands there; a typed one it leaves alone.</param>
/// <param name="Results">A methodology gives the number. It is never written into the cell, but what stands there is not shown (<see cref="Calculations.CalculatedCellOverlay"/>).</param>
/// <remarks>A source fills no computed column: a binding is refused there, and the load of a mapping leaves such a cell out.</remarks>
public sealed record ColumnFillers(IReadOnlySet<int> Totals, IReadOnlySet<int> Results)
{
    /// <summary>Only the formulas.</summary>
    public static ColumnFillers None { get; } = new(new HashSet<int>(), new HashSet<int>());

    /// <summary>Whether the column shows another calculated number once its formula is gone.</summary>
    /// <param name="columnDefId">Column.</param>
    public bool Replaces(int columnDefId) => Totals.Contains(columnDefId) || Results.Contains(columnDefId);
}

/// <summary>
/// Point 61: the new version has taken a formula away and nobody can type into its column. The number it left would be shown and reported for ever, and no
/// calculation would change it.
/// </summary>
internal static class ColumnsWithoutFormula
{
    /// <summary>Kind of the item of the preview.</summary>
    public const string ItemKind = "NumberWithoutFormula";

    /// <summary>The numbers of submitted, approved and closed months: they stay until such a month is open again and calculated.</summary>
    public const string KeptItemKind = "NumberKeptWithoutFormula";

    /// <summary>Reason in the journal when a move or a calculation empties such a cell.</summary>
    public const string Reason = "No formula";

    /// <summary>
    /// The computed columns whose formula the target version does not have. Not one that is for typing there: such a move is refused while the column holds numbers.
    /// </summary>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="plan">Which column becomes which.</param>
    public static IReadOnlyList<ColumnWithoutFormula> Of(
        TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan)
    {
        var before = Tables(from).Where(t => t.Formulas.Any(f => !f.IsDeleted)).ToDictionary(t => t.Id);
        if (before.Count == 0)
        {
            return [];
        }

        var after = Tables(to).ToDictionary(t => t.Id);
        var layout = to.YearLayout ? TemplateLayout.YearWithMonthColumns : TemplateLayout.PerMonthCopies;
        var found = new List<ColumnWithoutFormula>();
        foreach (var (sourceId, targetId, month) in plan.Columns.Select(c => (c.SourceColumnDefId, c.TargetColumnDefId, 0))
                     .Concat(plan.MonthColumns.Select(c => (c.SourceColumnDefId, c.TargetColumnDefId, c.MonthNumber)))
                     .OrderBy(c => c.TargetColumnDefId))
        {
            if (!from.ColumnsById.TryGetValue(sourceId, out var source) || !before.TryGetValue(source.TableDefId, out var sourceTable)
                || !to.ColumnsById.TryGetValue(targetId, out var target) || target is not { IsDeleted: false, IsComputed: true }
                || !after.TryGetValue(target.TableDefId, out var table))
            {
                continue;
            }

            var (wasAll, wasRows) = FilledBy(sourceTable, source);
            var (isAll, isRows) = FilledBy(table, target);
            var rows = wasAll ? isRows : [.. wasRows.Except(isRows, StringComparer.Ordinal)];
            if (!isAll && (wasAll || rows.Count > 0))
            {
                found.Add(new ColumnWithoutFormula(
                    sourceId, targetId, month, PublishChecks.HasOneValueForYear(layout, table.LayoutKind, target.IsMonthColumn), wasAll,
                    [.. rows.Order(StringComparer.Ordinal)]));
            }
        }

        return found;
    }

    /// <summary>
    /// The same in the version a document stands on: the computed columns with rows no formula of it fills, whatever took the formula away. The rows some
    /// formula does fill are the exceptions.
    /// </summary>
    /// <param name="version">The version.</param>
    public static IReadOnlyList<ColumnWithoutFormula> In(TemplateVersionSnapshot version)
    {
        var layout = version.YearLayout ? TemplateLayout.YearWithMonthColumns : TemplateLayout.PerMonthCopies;
        var found = new List<ColumnWithoutFormula>();
        foreach (var table in version.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).Where(t => !t.IsDeleted))
        {
            foreach (var column in table.Columns.Where(c => c is { IsDeleted: false, IsComputed: true }))
            {
                if (FilledBy(table, column) is { All: false } filled)
                {
                    found.Add(new ColumnWithoutFormula(
                        column.Id, column.Id, Month: 0, PublishChecks.HasOneValueForYear(layout, table.LayoutKind, column.IsMonthColumn), AllRows: true,
                        [.. filled.Rows.Order(StringComparer.Ordinal)]));
                }
            }
        }

        return found;
    }

    /// <summary>
    /// The columns as a project has them. <see cref="ColumnWithoutFormula.OnceForYear"/> is what the layout says, and only a project of months keeps a number once
    /// for the year: every quarter has its own, and another quarter that is approved holds nothing (F308, as <c>rpt.fn_OtherMonthOwns</c>).
    /// </summary>
    /// <param name="columns">Columns.</param>
    /// <param name="periodKind">Asks for the kind of the periods, only when it matters; <c>null</c> - months.</param>
    public static async Task<IReadOnlyList<ColumnWithoutFormula>> OfProjectAsync(
        IReadOnlyList<ColumnWithoutFormula> columns, Func<Task<PeriodKind?>> periodKind)
        => columns.Any(c => c.OnceForYear) && await periodKind().ConfigureAwait(false) is not (null or PeriodKind.Monthly)
            ? [.. columns.Select(c => c with { OnceForYear = false })]
            : columns;

    /// <summary>One item for a column of the source version: how many numbers go, and in which months.</summary>
    /// <param name="counts">Numbers by column and month.</param>
    /// <param name="source">Source version.</param>
    /// <param name="kind">What becomes of the numbers.</param>
    /// <param name="periodKind">Kind of the periods of the project, which names them (J17); <c>null</c> - months.</param>
    public static IEnumerable<VersionMigrationItem> Items(
        IEnumerable<NumbersWithoutFormulaCount> counts, TemplateVersionSnapshot source, string kind = ItemKind,
        PeriodKind? periodKind = null)
        => counts.GroupBy(c => c.SourceColumnDefId).OrderBy(g => g.Key).Select(g => new VersionMigrationItem(
            FormulaOverrideMigration.PathOf(source, source.ColumnsById[g.Key]), kind, ChangeClass.Presentation, g.Sum(c => c.Numbers),
            NewValue: Permits.Validity.PermitMonthCoverage.DescribePeriods(g.Select(c => c.PeriodKey).Distinct().Order(), periodKind)));

    /// <summary>Whether a formula fills the column in every row, and in which rows formulas of a row or of a cell do.</summary>
    /// <remarks>A formula of a row that names no column fills only the columns that take a number (<see cref="FormulaOutputs.TotalsOfRows"/>).</remarks>
    private static (bool All, HashSet<string> Rows) FilledBy(TableDef table, ColumnDef column)
    {
        var takesTotals = FormulaTargetTypes.Accepts(column.DataType, Ecr.Expressions.Ast.ExpressionValueType.Number);
        var rows = new HashSet<string>(StringComparer.Ordinal);
        foreach (var formula in table.Formulas.Where(
                     f => !f.IsDeleted && (f.ColumnDefId == column.Id || (f.ColumnDefId is null && (takesTotals || f.Scope != FormulaScope.Row)))))
        {
            if (formula.Scope == FormulaScope.Column)
            {
                return (true, []);
            }

            if (FormulaOutputs.RowKeyOf(table, formula) is { } key)
            {
                rows.Add(key);
            }
        }

        return (false, rows);
    }

    private static IEnumerable<TableDef> Tables(TemplateVersionSnapshot version) => version.Sheets.SelectMany(s => s.Tables);
}
