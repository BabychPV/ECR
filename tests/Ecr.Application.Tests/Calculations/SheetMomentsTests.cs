using System.Text;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>What a partial run says about the sheets of its month.</summary>
public sealed class SheetMomentsTests
{
    private const int X = 11;
    private const int Y = 12;
    private const int Z = 13;
    private static readonly DateTime T0 = new(2026, 5, 1, 8, 0, 0, 123, DateTimeKind.Utc);
    private static readonly DateTime T1 = T0.AddHours(1);
    private static readonly DateTime T2 = T0.AddHours(2);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Without_a_run_before_it_only_its_own_sheets_are_calculated()
    {
        var first = Follow(null, T0, X);
        var second = Follow(Partial(first, T0), T1, X);

        Assert.Equal(new SheetMoments.Moment(true, T1), second.Of(X));
        Assert.Equal(new SheetMoments.Moment(false, null), second.Of(Y));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void After_a_full_run_the_others_keep_its_moment()
    {
        var run = Follow(new(T0, Full: true, "{}"), T1, X);

        Assert.Equal(new SheetMoments.Moment(true, T1), run.Of(X));
        Assert.Equal(new SheetMoments.Moment(true, T0), run.Of(Y));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Partial_runs_one_after_another_lose_no_sheet()
    {
        var run = Follow(Partial(Follow(Partial(Follow(null, T0, X), T0), T1, Y), T1), T2, Z);

        Assert.Equal(new SheetMoments.Moment(true, T0), run.Of(X));
        Assert.Equal(new SheetMoments.Moment(true, T1), run.Of(Y));
        Assert.Equal(new SheetMoments.Moment(true, T2), run.Of(Z));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("not a profile")]
    [InlineData("""{"sheets":[1]}""")]
    public void After_a_run_that_recorded_nothing_the_others_are_unknown_not_uncalculated(string? profile)
    {
        var run = Follow(Partial(Follow(new(T0, Full: false, profile), T1, X), T1), T2, Y);

        Assert.Equal(new SheetMoments.Moment(true, T1), run.Of(X));
        Assert.Equal(new SheetMoments.Moment(true, null), run.Of(Z));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void A_profile_of_thirty_sheets_stays_small()
    {
        var run = Follow(new(T0, Full: true, null), T1, [.. Enumerable.Range(100_000, 27)]);

        Assert.InRange(Encoding.Unicode.GetByteCount(JsonSerializer.Serialize(run.ToProfile())), 1, 2_400);
    }

    /// <summary>A sheet that got its methodologies after the run is named by none: nothing has calculated it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void A_sheet_the_run_did_not_know_is_not_calculated()
        => Assert.Equal(SheetMoments.Moment.Never, Follow(new(T0, Full: true, null), T1, X).Of(99));

    /// <summary>The changes of the month against the sheets: an approved one is asked by nobody, a sheet never calculated always.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public void The_month_says_whether_a_sheet_may_be_behind(bool calculatedBefore, bool approved, bool behind)
    {
        var run = Follow(calculatedBefore ? new(T0, Full: true, null) : null, T2, X, Z);
        var freshness = new Ecr.Application.Ports.CalculationFreshness(T2, null)
        {
            RunStartedAt = T2, LastInputAt = calculatedBefore ? null : T1, Sheets = run, ApprovedSheets = approved ? [Y] : [],
        };

        Assert.Equal(behind, freshness.MayHaveSheetBehind);
        Assert.Equal(behind, freshness.IsBehind(Y));
        Assert.True((freshness with { ApprovedSheets = [], Sheets = Follow(new(T0, Full: true, null), T2, X), LastInputAt = T1 }).IsBehind(Y));
    }

    /// <summary>Every sheet of the month has methodologies; the run calculates the ones named.</summary>
    private static SheetMoments Follow(SheetMoments.PreviousRun? previous, DateTime at, params int[] sheets)
    {
        var profile = new ModuleProfile();
        profile.RecordSheets(SheetMoments.AfterPartialRun(previous, sheets.Union([X, Y, Z]).ToDictionary(id => id, sheets.Contains), at));
        return SheetMoments.Read(profile.ToJson())!;
    }

    private static SheetMoments.PreviousRun Partial(SheetMoments run, DateTime at)
        => new(at, Full: false, JsonSerializer.Serialize(new { sheets = run.ToProfile() }));
}
