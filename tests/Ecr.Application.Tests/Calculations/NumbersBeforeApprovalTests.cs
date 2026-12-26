using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>F130: what the runs after an approval hand on of the run before it.</summary>
[Trait("Requirement", "F130")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
public sealed class NumbersBeforeApprovalTests
{
    private const int First = 11;
    private const int Second = 12;
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);
    private static readonly DateTime T0 = new(2026, 5, 1, 8, 0, 0, 123, DateTimeKind.Utc);

    [Fact]
    public void Every_later_run_hands_on_the_run_before_the_approval()
    {
        var approved = Approvals((First, 1));
        var run = NumbersBeforeApproval.After(Full(0), approved, Margin);
        for (var hour = 2; hour < 5; hour++)
        {
            run = NumbersBeforeApproval.After(Full(hour, run), approved, Margin);
        }

        Assert.Equal(T0, run.Of(First)!.Of(First));
        Assert.Equal(T0, run.Of(First)!.Of(Second));
        Assert.Null(run.Of(Second));
    }

    /// <summary>The second sheet is approved between two later runs: it has the first of them, the other sheet keeps its own.</summary>
    [Fact]
    public void Each_sheet_has_the_run_before_its_own_approval()
    {
        var run = NumbersBeforeApproval.After(Full(0), Approvals((First, 1)), Margin);
        run = NumbersBeforeApproval.After(Full(2, run), Approvals((First, 1), (Second, 3)), Margin);
        run = NumbersBeforeApproval.After(Full(4, run), Approvals((First, 1), (Second, 3)), Margin);

        Assert.Equal(T0, run.Of(First)!.Of(First));
        Assert.Equal(T0.AddHours(2), run.Of(Second)!.Of(Second));
        Assert.Equal(2, run.ToProfile().Count);
    }

    /// <summary>The month is returned to work and approved later: the last run before the new approval counts.</summary>
    [Fact]
    public void A_later_approval_takes_the_later_run_and_a_returned_sheet_goes()
    {
        var run = NumbersBeforeApproval.After(Full(0), Approvals((First, 1)), Margin);

        Assert.Equal(T0.AddHours(2), NumbersBeforeApproval.After(Full(2, run), Approvals((First, 3)), Margin).Of(First)!.Of(First));
        Assert.True(NumbersBeforeApproval.After(Full(2, run), Approvals(), Margin).IsEmpty);
    }

    /// <summary>A run that ended after the approval, or less than the margin before it, may not have written the approved number.</summary>
    [Theory]
    [InlineData(-6, true)]
    [InlineData(-4, false)]
    [InlineData(1, false)]
    [InlineData(null, false)]
    public void A_run_counts_only_if_it_ended_before_the_approval(int? endedMinutes, bool counts)
    {
        var approvedAt = T0.AddHours(1);
        var previous = new SheetMoments.PreviousRun(T0, null, Full: true, endedMinutes is { } m ? approvedAt.AddMinutes(m) : null);

        Assert.Equal(!counts, NumbersBeforeApproval.After(previous, Approvals((First, 1)), Margin).IsEmpty);
    }

    /// <summary>Twenty sheets approved together share one group, so the profile does not grow with their square.</summary>
    [Fact]
    public void Sheets_with_the_same_run_share_it()
    {
        var approved = Approvals([.. Enumerable.Range(1, 20).Select(s => (s, 1))]);
        var run = NumbersBeforeApproval.After(Full(0), approved, Margin);
        run = NumbersBeforeApproval.After(Full(2, run), approved, Margin);

        Assert.Single(run.ToProfile());
        Assert.Equal(T0, run.Of(20)!.Of(20));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("not a profile")]
    [InlineData("""{"numbersBeforeApproval":{}}""")]
    [InlineData("""{"numbersBeforeApproval":[1,{"sheets":[11]},{"sheets":11,"numbers":{}}]}""")]
    public void What_is_not_known_stays_unknown(string? profile)
        => Assert.Null(NumbersBeforeApproval.Read(profile)?.Of(First));

    private static Dictionary<int, DateTime> Approvals(params (int Sheet, int Hour)[] approved)
        => approved.ToDictionary(a => a.Sheet, a => T0.AddHours(a.Hour));

    private static SheetMoments.PreviousRun Full(int hour, NumbersBeforeApproval? handedOn = null)
    {
        var at = T0.AddHours(hour);
        return new(at, handedOn is null ? null : JsonSerializer.Serialize(new { numbersBeforeApproval = handedOn.ToProfile() }), Full: true, at);
    }
}
