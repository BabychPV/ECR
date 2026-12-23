// tests/Ecr.Architecture.Tests/SourceTimeoutTextTests.cs
using System.Text.RegularExpressions;
using Ecr.Adapters.PiAf;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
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
}
