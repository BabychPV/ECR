// tests/Ecr.Application.Tests/Documents/Waiting/WaitingValuePlanTests.cs
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents.Waiting;

/// <summary>fx-held-back-values-in-issues: a value waits from the run that could not write it until a run that has nothing to hold back.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage1)]
[Trait("Requirement", "fx-held-back-values-in-issues")]
public sealed class WaitingValuePlanTests
{
    private const int January = 202601;
    private const long Instance = 7;
    private static readonly DateTime T0 = new(2026, 12, 23, 8, 0, 0, DateTimeKind.Utc);
    private static readonly WaitingBlocker Approved = new(3, null, [January], Shared: true);

    [Fact]
    public void A_value_waits_since_the_run_that_first_brought_it()
    {
        var first = WaitingValuePlan.Of([], Run([Cell("R1", 11, "12.5")]), T0);
        var value = Assert.Single(first.Added);
        Assert.Equal(("12.5", T0, T0), (value.Value, value.Since, value.LastSeenAt));

        // The same value an hour later: nothing to save. A day later: only that it was seen.
        Assert.Equal((0, 0, 0), Count(WaitingValuePlan.Of([value], Run([Cell("R1", 11, "12.5")]), T0.AddHours(1))));
        Assert.Equal((0, 1, 0), Count(WaitingValuePlan.Of([value], Run([Cell("R1", 11, "12.5")]), T0.AddDays(1))));
        Assert.Equal((T0, T0.AddDays(1)), (value.Since, value.LastSeenAt));

        // A newer value replaces it and waits since now.
        Assert.Equal((0, 1, 0), Count(WaitingValuePlan.Of([value], Run([Cell("r1", 11, "13")]), T0.AddDays(2))));
        Assert.Equal(("13", T0.AddDays(2)), (value.Value, value.Since));
    }

    /// <summary>A decision belongs to the value it was made about: seen again it stays, a newer value of the source has none.</summary>
    [Fact]
    public void A_newer_value_ends_the_decision_about_the_older_one()
    {
        var value = Assert.Single(WaitingValuePlan.Of([], Run([Cell("R1", 11, "12.5")]), T0).Added);
        void Set(string property, object to) => typeof(WaitingCellValue).GetProperty(property)!.SetValue(value, to);
        Set(nameof(WaitingCellValue.LeftAt), T0);
        Set(nameof(WaitingCellValue.LeftByUserId), 9);
        Set(nameof(WaitingCellValue.LeftApproved), "3");

        Assert.Equal((0, 1, 0), Count(WaitingValuePlan.Of([value], Run([Cell("R1", 11, "12.5")]), T0.AddDays(1))));
        Assert.Equal(((DateTime?)T0, (int?)9, (string?)"3"), (value.LeftAt, value.LeftByUserId, value.LeftApproved));

        Assert.Equal((0, 1, 0), Count(WaitingValuePlan.Of([value], Run([Cell("R1", 11, "13")]), T0.AddDays(2))));
        Assert.Equal(((DateTime?)null, (int?)null, (string?)null), (value.LeftAt, value.LeftByUserId, value.LeftApproved));
    }

    [Fact]
    public void Only_settled_cells_stop_waiting()
    {
        var stored = WaitingValuePlan.Of([], Run([Cell("R1", 11, "1"), Cell("R2", 11, "2"), Cell("R3", 11, null)]), T0).Added;

        // R1 was written, R2 still waits, R3 was not in this run.
        var plan = WaitingValuePlan.Of(stored, Run([Cell("R2", 11, "2")], alsoSettled: [new("R1", 11)]), T0.AddHours(1));

        Assert.Equal((0, 0, 1), Count(plan));
        Assert.Equal("R1", Assert.Single(plan.Removed).RowKey);
    }

    [Fact]
    public void Another_origin_or_instance_is_not_touched_and_another_mapping_starts_again()
    {
        var collected = WaitingValuePlan.Of([], Run([Cell("R1", 11, "1", map: 5)]), T0).Added;

        Assert.Equal((0, 0, 0), Count(WaitingValuePlan.Of(collected, Run([], [new("R1", 11)], WaitingValueOrigin.Permit), T0)));
        Assert.Equal((0, 0, 0), Count(WaitingValuePlan.Of(collected, Run([], [new("R1", 11)]) with { TableInstanceId = 8 }, T0)));

        var other = WaitingValuePlan.Of(collected, Run([Cell("R1", 11, "1", map: 6)]), T0.AddHours(1));
        Assert.Equal((1, 0, 1), Count(other));
        Assert.Equal((6, T0.AddHours(1)), (other.Added[0].MapId, other.Added[0].Since));
    }

    [Fact]
    public void Nothing_waiting_and_nothing_stored_costs_no_command()
    {
        Assert.True((Run([], [new("R1", 11)]) with { HasStored = false }).IsIdle);
        Assert.False(Run([], [new("R1", 11)]).IsIdle);
        Assert.False((Run([Cell("R1", 11, "1")]) with { HasStored = false }).IsIdle);
    }

    /// <summary>Every outcome has its place here: a new one must say what happens to a value that waits.</summary>
    [Fact]
    public void Each_reason_for_not_writing_keeps_the_value_with_the_new_reason()
    {
        foreach (var reason in Enum.GetValues<WaitingValueReason>().Where(r => r != WaitingValueReason.ApprovedMonth))
        {
            var stored = WaitingValuePlan.Of([], Run([Cell("R1", 11, "1")]), T0).Added;
            var failed = new WaitingCellOutcome(new("R1", 11), WaitingCellResult.NotWritten, reason, "2", SourceEntityId: 2, MapId: 5);

            var plan = WaitingValuePlan.Of(stored, Run([failed]), T0.AddHours(1));

            Assert.Equal((0, 1, 0), Count(plan));
            var kept = plan.Changed[0];
            Assert.Equal(("2", reason, T0.AddHours(1)), (kept.Value, kept.Reason, kept.Since));
            Assert.Equal([January], WaitingBlockers.Parse(kept.BlockersJson).SelectMany(b => b.Periods));

            // Nothing waited there: the journal already tells about such a value, a row does not begin.
            Assert.Equal((0, 0, 0), Count(WaitingValuePlan.Of([], Run([failed]), T0)));
        }
    }

    [Fact]
    public void A_cell_twice_or_without_a_fitting_reason_is_an_error_of_the_caller()
    {
        WaitingCellOutcome[] wrong =
        [
            new(new("R1", 11), WaitingCellResult.Held, WaitingValueReason.ApprovedMonth, "1", []),
            new(new("R1", 11), WaitingCellResult.Held, WaitingValueReason.WriteConflict, "1", [Approved]),
            new(new("R1", 11), WaitingCellResult.Held, Value: "1", Blockers: [Approved]),
            new(new("R1", 11), WaitingCellResult.NotWritten, WaitingValueReason.ApprovedMonth, "1"),
            new(new("R1", 11), WaitingCellResult.NotWritten, Value: "1"),
        ];
        Assert.All(wrong, o => Assert.Throws<ArgumentException>(() => WaitingValuePlan.Of([], Run([o]), T0)));
        Assert.Throws<ArgumentException>(() => WaitingValuePlan.Of([], Run([Cell("R1", 11, "1"), Cell("r1", 11, "2")]), T0));
    }

    [Fact]
    public void The_same_blockers_give_the_same_text_in_any_order()
    {
        var one = WaitingBlockers.Json([new(4, 9, [202603, 202602], true), new(3, null, [January], false), new(4, 9, [202602], true)]);
        var other = WaitingBlockers.Json([new(3, null, [January], false), new(4, 9, [202602, 202603], true)]);

        Assert.Equal(other, one);
        var parsed = WaitingBlockers.Parse(one);
        Assert.Equal([(3, (long?)null, false), (4, 9L, true)], parsed.Select(b => (b.SheetDefId, b.CopyId, b.Shared)));
        Assert.Equal([202602, 202603], parsed[1].Periods);
    }

    /// <summary>The states come from the rules of the writes, so a changed rule changes this too.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_blocks_is_what_the_writes_refuse(bool shared)
    {
        foreach (var status in Enum.GetValues<DocumentStatus>())
        {
            var blocks = shared ? DependentMonthsRule.Blocks(status) : SourceMonthRule.Keeps(status);
            var still = WaitingBlockers.StillBlocking(
                [new(3, null, [January, 202602], shared)], (_, _, period) => period == January ? status : null);

            Assert.Equal(blocks ? [January] : [], still.SelectMany(b => b.Periods));
            Assert.Equal(
                blocks ? WaitingValueState.Waiting : WaitingValueState.BeingWritten,
                WaitingBlockers.StateOf(still, T0, returnedAt: null, T0.AddHours(2)));
        }
    }

    [Fact]
    public void Not_written_two_days_after_the_return_is_said_so()
    {
        Assert.Equal(WaitingValueState.BeingWritten, WaitingBlockers.StateOf([], T0.AddDays(-30), returnedAt: T0, T0.AddDays(2)));
        Assert.Equal(WaitingValueState.Stuck, WaitingBlockers.StateOf([], T0.AddDays(-30), returnedAt: T0, T0.AddDays(2).AddMinutes(1)));
        Assert.Equal(WaitingValueState.Waiting, WaitingBlockers.StateOf([Approved], T0.AddDays(-30), returnedAt: null, T0));
    }

    private static WaitingCellOutcome Cell(string row, int column, string? value, int map = 5)
        => new(new(row, column), WaitingCellResult.Held, WaitingValueReason.ApprovedMonth, value, [Approved], 2, map);

    private static WaitingValueWrite Run(
        IReadOnlyList<WaitingCellOutcome> outcomes, IReadOnlyList<WaitingCellAddress>? alsoSettled = null,
        WaitingValueOrigin origin = WaitingValueOrigin.Collection)
        => new(
            1, 2, Instance, January, origin,
            [.. outcomes, .. (alsoSettled ?? []).Select(c => new WaitingCellOutcome(c, WaitingCellResult.Settled))]);

    private static (int Added, int Changed, int Removed) Count(WaitingValuePlan plan) => (plan.Added.Count, plan.Changed.Count, plan.Removed.Count);
}
