// tests/Ecr.Application.Tests/Calculations/MonthNumbersHistoryTests.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// perf-chain-only-months-that-read-changes: the list of changed columns a month carries from run to run. Run ids grow; a reader is
/// asked with the id of its own run.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "perf-chain-only-months-that-read-changes")]
public sealed class MonthNumbersHistoryTests
{
    /// <summary>The first run of a month: nothing before it is known.</summary>
    private static MonthNumbersHistory First(long runId) => MonthNumbersHistory.After(null, runId, [], "s", "t");

    private static MonthNumbersHistory Next(MonthNumbersHistory previous, long runId, params int[]? columns)
        => MonthNumbersHistory.After(previous, runId, columns, "s", "t");

    [Fact]
    public void Two_changes_in_a_row_are_both_seen_until_the_reader_has_a_newer_run()
    {
        var history = Next(First(10), 20, 1);
        history = Next(history, 30, 2);

        Assert.Equal([1, 2], history.ChangedAfter(15)!.Order());
        Assert.Equal([2], history.ChangedAfter(25)!);
        Assert.Empty(history.ChangedAfter(35)!);
    }

    [Fact]
    public void An_unchanged_run_adds_nothing_and_loses_nothing()
    {
        var history = Next(First(10), 20, 1);
        var repeated = Next(history, 30);

        Assert.Equal([1], repeated.ChangedAfter(15)!);
        Assert.Empty(repeated.ChangedAfter(25)!);
    }

    [Fact]
    public void What_is_not_known_is_not_nothing()
    {
        // The reader is older than the first run whose changes are recorded.
        Assert.Null(Next(First(10), 20, 1).ChangedAfter(9));

        // No earlier run to compare with.
        Assert.Null(First(20).ChangedAfter(15));

        // The run could not say what it changed; a later certain change does not cover that.
        var unknown = Next(Next(First(10), 20, null), 30, 1);
        Assert.Null(unknown.ChangedAfter(15));
        Assert.Equal([1], unknown.ChangedAfter(25)!);

        // Too many columns to name.
        var wide = Next(First(10), 20, [.. Enumerable.Range(1, MonthNumbersHistory.MaxColumns + 1)]);
        Assert.Null(wide.ChangedAfter(15));
    }

    /// <summary>
    /// The columns are those of the setup the run had: after another version, a moved binding or a changed copy of a sheet "nothing changed"
    /// says nothing about what a later month reads now.
    /// </summary>
    [Theory]
    [InlineData("other", "t")]
    [InlineData("s", "other")]
    [InlineData(null, "t")]
    [InlineData("s", null)]
    public void Another_setup_makes_the_change_unknown(string? setup, string? tables)
    {
        var moved = MonthNumbersHistory.After(First(10), 20, [], setup, tables);

        Assert.Null(moved.ChangedAfter(15));

        // The same again is known again, but "not known" twice is not "the same".
        var again = MonthNumbersHistory.After(moved, 30, [], setup, tables).ChangedAfter(25);
        Assert.Equal(setup is null || tables is null, again is null);
    }

    [Fact]
    public void A_full_list_drops_the_oldest_entry_and_tells_old_readers_unknown()
    {
        var history = Next(First(10), 100, 1);
        for (var i = 1; i <= MonthNumbersHistory.MaxChanges; i++)
        {
            history = Next(history, 100 + i, 1 + i);
        }

        Assert.Equal(MonthNumbersHistory.MaxChanges, history.Changes.Count);
        Assert.Null(history.ChangedAfter(50)); // it would have needed the dropped entry
        Assert.Equal(MonthNumbersHistory.MaxChanges, history.ChangedAfter(100)!.Count); // it had seen the dropped one
    }

    [Fact]
    public void The_profile_keeps_it_and_a_damaged_one_is_no_history()
    {
        var history = Next(Next(First(10), 20, 3, 1), 30, null);
        var json = JsonSerializer.Serialize(new Dictionary<string, object> { [MonthNumbersHistory.ProfileKey] = history.ToProfile() });

        var read = MonthNumbersHistory.Read(json)!;
        Assert.Equal(10, read.CompleteFrom);
        Assert.Equal([1, 3], read.Changes[0].Columns!);
        Assert.Null(read.Changes[1].Columns);
        Assert.Equal(("s", "t"), (read.Setup, read.Tables));

        Assert.Null(MonthNumbersHistory.Read(null));
        Assert.Null(MonthNumbersHistory.Read("[]"));
        Assert.Null(MonthNumbersHistory.Read("{\"modules\":[]}"));
        Assert.Null(MonthNumbersHistory.Read("{\"numbersChanged\":{\"from\":1}}"));
        Assert.Null(MonthNumbersHistory.Read("{\"numbersChanged\":{\"from\":1,\"changes\":[{\"run\":2}]}}"));
        Assert.Null(MonthNumbersHistory.Read("{broken"));
    }
}
