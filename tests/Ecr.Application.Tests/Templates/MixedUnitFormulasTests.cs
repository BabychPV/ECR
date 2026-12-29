using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>Which formulas <see cref="MixedUnitFormulas"/> names; the publication itself is in <see cref="PublishMixedUnitsTests"/>.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage4)]
[Trait("Requirement", "ФВ-16.8")]
public sealed class MixedUnitFormulasTests
{
    private const int Kilogram = 3;
    private const int Tonne = 4;
    private const int Gram = 5;

    private static readonly UnitCatalogSnapshot Units = new(
        new Dictionary<string, UnitRef>
        {
            ["kg"] = new(Kilogram, "kg", 1),
            ["t"] = new(Tonne, "t", 1, SymbolL10n: new Dictionary<string, string> { ["en"] = "tonnes" }),
            ["g"] = new(Gram, "g", 1),
        },
        new Dictionary<string, int>());

    /// <summary>Items: rows 7001001 and 7001003 in kg, 7001002 in t, 7001004 without a unit; Open: the unit is chosen in each row.</summary>
    [Theory]
    [InlineData("SUM([Items].[7001001:7001002].[Amount])", "kg, tonnes")]
    [InlineData("[Items].[7001001].[Amount] + [Items].[7001002].[Amount]", "kg, tonnes")]
    [InlineData("[Items].[7001001].[Amount] - ROUND([Items].[7001002].[Amount], 1)", "kg, tonnes")]
    [InlineData("SUM([Items].[7001001].[Amount], [Items].[7001002].[Amount]) * 2", "kg, tonnes")]
    [InlineData("IF([Items].[7001001].[Amount] > 0, SUM([Items].[7001001:7001002].[Amount]), 0)", "kg, tonnes")]
    [InlineData("SUM([Items].[7001001].[Amount], [Items].[7001003].[Amount])", null)]
    [InlineData("SUM([Items].[7001003:7001004].[Amount])", null)]
    [InlineData("SUM([Items].[7001001:7001002].[InGrams])", null)]
    [InlineData("[Items].[7001001].[Amount] + [Items].[7001002].[InGrams]", "kg, g")]
    [InlineData("COUNT([Items].[7001001:7001002].[Amount])", null)]
    [InlineData("SUM(CONVERT([Items].[7001001].[Amount], 'kg', 't'), [Items].[7001002].[Amount])", null)]
    [InlineData("[Items].[7001001].[Amount] / 1000 + [Items].[7001002].[Amount]", null)]
    [InlineData("IF([Items].[7001004].[Amount] > 0, [Items].[7001001].[Amount], [Items].[7001002].[Amount])", null)]
    [InlineData("SUM([Open].[7002001:7002002].[Volume])", "chosen")]
    [InlineData("[Open].[7002001].[Volume] + [Items].[7001001].[Amount]", "kg, chosen")]
    [InlineData("[Open].[7002001].[Volume] + [Open].[7002001].[Spare]", null)]
    [InlineData("SUM([Open].[7002001:7002002].[Remarks])", null)]
    [InlineData("IF([Items].[7001001].[Amount] > [Items].[7001002].[Amount], 1, 0)", "kg, tonnes")]
    [InlineData("IF([Items].[7001001].[Amount] >= [Items].[7001003].[Amount], 1, 0)", null)]
    [InlineData("IF([Items].[7001001].[Amount] > CONVERT([Items].[7001002].[Amount], 't', 'kg'), 1, 0)", null)]
    public void Only_amounts_of_rows_with_different_units_that_are_combined_are_named(string expression, string? told)
    {
        var builder = new TemplateBuilder();
        var sheet = Sheet(builder);
        var totals = builder.Table(sheet, "Totals");
        var total = builder.Column(totals, "Total");
        builder.Row(totals, "7009000");
        builder.Formula(totals, expression, column: total);

        var found = MixedUnitFormulas.Find(builder.Version(), new RealFormulaEngine(), Units);

        Assert.Equal(told is null ? Array.Empty<string>() : [told], found.Select(Told));
        Assert.All(found, f => Assert.Equal(("Waste", "Totals", "Total", 1),
            (f.SheetNameL10n.Get("en"), f.TableNameL10n.Get("en"), Assert.Single(f.NamesL10n).Get("en"), f.Formulas)));
    }

    /// <summary>A formula of a column stands in every row: its own row is another one each time.</summary>
    [Theory]
    [InlineData("[Amount] + [7001001].[Amount]", Tonne, true)]
    [InlineData("[Amount] + [7001001].[Amount]", Kilogram, false)]
    [InlineData("[Amount] + [Spare]", Tonne, false)]
    public void The_own_row_of_a_column_formula_is_every_row_of_the_table(string expression, int secondRow, bool warned)
    {
        var builder = new TemplateBuilder();
        var table = builder.Table(builder.Sheet("Waste"), "Items");
        builder.Column(table, "Amount");
        builder.Column(table, "Spare");
        builder.Row(table, "7001001").SetUnit(Kilogram);
        builder.Row(table, "7001002").SetUnit(secondRow);
        builder.Formula(table, expression, column: builder.Column(table, "Both"));

        var found = MixedUnitFormulas.Find(builder.Version(), new RealFormulaEngine(), Units);

        Assert.Equal(warned ? ["kg, tonnes"] : Array.Empty<string>(), found.Select(Told));
    }

    /// <summary>
    /// A computed column without a unit of its own says nothing about its unit, unless its formula only copies or adds amounts of the same row.
    /// </summary>
    [Theory]
    [InlineData("CONVERT([Amount], 't', 'kg')", CellDataType.Formula, false)]
    [InlineData("[Amount] / [Spare]", CellDataType.Formula, false)]
    [InlineData("[Amount] * 1000", CellDataType.Decimal, false)]
    [InlineData("[Amount] + [7001001].[Amount]", CellDataType.Formula, false)]
    [InlineData("[InGrams]", CellDataType.Formula, false)]
    [InlineData("[Ratio] + [Amount]", CellDataType.Formula, false)]
    [InlineData(null, CellDataType.Calculated, false)]
    [InlineData("[Amount]", CellDataType.Formula, true)]
    [InlineData("ROUND(SUM([Amount], [Spare]), 2)", CellDataType.Formula, true)]
    [InlineData("[Amount] - [Copy]", CellDataType.Decimal, true)]
    public void A_computed_column_has_the_unit_of_the_row_only_when_its_formula_shows_it(string? expression, CellDataType type, bool warned)
    {
        var builder = new TemplateBuilder();
        var sheet = builder.Sheet("Waste");
        var items = builder.Table(sheet, "Items");
        builder.Column(items, "Amount");
        builder.Column(items, "Spare");
        builder.Column(items, "InGrams", unitId: Gram);
        builder.Formula(items, "[Amount] / [Spare]", column: builder.Column(items, "Ratio", CellDataType.Formula));
        builder.Formula(items, "[Amount]", column: builder.Column(items, "Copy", CellDataType.Formula));
        var computed = builder.Column(items, "InKg", type);
        if (expression is not null)
        {
            builder.Formula(items, expression, column: computed);
        }

        builder.Row(items, "7001001").SetUnit(Kilogram);
        builder.Row(items, "7001002").SetUnit(Tonne);
        var totals = builder.Table(sheet, "Totals");
        builder.Row(totals, "7009000");
        builder.Formula(totals, "SUM([Items].[7001001:7001002].[InKg])", column: builder.Column(totals, "Total"));

        var found = MixedUnitFormulas.Find(builder.Version(), new RealFormulaEngine(), Units);

        Assert.Equal(warned ? ["kg, tonnes"] : Array.Empty<string>(), found.Where(f => f.TableNameL10n.Get("en") == "Totals").Select(Told));
    }

    [Fact]
    public void Formulas_of_a_table_with_the_same_units_make_one_line()
    {
        var builder = new TemplateBuilder();
        var sheet = Sheet(builder);
        var totals = builder.Table(sheet, "Totals");
        builder.Row(totals, "7009000");
        foreach (var number in Enumerable.Range(1, 7))
        {
            builder.Formula(totals, "SUM([Items].[7001001:7001002].[Amount])", column: builder.Column(totals, $"Total{number}"));
        }

        var line = Assert.Single(MixedUnitFormulas.Find(builder.Version(), new RealFormulaEngine(), Units));

        Assert.Equal((7, 5), (line.Formulas, line.NamesL10n.Count));
    }

    private static string Told(MixedUnitsDto line)
        => string.Join(", ", line.UnitsL10n.Select(u => u.Get("en")).Append(line.ChosenInRows ? "chosen" : null).Where(u => u is not null));

    private static SheetDef Sheet(TemplateBuilder builder)
    {
        var sheet = builder.Sheet("Waste");
        var items = builder.Table(sheet, "Items");
        builder.Column(items, "Amount");
        builder.Column(items, "InGrams", unitId: Gram);
        builder.Row(items, "7001001").SetUnit(Kilogram);
        builder.Row(items, "7001002").SetUnit(Tonne);
        builder.Row(items, "7001003").SetUnit(Kilogram);
        builder.Row(items, "7001004");

        var open = builder.Table(sheet, "Open");
        builder.Column(open, "Volume");
        builder.Column(open, "Spare");
        builder.Column(open, "Measure", CellDataType.Unit);
        builder.Column(open, "Remarks");
        builder.Row(open, "7002001");
        builder.Row(open, "7002002");
        return sheet;
    }
}
