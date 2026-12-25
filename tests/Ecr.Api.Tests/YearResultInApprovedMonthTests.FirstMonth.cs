// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.FirstMonth.cs
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// The number of the year is worked out in the first month. That month is approved, then an input of May is edited: the number stays as
    /// it was, and the list of issues says so, whether the person presses the button or only edits.
    /// </summary>
    /// <param name="place">Where the column of the whole year is.</param>
    /// <param name="press">The person also presses "recalculate".</param>
    [Theory]
    [InlineData(SharedColumn.BesideMonthColumns, false)]
    [InlineData(SharedColumn.BesideMonthColumns, true)]
    [InlineData(SharedColumn.InYearTable, false)]
    [InlineData(SharedColumn.InYearTable, true)]
    [Trait("Requirement", "F21")]
    public async Task An_edit_after_the_first_month_was_approved_names_the_number_of_the_year_that_stays(SharedColumn place, bool press)
    {
        var w = await ArrangeAsync(place);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), approved = true });
        Assert.Empty(await HeldAsync(writer, w));

        await PatchMayAsync(app, writer, w, 30m);
        if (press)
        {
            await RecalculateAsync(app, writer, w);
        }

        var numbers = (January: await ShownAsync(writer, w, 1), May: await ShownAsync(writer, w, 5), MonthResult: await MonthResultAsync(writer, w));
        var held = await HeldAsync(writer, w);
        Assert.True(numbers == (20m, 20m, 90m) && held.Count == 1, $"{numbers}, entries: {string.Join("; ", held)}\n{app.ErrorsText}");
        Assert.Equal("ZRES", Assert.Single(held[0].GetProperty("columns").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal("100000000000", held[0].GetProperty("errorCode").GetString());
    }
}
