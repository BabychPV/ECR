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

        Assert.Equal((true, T1), second.Of(X));
        Assert.Equal((false, null), second.Of(Y));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void After_a_full_run_the_others_keep_its_moment()
    {
        var run = Follow(new(T0, Full: true, "{}"), T1, X);

        Assert.Equal((true, T1), run.Of(X));
        Assert.Equal((true, T0), run.Of(Y));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Partial_runs_one_after_another_lose_no_sheet()
    {
        var run = Follow(Partial(Follow(Partial(Follow(null, T0, X), T0), T1, Y), T1), T2, Z);

        Assert.Equal((true, T0), run.Of(X));
        Assert.Equal((true, T1), run.Of(Y));
        Assert.Equal((true, T2), run.Of(Z));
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

        Assert.Equal((true, T1), run.Of(X));
        Assert.Equal((true, null), run.Of(Z));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void A_profile_of_thirty_sheets_stays_small()
    {
        var run = Follow(new(T0, Full: true, null), T1, [.. Enumerable.Range(100_000, 30)]);

        Assert.InRange(Encoding.Unicode.GetByteCount(JsonSerializer.Serialize(run.ToProfile())), 1, 2_400);
    }

    private static SheetMoments Follow(SheetMoments.PreviousRun? previous, DateTime at, params int[] sheets)
    {
        var profile = new ModuleProfile();
        profile.RecordSheets(SheetMoments.AfterPartialRun(previous, sheets, at));
        return SheetMoments.Read(profile.ToJson())!;
    }

    private static SheetMoments.PreviousRun Partial(SheetMoments run, DateTime at)
        => new(at, Full: false, JsonSerializer.Serialize(new { sheets = run.ToProfile() }));
}
