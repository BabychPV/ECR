// tests/Ecr.Application.Tests/Documents/Waiting/WaitingValueStepsTests.cs
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents.Waiting;

/// <summary>fx-held-back-values-in-issues: transactions of the waiting cells, the nightly check, and what a reader is told.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage1)]
[Trait("Requirement", "fx-held-back-values-in-issues")]
public sealed class WaitingValueStepsTests
{
    private const int January = 202601;
    private const int March = 202603;
    private const int Own = 5;
    private const int Reader = 3;
    private const int Shared = 11;
    private const int OfMonth = 12;
    private static readonly DateTime T0 = new(2026, 12, 23, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Every_blocker_is_locked_with_the_own_sheet_in_the_order_of_all_writers()
    {
        var step = Assert.Single(WaitingHoldStep.Of(Own, null, Write(
            Held("R1", new WaitingBlocker(Reader, 9, [March], true), new WaitingBlocker(Reader, null, [March, January], true)),
            Held("R2", new WaitingBlocker(Own, null, [January, March], true)))));

        Assert.Equal(
            [(Reader, (long?)null, January), (Reader, null, March), (Reader, 9L, March), (Own, null, January), (Own, null, March)],
            step.Locks.Select(l => (l.SheetDefId, l.CopyId, l.Period)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(1_000, 1)]
    [InlineData(2_001, 3)]
    public void Cells_are_saved_a_thousand_at_a_time(int cells, int steps)
    {
        var write = Write([.. Enumerable.Range(1, cells).Select(i => Held($"R{i}", new WaitingBlocker(Reader, null, [March], true)))]);

        var result = WaitingHoldStep.Of(Own, null, write);

        Assert.Equal(steps, result.Count);
        Assert.Equal(cells, result.Sum(s => s.Cells.Count));
    }

    [Fact]
    public void A_settled_cell_needs_no_transaction_of_its_own_and_a_failed_one_only_if_something_was_stored()
    {
        var write = Write(
            new WaitingCellOutcome(new("R1", Shared), WaitingCellResult.Settled),
            new WaitingCellOutcome(new("R2", Shared), WaitingCellResult.NotWritten, WaitingValueReason.WriteConflict, "1"));

        Assert.Empty(WaitingHoldStep.Of(Own, null, write with { HasStored = false }));
        Assert.Equal("R2", Assert.Single(Assert.Single(WaitingHoldStep.Of(Own, null, write)).Cells).Cell.RowKey);
    }

    /// <summary>The other sheet is returned between the plan and the locks: the whole step is planned again.</summary>
    [Fact]
    public void One_cell_that_nothing_blocks_any_more_stops_the_step()
    {
        var step = WaitingHoldStep.Of(Own, null, Write(
            Held("R1", new WaitingBlocker(Reader, null, [March], true)), Held("R2", new WaitingBlocker(Own, null, [January], true))))[0];

        Assert.True(step.StillHolds((_, _, _) => DocumentStatus.Approved));
        Assert.False(step.StillHolds((sheet, _, _) => sheet == Reader ? DocumentStatus.Draft : DocumentStatus.Approved));
        Assert.False(step.StillHolds((sheet, _, _) => sheet == Own ? null : DocumentStatus.Approved));
    }

    [Fact]
    public void Nightly_check_queues_what_nothing_blocks_or_nobody_has_seen()
    {
        var value = Value(Shared, new WaitingBlocker(Reader, null, [March], true));
        IReadOnlyList<WaitingBlocker> blocking = [new(Reader, null, [March], true)];

        Assert.Equal(WaitingSweepAction.Keep, WaitingSweep.Of(value, exists: true, blocking, T0.AddDays(2)));
        Assert.Equal(WaitingSweepAction.Queue, WaitingSweep.Of(value, exists: true, blocking, T0.AddDays(2).AddMinutes(1)));
        Assert.Equal(WaitingSweepAction.Queue, WaitingSweep.Of(value, exists: true, [], T0));
        Assert.Equal(WaitingSweepAction.Delete, WaitingSweep.Of(value, exists: false, blocking, T0));
    }

    [Fact]
    public void A_move_to_another_version_translates_the_sheets_and_drops_those_that_are_gone()
    {
        var json = WaitingBlockers.Json([new(Reader, 9, [March], true), new(Own, null, [January], true), new(7, null, [January], true)]);

        var moved = WaitingBlockers.Parse(WaitingBlockers.Translate(json, new Dictionary<int, int> { [Reader] = 30, [Own] = Own }));

        Assert.Equal([(Own, (long?)null), (30, 9L)], moved.Select(b => (b.SheetDefId, b.CopyId)));
        Assert.Equal("[]", WaitingBlockers.Translate(json, new Dictionary<int, int>()));
    }

    /// <summary>A role that sees only March: a value without a month is hers too, a value of January is not.</summary>
    [Fact]
    public void A_value_without_a_month_is_seen_in_any_month_and_a_value_of_a_month_in_its_own()
    {
        var shared = Value(Shared, new WaitingBlocker(Reader, null, [March], true));
        var ofJanuary = Value(OfMonth, new WaitingBlocker(Own, null, [January], false));

        var issues = Issues([shared, ofJanuary], canSeeCell: (_, _, month) => month == March);

        var issue = Assert.Single(issues);
        Assert.Equal(WaitingValueState.Waiting, issue.State);
        Assert.Equal([new WaitingBlockingPeriod(Reader, null, March)], issue.Blocking);
        Assert.Same(shared, Assert.Single(issue.Values));
        Assert.Empty(Issues([shared, ofJanuary], canSeeCell: (_, _, _) => false));
    }

    [Fact]
    public void A_sheet_the_reader_may_not_see_is_told_without_its_name_and_the_value_is_not_lost()
    {
        var value = Value(Shared, new WaitingBlocker(Reader, 9, [March], true), new WaitingBlocker(Own, null, [January, March], true));

        var issues = Issues([value], canSeeSheet: (sheet, _) => sheet == Own);

        // One line for the value: the months she may reopen, and that there is something more.
        var issue = Assert.Single(issues);
        Assert.Equal([new WaitingBlockingPeriod(Own, null, January), new WaitingBlockingPeriod(Own, null, March)], issue.Blocking);
        Assert.True(issue.OtherSheet);
        Assert.Equal(3, issue.Held.Count);
        Assert.Same(value, Assert.Single(issue.Values));
    }

    /// <summary>Two months hold a value back: one line names both, and after the return of one of them the other.</summary>
    [Fact]
    public void Values_with_the_same_blockers_are_one_issue_and_it_shrinks_with_every_return()
    {
        WaitingBlocker[] both = [new(Reader, null, [January, March], true)];
        var issue = Assert.Single(Issues([Value(Shared, both), Value(Shared + 5, both)]));
        Assert.Equal([January, March], issue.Blocking.Select(b => b.PeriodKey));
        Assert.Equal(2, issue.Values.Count);
        Assert.False(issue.OtherSheet);

        var after = Assert.Single(WaitingValueIssue.Of(
            [Value(Shared, both)],
            (_, _, period) => new WaitingSheetState(period == January ? DocumentStatus.Draft : DocumentStatus.Approved, null, T0),
            Sight(), T0));
        Assert.Equal([March], after.Blocking.Select(b => b.PeriodKey));
    }

    /// <summary>The answer holds while the approved value is the one it was given about; a later approval of the same values asks nothing.</summary>
    [Fact]
    public void A_left_value_comes_back_with_another_approved_value_and_not_with_another_approval()
    {
        var value = Value(OfMonth, new WaitingBlocker(Own, null, [January], false));
        typeof(WaitingCellValue).GetProperty(nameof(WaitingCellValue.LeftAt))!.SetValue(value, T0);
        typeof(WaitingCellValue).GetProperty(nameof(WaitingCellValue.LeftApproved))!.SetValue(value, "3");

        Assert.True(Assert.Single(Issues([value], approved: "3", approvedAt: T0.AddDays(9))).Left);
        Assert.False(Assert.Single(Issues([value], approved: "5")).Left);
        Assert.False(Assert.Single(Issues([value], approved: null)).Left);
    }

    /// <summary>Values of a hidden column are counted beside those of the same months and the same answer, and a period out of sight says nothing.</summary>
    [Fact]
    public void Hidden_values_are_only_counted_with_the_issue_they_belong_to()
    {
        var blocker = new WaitingBlocker(Own, null, [January], false);
        WaitingCellValue[] values = [Value(OfMonth, blocker), Value(OfMonth + 5, blocker), Value(OfMonth + 6, new WaitingBlocker(Own, null, [March], false))];
        WaitingValueIssue Of(bool period) => Assert.Single(WaitingValueIssue.Of(
            values, (_, _, _) => new WaitingSheetState(DocumentStatus.Approved, null, null),
            Sight((_, column, _) => column == OfMonth) with { CanSeePeriod = _ => period }, T0));

        Assert.Equal((1, 1), (Of(true).Values.Count, Of(true).Hidden));
        Assert.Equal((1, 0), (Of(false).Values.Count, Of(false).Hidden));
    }

    [Fact]
    public void After_the_return_the_value_is_being_written_and_later_it_is_said_that_it_was_not()
    {
        var value = Value(Shared, new WaitingBlocker(Reader, null, [March], true));

        WaitingValueState State(DateTime now) => Assert.Single(Issues([value], status: DocumentStatus.Draft, returnedAt: T0, now: now)).State;

        Assert.Equal(WaitingValueState.BeingWritten, State(T0.AddHours(3)));
        Assert.Equal(WaitingValueState.Stuck, State(T0.AddDays(3)));
    }

    [Fact]
    public void The_stamp_is_another_when_the_source_has_another_value_or_the_cells_are_others()
    {
        var blocker = new WaitingBlocker(Own, null, [January], false);
        string Of(string? number, int column = OfMonth, string? approved = "3", DateTime? at = null)
        {
            var value = new WaitingCellValue(January, 7, "R1", column, WaitingValueOrigin.Event, 1, 2, 2, 5);
            Assert.True(value.Observe(number, WaitingValueReason.ApprovedMonth, WaitingBlockers.Json([blocker]), T0));
            return Assert.Single(Issues([value], approved: approved, approvedAt: at)).Stamp;
        }

        Assert.Equal(Of("1"), Of("1"));
        Assert.Equal(
            6,
            new[] { Of("1"), Of("1.0"), Of(null), Of("1", OfMonth + 1), Of("1", approved: "4"), Of("1", at: T0) }.Distinct().Count());

        // Which half is another says what has changed.
        Assert.Equal(Of("1").Split('.')[0], Of("1", at: T0).Split('.')[0]);
        Assert.Equal(Of("1").Split('.')[1], Of("2").Split('.')[1]);
    }

    private static IReadOnlyList<WaitingValueIssue> Issues(
        IReadOnlyList<WaitingCellValue> values, DocumentStatus status = DocumentStatus.Approved, DateTime? returnedAt = null,
        Func<int, int, int, bool>? canSeeCell = null, Func<int, int, bool>? canSeeSheet = null, DateTime? now = null,
        DateTime? approvedAt = null, string? approved = null)
        => WaitingValueIssue.Of(
            values, (_, _, _) => new WaitingSheetState(status, approvedAt, returnedAt), Sight(canSeeCell, canSeeSheet, approved), now ?? T0);

    private static WaitingValueSight Sight(
        Func<int, int, int, bool>? canSeeCell = null, Func<int, int, bool>? canSeeSheet = null, string? approved = null)
        => new(
            canSeeCell ?? ((_, _, _) => true), canSeeSheet ?? ((_, _) => true), value => value.ColumnDefId != OfMonth, _ => [January, March],
            _ => approved, _ => true);

    private static WaitingCellOutcome Held(string row, params WaitingBlocker[] blockers)
        => new(new(row, Shared), WaitingCellResult.Held, WaitingValueReason.ApprovedMonth, "1", blockers, 2, 5);

    private static WaitingValueWrite Write(params WaitingCellOutcome[] outcomes)
        => new(1, 2, 7, January, WaitingValueOrigin.Collection, outcomes);

    private static WaitingCellValue Value(int column, params WaitingBlocker[] blockers)
    {
        var value = new WaitingCellValue(January, 7, "R1", column, WaitingValueOrigin.Collection, 1, 2, 2, 5);
        Assert.True(value.Observe("1", WaitingValueReason.ApprovedMonth, WaitingBlockers.Json(blockers), T0));
        return value;
    }
}
