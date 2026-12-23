// tests/Ecr.Application.Tests/Calculations/MonthColumnNamesTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>ms-bindings-month-metadata: which name a month column holds. The publication, the calculation and the recalculation ask here.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage4)]
[Trait("Requirement", "ms-bindings-month-metadata")]
public sealed class MonthColumnNamesTests
{
    [Fact]
    public void Without_links_the_naming_of_the_installation_decides()
    {
        var names = new MonthColumnNames([], MonthColumnCodes.From("{code}__{month}"));

        Assert.Equal("CO2", Assert.Single(names.NamesOf(1, "CO2__3", 3)));
        Assert.Empty(names.NamesOf(1, "CO2__3", 4));
        Assert.Empty(names.NamesOf(1, "CO2_M03", 3));
        Assert.Empty(names.NamesOf(1, "CO2__3", null));
        Assert.Equal("CO2__3", names.UsualCodeOf("CO2", 3));
    }

    [Fact]
    public void A_column_with_a_link_holds_only_the_linked_names()
    {
        var names = new MonthColumnNames([new("NOX", 1, 1), new("SOX", 1, 1)], MonthColumnCodes.Default);

        Assert.Equal(["NOX", "SOX"], names.NamesOf(1, "CO2_M01", 1));
        Assert.True(names.IsLinked(1));
        Assert.Equal("CO2", Assert.Single(names.NamesOf(2, "CO2_M02", 2)));
    }

    /// <summary>Eleven links of twelve: the twelfth month is empty, its usual code does not fill it.</summary>
    [Fact]
    public void A_name_with_a_link_is_not_completed_by_codes()
    {
        var names = new MonthColumnNames(
            Enumerable.Range(1, 11).Select(m => new MonthLink("CO2", m, m)), MonthColumnCodes.Default);

        Assert.Empty(names.NamesOf(12, "co2_M12", 12));
        Assert.Null(names.UsualCodeOf("co2", 12));
        Assert.Equal(11, names.LinkedColumnOf("co2", 11));
        Assert.Null(names.LinkedColumnOf("co2", 12));
    }

    /// <summary>The links and the naming come with the structure of the template version; a link to a deleted column says nothing.</summary>
    [Fact]
    public void A_template_version_brings_its_links_and_the_naming()
    {
        var template = new TemplateBuilder();
        var table = template.Table(template.Sheet("S"), "T", layout: TableLayoutKind.MonthsInColumns);
        ColumnDef Month(string code, byte month)
        {
            var column = template.Column(table, code);
            column.SetMonth(true, month);
            return column;
        }

        var january = Month("JAN", 1);
        var february = Month("FEB", 2);
        var deleted = Month("GONE", 3);
        deleted.SoftDelete(1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var snapshot = template.Build() with
        {
            MonthCodes = MonthColumnCodes.From("{code}_X{month}"),
            MonthInputAliases = new Dictionary<(int TableDefId, int MonthNumber), IReadOnlyList<MonthInputAlias>>
            {
                [(table.Id, 1)] = [new MonthInputAlias(table.Id, "NOX", 1, january.Id)],
                [(table.Id, 3)] = [new MonthInputAlias(table.Id, "SOX", 3, deleted.Id)],
            },
        };

        var names = MonthColumnNames.Of(snapshot, table.Id);

        Assert.Same(names, MonthColumnNames.Of(snapshot, table.Id));
        Assert.Equal("NOX", Assert.Single(names.NamesOf(january)));
        Assert.Empty(names.NamesOf(february));
        Assert.False(names.IsLinked("SOX"));
        Assert.Equal("CO2_X2", names.UsualCodeOf("CO2", 2));
        Assert.False(MonthColumnNames.Of(snapshot, table.Id + 1).IsLinked("NOX"));
    }
}
