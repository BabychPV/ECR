// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventHandOverPriceTests.cs
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>N-3: what it costs that the link of an event stays until the other template has one of its own.</summary>
[Collection("SqlServer")]
public sealed class SourceEventHandOverPriceTests(SqlServerFixture sql, ITestOutputHelper output)
{
    /// <summary>One and 1,000 events change their type, alone or with their month: the commands are for the run, not for each event.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-N-3")]
    public async Task Handing_events_over_does_not_cost_commands_for_each_event(bool otherMonth)
    {
        var tests = new SourceEventSyncJobTests(sql);
        var one = await tests.HandOverPriceAsync(1, otherMonth);
        var many = await tests.HandOverPriceAsync(1_000, otherMonth);
        var numbers =
            $"Commands (old template, other template, old template again), month changes: {otherMonth}. 1 event: {string.Join(" + ", one.Commands)}, "
            + $"rows {one.Rows}. 1,000 events: {string.Join(" + ", many.Commands)}, rows {many.Rows}.";
        output.WriteLine(numbers);

        Assert.True(many.Commands.Sum() - one.Commands.Sum() < 200, numbers);
    }
}
