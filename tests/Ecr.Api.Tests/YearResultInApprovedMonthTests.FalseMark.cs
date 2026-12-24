using Ecr.Application.Calculations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Whether main marks a submitted month although its shown number of the year stayed. Evidence only.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    [Fact]
    public async Task A_submitted_month_that_keeps_the_approved_number_gets_no_mark()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), approved = true });
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(4), acknowledgeWarnings = true });
        var before = await JournalAsync(w, 4, RecalculationSkips.AuditRecalculatedAfterSubmission);

        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        Assert.Equal(
            (0, (decimal?)20m, 0),
            (before, await ShownAsync(writer, w, 4), await JournalAsync(w, 4, RecalculationSkips.AuditRecalculatedAfterSubmission)));
    }

    private static async Task<int> JournalAsync(World w, int month, string operation)
    {
        var sheetAndMonth = RecalculationSkips.AuditCorrelation(w.Doc.DocumentId, w.Doc.SheetDefId, Period(month));
        await using var db = w.Builder.CreateContext();
        return await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM aud.StructureChange WHERE CorrelationId = {sheetAndMonth} AND Operation = {operation}")
            .SingleAsync();
    }
}
