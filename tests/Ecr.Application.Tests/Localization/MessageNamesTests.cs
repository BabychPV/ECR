using Ecr.Application.Localization;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Localization;

/// <summary>fx-names-in-refusals: a sentence names a sheet, a table or a column as the reader knows it.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait("Requirement", "fx-names-in-refusals")]
public sealed class MessageNamesTests
{
    private static readonly LocalizedText Pumps = Name("Pumps", "Насосы");

    /// <summary>The code stays in the answer, the name goes into the sentence in the language of the person.</summary>
    [Theory]
    [InlineData("en", "Pumps")]
    [InlineData("ru", "Насосы")]
    [InlineData("kz", "Pumps")]
    [InlineData(null, "Pumps")]
    public void The_name_replaces_the_code_in_the_sentence_only(string? language, string expected)
    {
        var details = MessageNames.InLanguage(
            new Dictionary<string, object?> { ["sheetDefId"] = "1234", [MessageNames.SheetName] = Pumps, ["count"] = 3 }, language)!;

        Assert.Equal("1234", details["sheetDefId"]);
        Assert.Equal(expected, details[MessageNames.SheetName]);
        Assert.Equal(expected, MessageNames.ForSentence(UiStringResolver.Parameters(details))["sheetDefId"]);
    }

    [Fact]
    public void Without_a_name_the_code_is_shown()
    {
        var details = MessageNames.InLanguage(
            new Dictionary<string, object?> { ["columnCode"] = "C1", [MessageNames.ColumnName] = new LocalizedText() }, "en")!;

        Assert.False(details.ContainsKey(MessageNames.ColumnName));
        Assert.Equal("C1", MessageNames.ForSentence(UiStringResolver.Parameters(details))["columnCode"]);
    }

    [Fact]
    public void The_name_of_the_target_column_stands_in_the_sentence_instead_of_its_code()
        => Assert.Equal(
            "Volume (VOL)",
            MessageNames.ForSentence(new Dictionary<string, string> { ["targetColumn"] = "VOL", ["targetColumnName"] = "Volume (VOL)" })["targetColumn"]);

    /// <summary>The reason of a job is stored once and read by people with different languages.</summary>
    [Theory]
    [InlineData("en", "Pumps")]
    [InlineData("ru", "Насосы")]
    [InlineData("kz", "Pumps")]
    public void A_stored_message_is_read_in_the_language_of_the_reader(string language, string expected)
    {
        var stored = MessageNames.ForStorage(
            new Dictionary<string, object?> { ["sheetDefId"] = "1234", [MessageNames.SheetName] = Pumps, ["rows"] = 3 });

        var read = MessageNames.FromStorage(stored, language);

        Assert.Equal(["sheetDefId", "sheetName"], read.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(expected, MessageNames.ForSentence(read)["sheetDefId"]);
    }

    [Fact]
    public void A_list_of_months_names_each_sheet_in_each_language_and_falls_back_to_the_code()
    {
        var text = DependentMonthsRule.Describe(
            [("S1", 202603), ("S1", 202601), ("S2", 202603)],
            new Dictionary<string, LocalizedText> { ["S1"] = Pumps });

        Assert.Equal("Pumps: 01.2026, 03.2026; S2: 03.2026", text.Get("en"));
        Assert.Equal("S2: 03.2026; Насосы: 01.2026, 03.2026", text.Get("ru"));
    }

    private static LocalizedText Name(string en, string ru) => new(new Dictionary<string, string> { ["en"] = en, ["ru"] = ru });
}
