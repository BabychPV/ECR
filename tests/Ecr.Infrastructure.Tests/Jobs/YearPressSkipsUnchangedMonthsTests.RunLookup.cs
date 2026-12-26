// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.RunLookup.cs
using System.Collections.Concurrent;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The year press looks up the current run of each month to compare the recorded state of the sources. The index of current runs begins
/// with the project (<c>UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)</c>): a question without it reads the runs of
/// every project. The price of the same question of one month is measured in pages by <see cref="RecalculationStartPagesTests"/>.
/// </summary>
/// <remarks>Red before the fix: the statement names the document and the months, not the project.</remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    private static readonly AsyncLocal<ConcurrentQueue<string>?> RunLookups = new();

    [Fact]
    public async Task The_year_press_asks_for_the_recorded_runs_with_their_project()
    {
        var (builder, document, _) = await SeenSourceAsync();
        var asked = new ConcurrentQueue<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            RunLookups.Value?.Enqueue(command.CommandText);
            return RunLookups.Value is not null;
        });

        RunLookups.Value = asked;
        try
        {
            var press = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
            Assert.Equal([202601], press.Steps);
        }
        finally
        {
            RunLookups.Value = null;
        }

        counter.AssertObserved();

        // The look-up of one month reads the profile of the run too; the one of the year reads the state of the sources only.
        var lookups = asked
            .Where(s => s.StartsWith("SELECT", StringComparison.Ordinal)
                        && s.Contains("[CalculationRun]", StringComparison.Ordinal)
                        && s.Contains("[SourceStateJson]", StringComparison.Ordinal)
                        && !s.Contains("[ModulesProfileJson]", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.True(lookups.Count > 0, $"The press sent no look-up of recorded source states among {asked.Count} statements.");
        Assert.All(lookups, s => Assert.Contains("[ProjectId] = ", s, StringComparison.Ordinal));
    }
}
