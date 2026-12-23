// tests/Ecr.Architecture.Tests/SourceTimeoutTextTests.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Adapters.PiAf;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Integration;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// fx-source-timeout-text-next-step: the message of a synchronisation that ran out of time names the setting to change, by the name
/// the code reads, or says that a restart frees the source.
/// </summary>
public sealed class SourceTimeoutTextTests
{
    private const string Limit = "limit";
    private const string Budget = "budget";
    private const string Restart = "restart";

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "fx-source-timeout-text-next-step")]
    [InlineData("extcalc.syncTimeout.resume", Limit)]
    [InlineData("extcalc.syncTimeout.restart", Limit)]
    [InlineData("extcalc.syncTimeout.whole", Limit)]
    [InlineData("extcalc.syncBudget.resume", Budget)]
    [InlineData("extcalc.syncBudget.restart", Budget)]
    [InlineData("extcalc.syncAbandoned.resume", Restart)]
    [InlineData("extcalc.syncAbandoned.restart", Restart)]
    public void The_text_says_what_to_do_when_it_repeats(string key, string step)
    {
        foreach (var (lang, ask, restart) in new[]
                 {
                     ("en", "ask the administrator", "restart the"),
                     ("ru", "попросите администратора", "перезапустить службу"),
                     ("kz", "әкімшіден", "қайта іске қосуды"),
                 })
        {
            var texts = Regex.Matches(SeedSql.Text, $@"\(N'{Regex.Escape(key)}', N'{lang}', N'((?:[^']|'')*)'[,)]")
                .Select(m => m.Groups[1].Value)
                .Where(t => t.Contains("{code}", StringComparison.Ordinal))
                .ToList();
            var text = Assert.Single(texts);

            Assert.Contains(ask, text, StringComparison.Ordinal);
            Assert.Contains(restart, text, StringComparison.Ordinal);

            // The two time limits work together, the lower one wins: raising one alone would change nothing for a PI source.
            string[] settings = step switch
            {
                Limit => [CalcSubjectSyncOptions.ChunkTimeoutSecondsKey, PiSqlClientOptions.EventQueryTimeoutSecondsKey],
                Budget => [CalcSubjectSyncOptions.ReadBudgetMinutesKey],
                _ => [],
            };
            Assert.All(settings, s => Assert.Contains(s, text, StringComparison.Ordinal));
            Assert.Equal(settings.Length, Regex.Count(text, "PiSqlClient:"));
        }
    }

    /// <summary>
    /// Catalogue, probe and preview share one setting. Its ceiling is named too: past it the advice to raise the setting would be empty.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "fx-source-timeout-text-next-step")]
    [InlineData("err.ECR-INT-0503.catalogTimeout")]
    [InlineData("err.ECR-INT-0503.probeTimeout")]
    [InlineData(CalcSubjectStreamService.PreviewTimeoutKey)]
    public void The_text_of_a_read_on_screen_names_the_setting_and_its_ceiling(string key)
    {
        foreach (var (lang, words) in new[]
                 {
                     ("en", new[] { "ask the administrator", "restart the service", "({0} at most)" }),
                     ("ru", new[] { "попросите администратора", "перезапустить службу", "не больше {0}" }),
                     ("kz", new[] { "әкімшіден", "қайта іске қосуды", "(ең көбі {0})" }),
                 })
        {
            var text = Current(key, lang);

            Assert.All(words, w => Assert.Contains(
                w.Replace("{0}", SourceCatalogPolicy.MaxTimeoutSeconds.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),
                text,
                StringComparison.Ordinal));
            Assert.Contains(SourceCatalogPolicy.TimeoutSecondsKey, text, StringComparison.Ordinal);
            Assert.Contains("{timeoutSeconds}", text, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The wait of a PI Web API attempt is not a setting: the text says so, with the number the client uses, and names what can be changed.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "fx-source-timeout-text-next-step")]
    public void The_text_of_PI_Web_API_names_its_fixed_wait_and_the_setting_that_helps()
    {
        foreach (var (lang, words) in new[]
                 {
                     ("en", new[] { "waits {0} s", "no setting", "ask the administrator", "restart the service" }),
                     ("ru", new[] { "ждёт {0} с", "настройкой это не меняется", "попросите администратора", "перезапустить службу" }),
                     ("kz", new[] { "{0} с күтеді", "баптаумен өзгертуге болмайды", "әкімшіден", "қайта іске қоса" }),
                 })
        {
            var text = Current("err.ECR-INT-0503.piWebApiTimeout", lang);

            Assert.All(words, w => Assert.Contains(
                w.Replace("{0}", PiWebApiDataSource.RequestTimeoutSeconds.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),
                text,
                StringComparison.Ordinal));
            Assert.Contains(CollectionRunnerOptions.ChunkDaysKey, text, StringComparison.Ordinal);
        }
    }

    /// <summary>The value of the catalogue: a row of the changed texts has the old value on the next line and does not match.</summary>
    private static string Current(string key, string lang)
        => Assert.Single(Regex.Matches(SeedSql.Text, $@"\(N'{Regex.Escape(key)}', +N'{lang}', N'((?:[^']|'')*)'[,)]")
            .Select(m => m.Groups[1].Value));
}
