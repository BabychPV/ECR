using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>What a partial run says about the numbers of all sheets of its month, run after run.</summary>
[Trait("Requirement", "fx-old-number-approved-other-reader")]
public sealed class NumbersSinceTests
{
    private const int Approved = 11;
    private const int Open = 12;
    private static readonly DateTime T0 = new(2026, 5, 1, 8, 0, 0, 123, DateTimeKind.Utc);
    private static readonly DateTime T1 = T0.AddHours(1);
    private static readonly DateTime T2 = T0.AddHours(2);
    private static readonly DateTime T3 = T0.AddHours(3);

    /// <summary>The approved sheet keeps the moment of its last run; everything else moves on, although such a month never counts as full.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void A_run_of_the_document_moves_every_sheet_on_but_the_approved_one()
    {
        var first = NumbersSince.AfterDocument(Full(T0), T1, [Approved]);
        var second = NumbersSince.AfterDocument(Partial(first, T1), T2, [Approved]);

        Assert.Equal(T2, second.Of(Open));
        Assert.Equal(T2, second.Whole);
        Assert.Equal(T0, second.Of(Approved));
    }

    /// <summary>The numbers of the year an approved sheet keeps are calculated by every run of the document, and that is handed on by a run of one sheet.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void The_numbers_of_the_year_of_an_approved_sheet_move_on_with_the_document()
    {
        var document = NumbersSince.AfterDocument(Full(T0), T1, [Approved]);
        Assert.Equal((T0, T1), (document.Of(Approved), document.OfYear(Approved)));
        Assert.Equal(T1, document.OfYear(Open));

        var alone = NumbersSince.AfterSheet(Partial(document, T1), T2, Open);
        Assert.Equal((T0, T1), (alone.Of(Approved), alone.OfYear(Approved)));
        Assert.Equal(T2, alone.OfYear(Open));

        var reopened = NumbersSince.AfterSheet(Partial(document, T1), T2, Approved);
        Assert.Equal(T2, reopened.OfYear(Approved));
    }

    /// <summary>What the first run left behind is handed on through the profile by every partial run, and ends with a run of the whole month.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "F406")]
    public void What_the_first_run_left_behind_is_handed_on_until_a_full_run()
    {
        const string Left = """{"at":"2026-05-01T09:00:00.123","held":[7,9]}""";
        var first = NumbersSince.AfterDocument(null, T1, [Approved]).WithFirst(Left);
        Assert.Equal((T1, (DateTime?)null), (first.Of(Open), first.Of(Approved)));

        var document = NumbersSince.AfterDocument(Partial(first, T1), T2, [Approved]);
        var sheet = NumbersSince.AfterSheet(Partial(document, T2), T3, Open);
        Assert.Equal(Left, document.First);
        Assert.Equal(Left, NumbersSince.AfterPart(Partial(sheet, T3)).First);
        Assert.Null(NumbersSince.AfterDocument(Full(T3), T3, [Approved]).First);
    }

    /// <summary>The moved moment is inherited, so the one before it is too: by every partial run, and never later than the inputs of what was carried over.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "F419")]
    public void The_moment_before_a_kept_number_is_handed_on_until_a_full_run()
    {
        var whole = NumbersSince.OfWholeMonthWithKept(T1);
        var profile = JsonSerializer.Serialize(new { numbersSince = whole.ToProfile() });
        var document = NumbersSince.AfterDocument(new(T1, profile, Full: true), T2, [Approved]);
        var sheet = NumbersSince.AfterSheet(Partial(document.WithKept(T0), T2), T3, Open);

        Assert.Equal((T1, false), (document.BeforeKept, document.Kept));
        Assert.Equal(T1, NumbersSince.AfterPart(Partial(sheet, T3)).BeforeKept);
        Assert.Equal(T0, NumbersSince.AfterDocument(new(T1, profile, Full: true, InputsAsOf: T0), T2, []).BeforeKept);
        Assert.Equal(T0, NumbersSince.AfterPart(Partial(sheet, T3) with { InputsAsOf = T0 }).BeforeKept);
        Assert.Equal(T1, NumbersSince.AfterDocument(Full(T1), T2, []).WithKept(T1).BeforeKept);
        Assert.Null(NumbersSince.AfterDocument(Full(T3), T3, [Approved]).BeforeKept);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Runs_of_one_sheet_move_only_that_sheet_on()
    {
        var document = NumbersSince.AfterDocument(Full(T0), T1, [Approved]);
        var twice = NumbersSince.AfterSheet(Partial(NumbersSince.AfterSheet(Partial(document, T1), T2, Open), T2), T3, Open);

        Assert.Equal(T3, twice.Of(Open));
        Assert.Equal(T1, twice.Of(99));
        Assert.Equal(T1, twice.Whole);
        Assert.Equal(T0, twice.Of(Approved));
    }

    /// <summary>The sheet that was approved is open again and calculated alone: the others were calculated with its number of before.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void A_sheet_that_was_left_out_and_is_calculated_alone_takes_the_moment_of_the_whole_back()
    {
        var document = NumbersSince.AfterDocument(Full(T0), T1, [Approved]);
        var alone = NumbersSince.AfterSheet(Partial(document, T1), T2, Approved);

        Assert.Equal(T2, alone.Of(Approved));
        Assert.Equal(T1, alone.Of(Open));
        Assert.Equal(T0, alone.Whole);
        Assert.Equal(T3, NumbersSince.AfterDocument(Partial(alone, T2), T3, []).Whole);
    }

    /// <summary>Nothing is known before the first run, nor after one from before this was recorded: only what a run itself calculated is told.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("not a profile")]
    [InlineData("""{"numbersSince":[1]}""")]
    public void What_is_not_known_stays_unknown(string? profile)
    {
        foreach (var previous in new[] { null, new SheetMoments.PreviousRun(T0, profile) })
        {
            var alone = NumbersSince.AfterSheet(previous, T1, Open);
            Assert.Equal(T1, alone.Of(Open));
            Assert.Null(alone.Of(99));
            Assert.Null(alone.Whole);

            var document = NumbersSince.AfterDocument(previous, T1, [Approved]);
            Assert.Equal(T1, document.Of(Open));
            Assert.Equal(T1, document.Whole);
            Assert.Null(document.Of(Approved));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void A_pass_that_calculates_single_tables_hands_on_what_was_known()
    {
        var alone = NumbersSince.AfterSheet(Partial(NumbersSince.AfterDocument(Full(T0), T1, [Approved]), T1), T2, Open);
        var pass = NumbersSince.AfterPart(Partial(alone, T2));

        Assert.Equal(alone.ToProfile(), pass.ToProfile());
        Assert.Equal(T0, NumbersSince.AfterPart(Full(T0)).Whole);
        Assert.Equal(T0, NumbersSince.AfterPart(Full(T0)).Of(Open));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void The_profile_of_a_run_holds_it_beside_the_other_keys()
    {
        var profile = new ModuleProfile();
        profile.RecordInputsScope(ModuleProfile.SheetInputsScope(Open));
        profile.RecordNumbersSince(NumbersSince.AfterSheet(new(T0, null), T1, Open));

        var json = profile.ToJson();
        Assert.Equal(ModuleProfile.SheetInputsScope(Open), ModuleProfile.ReadInputsScope(json));
        Assert.Equal(T1, NumbersSince.Read(json)!.Of(Open));
        Assert.Null(NumbersSince.Read(new ModuleProfile().ToJson()));
    }

    private static SheetMoments.PreviousRun Full(DateTime at) => new(at, null, Full: true);

    private static SheetMoments.PreviousRun Partial(NumbersSince numbers, DateTime at)
        => new(at, JsonSerializer.Serialize(new { numbersSince = numbers.ToProfile() }));
}
