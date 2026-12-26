using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

public sealed partial class SeedTextUpdateTests
{
    private static readonly (string One, string Whole) EnglishButtons = ("Recalculate", "Recalculate whole document");

    /// <summary>
    /// A submission that is refused because of old or missing numbers, a failed job behind them included, says which month to calculate and which
    /// button does it, by the name the button has on the screen. A year page shows twelve months: "recalculate" alone leaves the person to guess.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("neverCalculated", "{month}", false)]
    [InlineData("neverCalculatedNoRight", "{month}", false)]
    [InlineData("staleMethodologyResults", "{month}", false)]
    [InlineData("staleSourceSheet", "{month}", false)]
    [InlineData("staleSources", "{month}", true)]
    [InlineData("staleSourcesNoRight", "{month}", true)]
    [InlineData("staleSourceMonths", "{months}", true)]
    [InlineData("staleSourceMonthsNoRight", "{months}", true)]
    public void A_refusal_because_of_old_numbers_names_the_month_and_the_button(string refusal, string month, bool wholeDocument)
    {
        var catalog = CatalogRows(SeedSql.Text);
        Assert.Equal(EnglishButtons, (catalog[("workflow.recalculate", "en")], catalog[("workflow.recalculateWholeDocument", "en")]));

        var silent = new List<string>();
        foreach (var lang in CatalogLangs)
        {
            var text = catalog[($"err.ECR-SUB-4221.{refusal}", lang)];
            var button = catalog[(wholeDocument ? "workflow.recalculateWholeDocument" : "workflow.recalculate", lang)];
            if (!text.Contains(month, StringComparison.Ordinal))
            {
                silent.Add($"  {lang}, no month: {text}");
            }

            if (!text.Contains(lang == "en" ? button : $"«{button}»", StringComparison.Ordinal))
            {
                silent.Add($"  {lang}, no button \"{button}\": {text}");
            }
        }

        Assert.True(silent.Count == 0, "The person is not told what to press and where:" + Environment.NewLine + string.Join(Environment.NewLine, silent));
    }
}
