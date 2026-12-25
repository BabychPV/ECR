using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Localization;

/// <summary>
/// Lists in the sentence of a refusal: names people know, a limit with the number of the others. New rules: none of these could be red
/// before the change, because the methods and the parameters did not exist.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage2)]
public sealed class RefusalListTextTests
{
    private const string ByUserA = "adc95dc2bdb84fa0bce2d80e0defc581";
    private const string ByUserB = "bdc95dc2bdb84fa0bce2d80e0defc582";

    private static readonly UiStringCatalog Strings = new("en", 1, new Dictionary<string, string>
    {
        ["periods.monthOf"] = "{month} {year}",
        ["periods.quarterOf"] = "Q{quarter} {year}",
        ["periods.customOf"] = "{year}, period {sequence}",
        ["periods.month.2"] = "February",
        ["periods.month.3"] = "March",
        ["registries.rules.parameterInvalid"] = "Rule parameter \"{parameter}\" is missing.",
    });

    [Fact]
    public void A_long_list_is_shortened_and_the_others_are_counted()
    {
        var all = Enumerable.Range(1, MessageNames.MaxListed + 3).Select(i => $"R{i}").ToList();

        Assert.Equal("R1, R2", MessageNames.Listed(["R1", "R2"]));
        Assert.Equal(string.Join(", ", all.Take(MessageNames.MaxListed)) + " … (+3)", MessageNames.Listed(all));
        Assert.Equal("R1 … (+4)", MessageNames.Listed(["R1"], total: 5));
    }

    [Theory]
    [InlineData("Monthly", "February 2026, March 2026 … (+202604)")]
    [InlineData("Quarterly", "Q2 2026, Q3 2026 … (+202604)")]
    [InlineData("Custom", "2026, period 2, 2026, period 3 … (+202604)")]
    [InlineData("Yearly", "2026, 2026 … (+202604)")]
    [InlineData("Other", "202602, 202603 … (+202604)")]
    public void A_list_of_periods_is_named_by_the_kind_of_the_project(string kind, string expected)
    {
        var named = UiStringResolver.WithLocalizedPeriods(Strings, new Dictionary<string, string>
        {
            ["periods"] = "202602, 202603 … (+202604)",
            ["periodKind"] = kind,
        });

        Assert.Equal(expected, named["periods"]);
    }

    /// <summary>202602 is a quarter in one project and a month in another: without the kind it stays a number.</summary>
    [Fact]
    public void Without_the_kind_or_the_name_of_the_month_the_number_stays()
    {
        var noKind = new Dictionary<string, string> { ["periods"] = "202602" };
        var noName = new Dictionary<string, string> { ["periods"] = "202607", ["periodKind"] = "Monthly" };

        Assert.Same(noKind, UiStringResolver.WithLocalizedPeriods(Strings, noKind));
        Assert.Equal("202607", UiStringResolver.WithLocalizedPeriods(Strings, noName)["periods"]);
    }

    /// <summary>Both in the answer to a request and in the stored error of a job.</summary>
    [Fact]
    public void Row_keys_given_as_a_list_reach_the_sentence()
    {
        var details = new Dictionary<string, object?> { ["rowKeys"] = new List<string> { ByUserA, "B12", ByUserB }, ["other"] = new[] { "x" } };

        var parameters = UiStringResolver.Parameters(details);

        Assert.Equal(["rowKeys"], parameters.Keys);
        Assert.Equal("(added by a user), B12 … (+1)", RowKeyText.Humanize(parameters, "en")["rowKeys"]);
        Assert.Equal(parameters["rowKeys"], Assert.Single(MessageNames.ForStorage(details)).Value);
    }

    [Fact]
    public void The_reason_is_filled_with_its_own_parameters()
    {
        var parameters = new Dictionary<string, string>
        {
            ["reasonKey"] = "registries.rules.parameterInvalid", ["reason"] = "raw", ["parameter"] = "field",
        };

        Assert.Equal("Rule parameter \"field\" is missing", UiStringResolver.WithLocalizedReason(Strings, parameters)["reason"]);
    }
}
