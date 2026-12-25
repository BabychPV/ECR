// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSiblingFilterPriceTests.cs
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F105: what it costs to ask the mappings of the other templates whether they take an event.</summary>
[Collection("SqlServer")]
public sealed class SourceEventSiblingFilterPriceTests(SqlServerFixture sql, ITestOutputHelper output)
{
    /// <summary>
    /// 1 and 1,000 events, 1 and 5 other templates with a filter: the commands of a run depend neither on the events nor on the templates.
    /// Three runs each: nothing changed; the events moved to templates that reject them; the same once more.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Commands_of_a_sync_do_not_depend_on_events_or_templates()
    {
        var tests = new SourceEventSyncJobTests(sql);
        var measured = new List<(int Events, int Siblings, List<(int Commands, long Pages)> Runs)>();
        foreach (var (events, siblings) in new[] { (1, 1), (1, 1), (1, 5), (1_000, 1), (1_000, 5) })
        {
            var (runs, notes) = await tests.SiblingFilterPriceAsync(events, siblings);
            measured.Add((events, siblings, runs));
            output.WriteLine(
                $"{events} events, {siblings} other templates: "
                + string.Join("; ", runs.Select(r => $"{r.Commands} commands, {r.Pages} pages")) + $"; notes {notes}");
        }

        // The first one only warms the caches of the process.
        var least = measured[1].Runs.Select(r => r.Commands).ToList();
        foreach (var (events, siblings, runs) in measured.Skip(2))
        {
            for (var run = 0; run < runs.Count; run++)
            {
                Assert.True(
                    runs[run].Commands - least[run] < 50,
                    $"Run {run + 1}, {events} events, {siblings} other templates: {runs[run].Commands} commands; with one and one: {least[run]}.");
            }
        }
    }
}
