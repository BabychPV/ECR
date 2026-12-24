using Ecr.Application.Permits.Bindings;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Permits;

/// <summary>fx-small-findings-2312 AC-6: the warning "approved months show the cells" calls a sheet by its name, in every language the name has.</summary>
public sealed class PermitWarningNamesTests
{
    private static readonly PermitBindingIssue Warning = new(
        "binding.warning.approvedMonths",
        new Dictionary<string, string> { ["count"] = "2", ["months"] = "S1: 02.2026" },
        "2 cells were not updated: approved months (S1: 02.2026) show them.");

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void The_sheet_is_named_in_each_language_and_the_code_stays_for_a_sheet_without_a_name()
    {
        var names = new Dictionary<string, LocalizedText>(StringComparer.Ordinal)
        {
            ["S1"] = new(new Dictionary<string, string> { ["en"] = "Pumps", ["ru"] = "Насосы" }),
        };

        var named = PermitWarningNames.Named(Warning, [("S1", 202602), ("S2", 202602)], names);

        Assert.Contains("Pumps", named.Args["months"], StringComparison.Ordinal);
        Assert.Contains("S2", named.Args["months"], StringComparison.Ordinal);
        Assert.Contains("Насосы", named.Args["months@ru"], StringComparison.Ordinal);
        Assert.Equal("2", named.Args["count"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Another_warning_is_left_alone()
    {
        var other = new PermitBindingIssue("binding.warning.cellNotFromPermit", new Dictionary<string, string>(), "x");

        Assert.Same(other, PermitWarningNames.Named(other, [("S1", 202602)], new Dictionary<string, LocalizedText>()));
    }
}
