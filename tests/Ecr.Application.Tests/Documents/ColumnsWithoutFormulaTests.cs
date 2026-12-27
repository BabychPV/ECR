// tests/Ecr.Application.Tests/Documents/ColumnsWithoutFormulaTests.cs
using Ecr.Application.Documents.VersionMigration;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>Point 61: which columns of the new version have lost what filled them.</summary>
[Trait("Finding", "P61")]
public sealed class ColumnsWithoutFormulaTests
{
    private const int Column = 1;
    private const int Row = 7;

    /// <summary>Columns before and after have the ids 101 and 201, rows 107 and 207.</summary>
    [Theory]
    [InlineData(CellDataType.Calculated, FormulaScope.Column, null, "all but ")]
    [InlineData(CellDataType.Formula, FormulaScope.Column, null, "all but ")]
    [InlineData(CellDataType.Calculated, FormulaScope.Column, FormulaScope.Column, null)] // the formula is there still
    [InlineData(CellDataType.Decimal, FormulaScope.Column, null, null)] // a person can type here
    [InlineData(CellDataType.Calculated, null, null, null)] // no formula before: somebody else fills it
    [InlineData(CellDataType.Calculated, FormulaScope.Column, FormulaScope.Cell, "all but R")] // one cell still has a formula
    [InlineData(CellDataType.Formula, FormulaScope.Column, FormulaScope.Row, "all but R")] // so has one row
    [InlineData(CellDataType.Calculated, FormulaScope.Column, FormulaScope.Row, "all but ")] // the total of a row does not fill such a column
    [InlineData(CellDataType.Calculated, FormulaScope.Row, null, null)] // nor did it before: the number is somebody else's
    [InlineData(CellDataType.Formula, FormulaScope.Row, null, "only R")] // the other rows never had a formula
    [InlineData(CellDataType.Calculated, FormulaScope.Cell, null, "only R")]
    [InlineData(CellDataType.Formula, FormulaScope.Row, FormulaScope.Cell, null)]
    [InlineData(CellDataType.Formula, FormulaScope.Row, FormulaScope.Column, null)]
    public void A_computed_column_counts_when_its_formula_is_gone(CellDataType type, FormulaScope? before, FormulaScope? after, string? expected)
    {
        var from = Version(1, type, before);
        var to = Version(2, type, after);
        var found = ColumnsWithoutFormula.Of(from, to, VersionMigrationPlanner.Plan(from, to, [], new Dictionary<int, long>()));

        if (expected is null)
        {
            Assert.Empty(found);
            return;
        }

        var column = Assert.Single(found);
        Assert.Equal((101, 201, 0, false), (column.SourceColumnDefId, column.TargetColumnDefId, column.Month, column.OnceForYear));
        Assert.Equal(expected, (column.AllRows ? "all but " : "only ") + string.Join(",", column.Rows));
    }

    /// <summary>J17: in a project of quarters the preview names quarters.</summary>
    [Theory]
    [InlineData(PeriodKind.Monthly, "01.01–28.02.2026")]
    [InlineData(PeriodKind.Quarterly, "Q1 2026, Q2 2026")]
    [Trait("Finding", "J17")]
    public void The_periods_of_the_numbers_are_named_by_their_kind(PeriodKind kind, string expected)
    {
        NumbersWithoutFormulaCount[] counts = [new(101, 202602, Held: false, 2), new(101, 202601, Held: false, 1)];

        var item = Assert.Single(ColumnsWithoutFormula.Items(counts, Version(1, CellDataType.Calculated, FormulaScope.Column), periodKind: kind));

        Assert.Equal((3L, expected), (item.Values, item.NewValue));
    }

    private static TemplateVersionSnapshot Version(int version, CellDataType type, FormulaScope? scope)
    {
        var sheet = new SheetDef(version, EcrCode.Create("S"), Name("S"), 1);
        SetId(sheet, version * 1000);
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, (version * 100) + 10);
        sheet.AddTable(table);
        var column = new ColumnDef(table.Id, EcrCode.Create("C"), Name("C"), 1, type);
        SetId(column, (version * 100) + Column);
        table.AddColumn(column);
        var row = new RowDef(table.Id, RowKey.Create("R"), 1, Name("R"), RowKind.Item);
        SetId(row, (version * 100) + Row);
        table.AddRow(row);
        if (scope is { } of)
        {
            var formula = new FormulaDef(table.Id, of, "6 * 7", ExpressionDialect.Template);
            if (of == FormulaScope.Column)
            {
                formula.AssignColumn(column.Id);
            }
            else if (of == FormulaScope.Row)
            {
                formula.AssignRow(row.Id);
            }
            else
            {
                formula.AssignCell(row.Id, column.Id);
            }

            table.AddFormula(formula);
        }

        return new(
            version, PresentationRevision: 0, Sheets: [sheet], ColumnsById: new Dictionary<int, ColumnDef> { [column.Id] = column },
            RowsByKey: new Dictionary<(int, string), RowDef> { [(table.Id, "R")] = row });
    }

    private static void SetId(object entity, int id) => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
