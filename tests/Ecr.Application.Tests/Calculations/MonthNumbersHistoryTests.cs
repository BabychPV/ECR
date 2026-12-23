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
    [Fact]
    public void Two_changes_in_a_row_are_both_seen_until_the_reader_has_a_newer_run()
    {
        var history = MonthNumbersHistory.After(null, previousRunId: 10, runId: 20, [1]);
        history = MonthNumbersHistory.After(history, 20, 30, [2]);

        Assert.Equal([1, 2], history.ChangedAfter(15)!.Order());
        Assert.Equal([2], history.ChangedAfter(25)!);
        Assert.Empty(history.ChangedAfter(35)!);
    }

    [Fact]
    public void An_unchanged_run_adds_nothing_and_loses_nothing()
    {
        var history = MonthNumbersHistory.After(null, 10, 20, [1]);
        var repeated = MonthNumbersHistory.After(history, 20, 30, []);

        Assert.Equal([1], repeated.ChangedAfter(15)!);
        Assert.Empty(repeated.ChangedAfter(25)!);
    }

    [Fact]
    public void What_is_not_known_is_not_nothing()
    {
        // The reader is older than the first run whose changes are recorded.
        Assert.Null(MonthNumbersHistory.After(null, 10, 20, [1]).ChangedAfter(9));

        // No earlier run to compare with.
        Assert.Null(MonthNumbersHistory.After(null, null, 20, []).ChangedAfter(15));

        // The run could not say what it changed; a later certain change does not cover that.
        var unknown = MonthNumbersHistory.After(MonthNumbersHistory.After(null, 10, 20, null), 20, 30, [1]);
        Assert.Null(unknown.ChangedAfter(15));
        Assert.Equal([1], unknown.ChangedAfter(25)!);

        // Too many columns to name.
        var wide = MonthNumbersHistory.After(null, 10, 20, [.. Enumerable.Range(1, MonthNumbersHistory.MaxColumns + 1)]);
        Assert.Null(wide.ChangedAfter(15));
    }

    [Fact]
    public void A_full_list_drops_the_oldest_entry_and_tells_old_readers_unknown()
    {
        var history = MonthNumbersHistory.After(null, 10, 100, [1]);
        for (var i = 1; i <= MonthNumbersHistory.MaxChanges; i++)
        {
            history = MonthNumbersHistory.After(history, 100 + i - 1, 100 + i, [1 + i]);
        }

        Assert.Equal(MonthNumbersHistory.MaxChanges, history.Changes.Count);
        Assert.Null(history.ChangedAfter(50)); // it would have needed the dropped entry
        Assert.Equal(MonthNumbersHistory.MaxChanges, history.ChangedAfter(100)!.Count); // it had seen the dropped one
    }

    [Fact]
    public void The_profile_keeps_it_and_a_damaged_one_is_no_history()
    {
        var history = MonthNumbersHistory.After(MonthNumbersHistory.After(null, 10, 20, [3, 1]), 20, 30, null);
        var json = JsonSerializer.Serialize(new Dictionary<string, object> { [MonthNumbersHistory.ProfileKey] = history.ToProfile() });

        var read = MonthNumbersHistory.Read(json)!;
        Assert.Equal(10, read.CompleteFrom);
        Assert.Equal([1, 3], read.Changes[0].Columns!);
        Assert.Null(read.Changes[1].Columns);

        Assert.Null(MonthNumbersHistory.Read(null));
        Assert.Null(MonthNumbersHistory.Read("[]"));
        Assert.Null(MonthNumbersHistory.Read("{\"modules\":[]}"));
        Assert.Null(MonthNumbersHistory.Read("{\"numbersChanged\":{\"from\":1}}"));
        Assert.Null(MonthNumbersHistory.Read("{\"numbersChanged\":{\"from\":1,\"changes\":[{\"run\":2}]}}"));
        Assert.Null(MonthNumbersHistory.Read("{broken"));
    }
}
