// tests/Ecr.Application.Tests/Documents/MonthInputColumnsTests.cs
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// months-by-data: which cell a person must fill (missing inputs, required inputs, the refusal of a submission) is told by the
/// links of the template (<c>cfg.MonthInputAlias</c>) and the month of the column, not by a code that ends with <c>_M10</c>.
/// </summary>
public sealed class MonthInputColumnsTests
{
    private const int October = 10;

    /// <summary>The input is found whatever the codes are; a code that looks like another month does not matter.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "months-by-data")]
    [InlineData("Volume_M10", false)]
    [InlineData("OctVolume", true)]
    [InlineData("Volume_M05", true)]
    public void The_column_of_the_month_is_found_whatever_its_code(string code, bool linked)
    {
        var found = Resolve(code, linked ? ("Volume", October) : null);

        Assert.Equal(code, found?.Code);
    }

    /// <summary>
    /// The code follows the usual pattern, but the template says otherwise: the column holds another name, or the asked name is
    /// linked (here in January) and has no column in October. A person must not be sent to this cell.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "months-by-data")]
    [InlineData("Density", October)]
    [InlineData("Volume", 1)]
    public void A_column_the_template_does_not_give_to_the_name_is_not_found_by_its_code(string linkedName, int linkedMonth)
    {
        var found = Resolve("Volume_M10", (linkedName, linkedMonth));

        Assert.Null(found?.Code);
    }

    private static ColumnDef? Resolve(string october, (string Name, int Month)? link)
    {
        var template = new TemplateBuilder { TemplateVersionId = 11 };
        var table = template.Table(template.Sheet("S1"), "T1", TableRowMode.Dynamic, TableLayoutKind.MonthsInColumns);
        var january = template.Column(table, "JanVolume");
        january.SetMonth(true, 1);
        var column = template.Column(table, october);
        column.SetMonth(true, October);
        var aliases = new Dictionary<(int TableDefId, int MonthNumber), IReadOnlyList<MonthInputAlias>>();
        if (link is { } l)
        {
            aliases[(table.Id, l.Month)] =
                [new MonthInputAlias(table.Id, l.Name, (byte)l.Month, l.Month == October ? column.Id : january.Id)];
        }

        return MonthInputColumns.Resolve(
            template.Build() with { MonthInputAliases = aliases },
            table.Id,
            "Volume",
            October,
            table.Columns.ToDictionary(c => c.Code, StringComparer.OrdinalIgnoreCase));
    }
}
