using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F13: a script that goes over the rows of its own approved sheet does not count a row added after the approval.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    [Fact]
    [Trait("Requirement", "F13")]
    public async Task A_sum_of_a_script_counts_a_later_row_only_after_the_first_month_is_returned()
    {
        var w = await ArrangeAsync(SharedColumn.InYearTable, rowMode: TableRowMode.Mixed);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), approved = true });
        Assert.Equal(20m, await ShownAsync(writer, w, 1));

        await AddMayRowAsync(app, writer, w, "ADDED", 7m);
        await RunApprovedTooAsync(app, w, approvedLater: false);
        Assert.Equal(20m, await ShownAsync(writer, w, 1));

        await WorkflowAsync(app, approver, w, "reopen", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), reason = "correction" });
        Assert.Equal(34m, await ShownAsync(writer, w, 1));
    }
}
