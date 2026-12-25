// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.LateColumn.cs
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-common-column-added-mid-year, second part: the shared column with the result of a methodology was added after a month was approved. The
/// approval holds nothing for a column it does not know, so the open months get the number of today.
/// </summary>
public sealed partial class YearResultInApprovedMonthTests
{
    private const string AddedMidYear = "fx-common-column-added-mid-year";

    /// <summary>
    /// March was approved without the column: the number of the year is calculated and follows the input. April is approved with the column
    /// and holds its number until it is returned.
    /// </summary>
    [Fact]
    [Trait("Requirement", AddedMidYear)]
    public async Task A_result_added_after_an_approval_follows_until_a_month_is_approved_with_it()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await AllowWriterAsync(w, "Calculation.View");
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await SwitchAsync(w, on: false);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        Assert.Null(await ShownAsync(writer, w, 1));

        await AddLateAsync(w, 3);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(20m, await ShownAsync(writer, w, 1));
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(60m, await ShownAsync(writer, w, 1));
        Assert.Empty(await HeldAsync(writer, w));

        // The overview of the year: the number stands in January, and March is named as the month without the column.
        var states = await StatesOfYearAsync(writer, w, "Z");
        Assert.Equal(('v', 'l'), (states[0], states[2]));
        Assert.Equal(1, states.Count(s => s == 'l'));

        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(4), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(4), approved = true });
        await PatchMayAsync(app, writer, w, 50m);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(60m, await ShownAsync(writer, w, 1));

        await WorkflowAsync(app, approver, w, "reopen", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(4), reason = "correction" });
        await RecalculateAsync(app, writer, w);
        Assert.Equal(100m, await ShownAsync(writer, w, 1));
    }

    /// <summary>
    /// The first month is approved: its sheet is left out of every run, so the new column has no number. The empty column is named with the month
    /// to return; the return brings the number and takes the entry away.
    /// </summary>
    [Fact]
    [Trait("Requirement", AddedMidYear)]
    public async Task A_result_added_after_the_first_month_was_approved_says_why_it_is_empty()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await SwitchAsync(w, on: false);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), approved = true });

        var before = await IssuesInListAsync(writer, w);
        await AddLateAsync(w, 1);
        await RecalculateAsync(app, writer, w);

        Assert.Null(await ShownAsync(writer, w, 1));
        var missing = Assert.Single(await HeldAsync(writer, w));
        Assert.Equal(
            ("YearResultMissing", w.RowKey, "100000000000", "ZRES"),
            (missing.GetProperty("kind").GetString(), missing.GetProperty("rowKey").GetString(), missing.GetProperty("errorCode").GetString(),
                missing.GetProperty("stepCode").GetString()));
        Assert.Equal(1, await IssuesInListAsync(writer, w) - before);

        await WorkflowAsync(app, approver, w, "reopen", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), reason = "correction" });
        Assert.Equal(20m, await ShownAsync(writer, w, 1));
        Assert.Empty(await HeldAsync(writer, w));
    }

    private static async Task<string> StatesOfYearAsync(HttpClient client, World w, string output)
    {
        var year = Period(1) / 100;
        var summary = await client.GetFromJsonAsync<JsonElement>(Uri(w, $"calculation-results/year/summary?year={year}"));
        var found = new List<string>();
        foreach (var table in summary.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("key").GetString()))
        {
            var page = await client.GetFromJsonAsync<JsonElement>(Uri(w, $"calculation-results/year/rows?year={year}&table={table}&limit=1000"));
            found.AddRange(page.GetProperty("rows").EnumerateArray()
                .Where(r => r.GetProperty("outputCode").GetString() == output)
                .Select(r => r.GetProperty("states").GetString()!));
        }

        return Assert.Single(found);
    }

    /// <summary>Without the binding the year has no such result: the way the document was before the column was added.</summary>
    private static async Task SwitchAsync(World w, bool on)
    {
        await using var db = w.Builder.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == w.Doc.TableDefId && c.Code == "ZRES").Select(c => c.Id).SingleAsync();
        Assert.Equal(1, await db.CalculationBindings.Where(b => b.ColumnDefId == column)
            .ExecuteUpdateAsync(u => u.SetProperty(b => b.IsActive, on)));
    }

    /// <summary>What the move to the new version leaves: the binding of the new column, and the approvals that do not know the column.</summary>
    private static async Task AddLateAsync(World w, params int[] months)
    {
        await SwitchAsync(w, on: true);
        await using var db = w.Builder.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == w.Doc.TableDefId && c.Code == "ZRES").Select(c => c.Id).SingleAsync();
        foreach (var month in months)
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId)
                SELECT Id, {column} FROM wf.ApprovalState
                WHERE DocumentId = {w.Doc.DocumentId} AND SheetDefId = {w.Doc.SheetDefId} AND PeriodKey = {Period(month)} AND Status = 2
                """));
        }
    }
}
