using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Localization;

/// <summary>UI-тест 20.11: ключ періоду <c>202601</c> у тексті відмови — назва місяця мовою читача.</summary>
public sealed class PeriodParameterLocalizationTests
{
    private static UiStringCatalog Catalog(string lang, string pattern, string month1)
        => new(lang, 1, new Dictionary<string, string> { ["periods.monthOf"] = pattern, ["periods.month.1"] = month1 });

    private static Dictionary<string, string> Params(string value)
        => new() { ["sourcePeriodKey"] = value, ["other"] = "202601" };

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [InlineData("en", "{month} {year}", "January", "January 2026")]
    [InlineData("ru", "{month} {year}", "Январь", "Январь 2026")]
    [InlineData("kz", "{month} {year}", "Қаңтар", "Қаңтар 2026")]
    public void Ключ_місяця_джерела_стає_назвою_місяця(string lang, string pattern, string month, string expected)
    {
        var result = UiStringResolver.WithLocalizedPeriods(Catalog(lang, pattern, month), Params("202601"));

        Assert.Equal(expected, result["sourcePeriodKey"]);
        Assert.Equal("202601", result["other"]); // чужі підстановки не чіпає
    }

    /// <summary>The number of a period is a month, a quarter or a year: the kind of the project says which.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Finding", "J17")]
    [InlineData("Monthly", "202601", "January 2026")]
    [InlineData("Quarterly", "202601", "Q1 2026")]
    [InlineData("Yearly", "202601", "2026")]
    [InlineData("Custom", "202613", "Period 13 of 2026")]
    [InlineData("Quarterly", "202605", "202605")] // no fifth quarter
    public void The_key_of_a_source_period_is_named_by_the_kind_of_its_project(string kind, string raw, string expected)
    {
        var catalog = new UiStringCatalog("en", 1, new Dictionary<string, string>
        {
            ["periods.monthOf"] = "{month} {year}",
            ["periods.month.1"] = "January",
            ["periods.quarterOf"] = "Q{quarter} {year}",
            ["periods.customOf"] = "Period {sequence} of {year}",
        });

        var result = UiStringResolver.WithLocalizedPeriods(
            catalog, new Dictionary<string, string> { ["sourcePeriodKey"] = raw, ["periodKind"] = kind });

        Assert.Equal(expected, result["sourcePeriodKey"]);
    }

    /// <summary>G01-E5: a period of a project needs its kind: 202601 is a month of one project and a quarter of another.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [InlineData("Monthly", "January 2026")]
    [InlineData("Quarterly", "Q1 2026")]
    [InlineData("Yearly", "2026")]
    [InlineData(null, "202601")]
    public void A_period_is_named_by_the_kind_of_its_project(string? kind, string expected)
    {
        var catalog = new UiStringCatalog("en", 1, new Dictionary<string, string>
        {
            ["periods.monthOf"] = "{month} {year}", ["periods.month.1"] = "January", ["periods.quarterOf"] = "Q{quarter} {year}",
        });
        var parameters = new Dictionary<string, string> { ["periodKey"] = "202601" };
        if (kind is not null)
        {
            parameters["periodKind"] = kind;
        }

        Assert.Equal(expected, UiStringResolver.WithLocalizedPeriods(catalog, parameters)["periodKey"]);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [InlineData("202613")] // місяця 13 немає
    [InlineData("202600")]
    [InlineData("abc")]
    [InlineData("")]
    public void Не_місяць_лишається_як_є(string raw)
    {
        var result = UiStringResolver.WithLocalizedPeriods(Catalog("en", "{month} {year}", "January"), Params(raw));

        Assert.Equal(raw, result["sourcePeriodKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Немає_ключів_місяця_в_каталозі_лишається_сирий_ключ()
    {
        var result = UiStringResolver.WithLocalizedPeriods(
            new UiStringCatalog("en", 1, new Dictionary<string, string>()), Params("202601"));

        Assert.Equal("202601", result["sourcePeriodKey"]);
    }

    /// <summary>F314: every name under which a refusal puts a period into its text, one key or a list of them.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Finding", "F314")]
    [InlineData("month", "Monthly", "202601", "January 2026")]
    [InlineData("month", "Quarterly", "202601", "Q1 2026")]
    [InlineData("month", "Yearly", "202601", "2026")]
    [InlineData("months", "Quarterly", "202601, 202602 (+3)", "Q1 2026, Q2 2026 (+3)")]
    [InlineData("period", "Quarterly", "202602", "Q2 2026")]
    [InlineData("periods", "Yearly", "202601", "2026")]
    public void Each_parameter_of_a_period_is_named_by_the_kind(string name, string kind, string raw, string expected)
    {
        var catalog = new UiStringCatalog("en", 1, new Dictionary<string, string>
        {
            ["periods.monthOf"] = "{month} {year}", ["periods.month.1"] = "January", ["periods.quarterOf"] = "Q{quarter} {year}",
        });

        var named = UiStringResolver.WithLocalizedPeriods(
            catalog, new Dictionary<string, string> { [name] = raw, ["periodKind"] = kind, ["count"] = "202601" });

        Assert.Equal(expected, named[name]);
        Assert.Equal("202601", named["count"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Finding", "F314")]
    public void A_bare_key_is_found_under_each_name_and_a_named_period_is_not_one()
    {
        Assert.Equal("202602", UiStringResolver.PeriodKeyIn(new Dictionary<string, string> { ["months"] = "202602, 202603" }));
        Assert.Null(UiStringResolver.PeriodKeyIn(new Dictionary<string, string> { ["month"] = "2", ["period"] = "Q2 2026", ["count"] = "202602" }));
    }
}
