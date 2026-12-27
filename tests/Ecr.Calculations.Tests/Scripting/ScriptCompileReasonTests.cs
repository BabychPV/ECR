using System.Text.RegularExpressions;
using Ecr.Application.Integration;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>D12: a script that does not compile says why in words, in the language of the reader, and not only a code and a line.</summary>
public sealed partial class ScriptCompileReasonTests
{
    /// <summary>An unknown name in the third line.</summary>
    private static ScriptStand Unknown()
    {
        var stand = new ScriptStand("rows from T1;\nvar a = row.A;\noutput Y: kg = a * Missing;", NumericMode.Strict);
        stand.AddTable("T1").Column("A");
        stand.Main.Row("R1", ("A", 1m));
        return stand;
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData("en", "The script MS_TEST does not compile. Line 3: Unknown name Missing.")]
    [InlineData("ru", "Скрипт MS_TEST не компилируется. Строка 3: Неизвестное имя Missing.")]
    [InlineData("kz", "MS_TEST скрипті компиляцияланбайды. 3-жол: Белгісіз ат Missing.")]
    public async Task The_reason_is_told_in_the_language_of_the_reader(string language, string expected)
    {
        var refused = await Assert.ThrowsAsync<DomainException>(() => Unknown().RunAsync());

        Assert.Equal("ECR-CALC-0422", refused.ErrorCode);
        var key = Assert.IsType<string>(refused.Details!["messageKey"]);
        var parameters = UiStringResolver.Parameters(refused.Details);
        var catalog = new UiStringCatalog(language, 1, Seeded(language));

        // The answer of a request.
        Assert.Equal(expected, UiStringResolver.Format(catalog.Strings[key], UiStringResolver.WithLocalizedReason(catalog, parameters)));

        // The same refusal in the list of jobs: a recalculation runs there.
        var strings = Substitute.For<IUiStringCatalog>();
        strings.GetScopedAsync(language, UiStringScope.Private, Arg.Any<CancellationToken>()).Returns(catalog);
        Assert.Equal(expected, await JobProgressMessageResolver.ResolveAsync(
            strings,
            language,
            JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(key, parameters.ToDictionary(p => p.Key, p => p.Value))),
            CancellationToken.None));
    }

    /// <summary>The text of the exception goes to the log and to the record of the run: the reason and nothing of the machine.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task The_message_itself_holds_the_reason_and_no_path()
    {
        var refused = await Assert.ThrowsAsync<DomainException>(() => Unknown().RunAsync());

        Assert.Contains("Missing", refused.Message, StringComparison.Ordinal);
        Assert.StartsWith("The script MS_TEST does not compile. Line 3: ", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"[A-Za-z]:\\|/src/|\.cs\b|\bat Ecr\.|\r|\n", refused.Message);
    }

    private static Dictionary<string, string> Seeded(string language)
        => SeedRow().Matches(SeedSql.Text)
            .Where(m => m.Groups["lang"].Value == language)
            .GroupBy(m => m.Groups["key"].Value, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last().Groups["text"].Value.Replace("''", "'", StringComparison.Ordinal), StringComparer.Ordinal);

    [GeneratedRegex(@"\(N'(?<key>(?:script|err)\.[^']+)',\s*N'(?<lang>en|ru|kz)',\s*N'(?<text>(?:[^']|'')*)'\s*(?:,\s*\d+\s*)?\)")]
    private static partial Regex SeedRow();
}
