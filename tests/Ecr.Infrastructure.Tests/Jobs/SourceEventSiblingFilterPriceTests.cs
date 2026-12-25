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
        foreach (var events in new[] { 1, 1_000 })
        {
            var one = Commands(events, 1);
            var five = Commands(events, 5);
            Assert.True(
                one.SequenceEqual(five),
                $"{events} events: {string.Join(", ", one)} commands with one other template, {string.Join(", ", five)} with five.");
        }

        var few = Commands(1, 1);
        var many = Commands(1_000, 1);
        for (var run = 0; run < few.Count; run++)
        {
            Assert.True(many[run] - few[run] < 10, $"Run {run + 1}: {few[run]} commands with one event, {many[run]} with 1,000.");
        }

        List<int> Commands(int events, int siblings)
            => [.. measured.Skip(1).Single(m => m.Events == events && m.Siblings == siblings).Runs.Select(r => r.Commands)];
    }
}
