using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// fx-missed-month-looks-current, a month approved in part: sheet B is approved, sheet A is open, and the job that works out the formulas of
    /// an edit of A is lost. The month is out of date. The next edit of A asks for its recalculation: the approved numbers stay, the one
    /// that would be another today says so, and the month is not out of date any more.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    public async Task A_lost_edit_of_a_month_approved_in_part_ends_with_a_marked_approved_number_and_no_stale_month()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        foreach (var (column, row) in new[] { (s.Out1ColumnId, s.RowKeys[0]), (s.Out2ColumnId, s.RowKeys[1]) })
        {
            var formula = $"[{s.SheetA}].[{s.TableA}].[{row}].[{s.InputColumn}] * 2";
            await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, column, formula)).ConfigureAwait(true);
        }

        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 350m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 700m, out2: 0m).ConfigureAwait(true);
        await ApproveSheetBAsync(s).ConfigureAwait(true);
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "precondition: nothing is lost yet");

        await LoseAnEditAsync(app, s, from: 350m, to: 450m).ConfigureAwait(true);
        Assert.True(await IsOutOfDateAsync(s).ConfigureAwait(true), "the month is out of date after the lost job");
        Assert.Empty(await ApprovedMarksAsync(s).ConfigureAwait(true));

        // The same value again in the row of OUT2, and another one in a row that no formula reads: only the lost edit changes a number.
        await PatchAsync(app, client, s, (s.RowKeys[2], 5m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        var deadline = DateTime.UtcNow + RecalcDeadline;
        while (await IsOutOfDateAsync(s).ConfigureAwait(true) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500).ConfigureAwait(true);
        }

        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "the recalculation takes the mark away; " + app.ErrorsText);
        await ExpectSheetBAsync(app, client, s, out1: 700m, out2: 0m).ConfigureAwait(true);
        Assert.Equal([s.Out1ColumnId], await ApprovedMarksAsync(s).ConfigureAwait(true));
    }

    private static async Task ApproveSheetBAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var userId = await db.Users.Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var sheetB = await db.TableDefs.Where(t => t.Id == s.TableBId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(false);
        var state = new ApprovalState(s.Document.DocumentId, sheetB, s.PeriodKey, null);
        state.Submit(userId, DateTime.UtcNow);
        state.Approve(userId, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>A value of sheet A is saved, and the job of its formulas ends without a result.</summary>
    private static async Task LoseAnEditAsync(EcrApiFactory app, Scenario s, decimal from, decimal to)
    {
        var column = s.Document.ColumnDefIds[1];
        await using var db = s.Builder.CreateContext();
        var row = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == s.PeriodKey && c.ColumnDefId == column && c.ValueNumeric == from)
            .Select(c => c.TableRowId).SingleAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = {to} WHERE PeriodKey = {s.PeriodKey} AND TableRowId = {row} AND ColumnDefId = {column}")
            .ConfigureAwait(false);

        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FailedFormulaJobMarks>()
            .OnNotDoneAsync(
                "lost",
                JsonSerializer.Serialize(new FormulaRecalculationRequest(s.Document.TableInstanceId, s.PeriodKey, [new DirtyCell(row, column)])),
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static async Task<bool> IsOutOfDateAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return (await new MethodologyStore(db)
            .GetCalculationFreshnessAsync(s.Document.DocumentId, s.PeriodKey, null, CancellationToken.None).ConfigureAwait(false)).IsStale;
    }

    /// <summary>The columns whose approved number would be another one today.</summary>
    private static async Task<List<int>> ApprovedMarksAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.FormulaErrors.AsNoTracking()
            .Where(e => e.DocumentId == s.Document.DocumentId && e.ErrorCode == FormulaError.ApprovedCode)
            .Select(e => e.ColumnDefId)
            .ToListAsync().ConfigureAwait(false);
    }
}
