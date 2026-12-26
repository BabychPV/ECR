using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// fx-approved-input-changed-same-document: sheet B of the month is approved, the number on sheet A that its formula reads is changed in the
    /// same month. The approved number stays, and the person is told that today it would be another one.
    /// </summary>
    /// <param name="range">The formula of B sums a range of A; otherwise it reads one cell of A.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_approved_sheet_whose_input_on_another_sheet_changed_keeps_the_number_and_is_marked(bool range)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

        var single = $"[{s.SheetA}].[{s.TableA}].[{s.RowKeys[0]}].[{s.InputColumn}] * 2";
        var sum = $"SUM([{s.SheetA}].[{s.TableA}].[{s.RowKeys[0]}:{s.RowKeys[2]}].[{s.InputColumn}])";
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, s.Out1ColumnId, range ? sum : single)).ConfigureAwait(true);
        // A publish asks a formula for every formula column; this one reads a row of A that the test does not change.
        var unchanged = $"[{s.SheetA}].[{s.TableA}].[{s.RowKeys[1]}].[{s.InputColumn}] * 2";
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, s.Out2ColumnId, unchanged)).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 350m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: range ? 350m : 700m, out2: 0m).ConfigureAwait(true);

        await using (var db = s.Builder.CreateContext())
        {
            var userId = await db.Users.Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            var sheetB = await db.TableDefs.Where(t => t.Id == s.TableBId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(true);
            var state = new ApprovalState(s.Document.DocumentId, sheetB, s.PeriodKey, null);
            state.Submit(userId, DateTime.UtcNow);
            state.Approve(userId, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        await PatchAsync(app, client, s, (s.RowKeys[0], 450m)).ConfigureAwait(true);

        var deadline = DateTime.UtcNow + RecalcDeadline;
        List<FormulaError> marks;
        while (true)
        {
            await using (var db = s.Builder.CreateContext())
            {
                marks = await db.FormulaErrors.AsNoTracking()
                    .Where(e => e.DocumentId == s.Document.DocumentId && e.ErrorCode == FormulaError.ApprovedCode)
                    .ToListAsync().ConfigureAwait(true);
            }

            if (marks.Count > 0 || DateTime.UtcNow > deadline)
            {
                break;
            }

            await Task.Delay(500).ConfigureAwait(true);
        }

        var slice = await ExpectAsync(
            app, HttpStatusCode.OK,
            client.GetAsync(new Uri($"/api/v1/documents/{s.Document.DocumentId}/tables/{s.InstanceB}", UriKind.Relative))).ConfigureAwait(true);
        var issues = await ExpectAsync(
            app, HttpStatusCode.OK,
            client.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/calculation-issues?periodKey={s.PeriodKey}", UriKind.Relative))).ConfigureAwait(true);

        // The approved number stays.
        await ExpectSheetBAsync(app, client, s, out1: range ? 350m : 700m, out2: 0m).ConfigureAwait(true);
        Assert.True(
            marks.Count(m => m.ColumnDefId == s.Out1ColumnId) == 1, $"marks {marks.Count}; issues {issues}; slice {slice}; {app.ErrorsText}");
        Assert.Contains(FormulaError.ApprovedCode, issues, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(slice);
        Assert.Equal(
            FormulaError.ApprovedCode,
            json.RootElement.GetProperty("calcErrors").GetProperty($"{s.RowB}:{s.Out1Code}").GetProperty("errorCode").GetString());
    }

    /// <summary>
    /// fx-common-column-added-mid-year: the first calculated column of the approved sheet was added to the template after the approval. It has no
    /// approved number, so nobody is told that "today it would be another one"; the cell stays empty. The second column is an old one and is told.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    public async Task A_calculated_column_added_after_the_approval_gets_no_number_and_no_mark()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        var input = $"[{s.SheetA}].[{s.TableA}].[{s.RowKeys[0]}].[{s.InputColumn}]";
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, s.Out1ColumnId, $"{input} * 2")).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, s.Out2ColumnId, $"{input} * 3")).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 100m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 200m, out2: 300m).ConfigureAwait(true);

        await using (var db = s.Builder.CreateContext())
        {
            var userId = await db.Users.Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            var sheetB = await db.TableDefs.Where(t => t.Id == s.TableBId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(true);
            var state = new ApprovalState(s.Document.DocumentId, sheetB, s.PeriodKey, null);
            state.Submit(userId, DateTime.UtcNow);
            state.Approve(userId, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);

            // What the move to the new version leaves: the approval, the pair, and no value of the new column.
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId) VALUES ({state.Id}, {s.Out1ColumnId})").ConfigureAwait(true);
            await db.CellValues.Where(c => c.ColumnDefId == s.Out1ColumnId).ExecuteDeleteAsync().ConfigureAwait(true);
        }

        await PatchAsync(app, client, s, (s.RowKeys[0], 150m)).ConfigureAwait(true);

        var deadline = DateTime.UtcNow + RecalcDeadline;
        List<int> marked;
        while (true)
        {
            await using (var db = s.Builder.CreateContext())
            {
                marked = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == s.Document.DocumentId)
                    .Select(e => e.ColumnDefId).ToListAsync().ConfigureAwait(true);
            }

            if (marked.Count > 0 || DateTime.UtcNow > deadline)
            {
                break;
            }

            await Task.Delay(500).ConfigureAwait(true);
        }

        Assert.True(marked is [var only] && only == s.Out2ColumnId, $"marked: {string.Join(", ", marked)}, new: {s.Out1ColumnId}; {app.ErrorsText}");
        await using var check = s.Builder.CreateContext();
        Assert.False(await check.CellValues.AnyAsync(c => c.ColumnDefId == s.Out1ColumnId && c.ValueNumeric != null).ConfigureAwait(true));
    }
}
