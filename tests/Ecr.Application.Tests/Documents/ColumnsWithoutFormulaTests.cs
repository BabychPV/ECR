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
    [InlineData(CellDataType.Calculated, true, false, false, true)]
    [InlineData(CellDataType.Formula, true, false, false, true)]
    [InlineData(CellDataType.Calculated, true, true, false, false)] // the formula is there still
    [InlineData(CellDataType.Decimal, true, false, false, false)] // a person can type here
    [InlineData(CellDataType.Calculated, false, false, false, false)] // no formula before: somebody else fills it
    [InlineData(CellDataType.Calculated, true, false, true, true)] // one cell still has a formula
    public void A_computed_column_counts_when_its_formula_is_gone(CellDataType type, bool before, bool after, bool cellAfter, bool counts)
    {
        var from = Version(1, type, before, cell: false);
        var to = Version(2, type, after, cellAfter);
        var found = ColumnsWithoutFormula.Of(from, to, VersionMigrationPlanner.Plan(from, to, [], new Dictionary<int, long>()));

        if (!counts)
        {
            Assert.Empty(found);
            return;
        }

        var column = Assert.Single(found);
        Assert.Equal((210, 201), (column.TableDefId, column.ColumnDefId));
        Assert.Equal(cellAfter ? [207] : [], column.FilledRows);
    }

    private static TemplateVersionSnapshot Version(int version, CellDataType type, bool formula, bool cell)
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
        if (formula)
        {
            var ofColumn = new FormulaDef(table.Id, FormulaScope.Column, "6 * 7", ExpressionDialect.Template);
            ofColumn.AssignColumn(column.Id);
            table.AddFormula(ofColumn);
        }

        if (cell)
        {
            var ofCell = new FormulaDef(table.Id, FormulaScope.Cell, "6 * 7", ExpressionDialect.Template);
            ofCell.AssignCell(row.Id, column.Id);
            table.AddFormula(ofCell);
        }

        return new(
            version, PresentationRevision: 0, Sheets: [sheet], ColumnsById: new Dictionary<int, ColumnDef> { [column.Id] = column },
            RowsByKey: new Dictionary<(int, string), RowDef> { [(table.Id, "R")] = row });
    }

    private static void SetId(object entity, int id) => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
