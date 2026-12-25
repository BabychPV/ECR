using Xunit;

namespace Ecr.Api.Tests;

/// <summary>The month that holds the result of the year is the first one, where the result is kept.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>The number stays as with any other approved month, and the list of issues names its column as well.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task A_held_result_is_named_whichever_month_holds_it(int approvedMonth)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(
            app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(approvedMonth), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(approvedMonth), approved = true });

        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        Assert.Equal(20m, await ShownAsync(writer, w, 1));
        var held = Assert.Single(await HeldAsync(writer, w));
        Assert.Equal("ZRES", Assert.Single(held.GetProperty("columns").EnumerateArray()).GetProperty("code").GetString());
    }
}
