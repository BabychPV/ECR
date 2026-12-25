using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// The formula of sheet B sums the rows of sheet A. Sheet B of the month is approved, then a row of A is deleted or added in the same month:
    /// the approved number stays, and the person is told that today it would be another one.
    /// </summary>
    /// <param name="change">What happens to the rows of A.</param>
    /// <param name="today">The sum over the rows of today; 350, 0 and 5 were approved.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-input-row-added-or-deleted")]
    [InlineData("deleted", 5)]
    [InlineData("added with a default value", 362)]
    [InlineData("added and typed in", 395)]
    public async Task An_approved_sum_over_rows_is_marked_when_a_row_is_added_or_deleted(string change, int today)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await RowsOfPeopleAsync(s, defaultValue: change == "added with a default value" ? "7" : null).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

        var sum = $"SUM([{s.SheetA}].[{s.TableA}].[WHERE [{s.InputColumn}] >= 0].[{s.InputColumn}])";
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, s.Out1ColumnId, sum)).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, s.Out2ColumnId, sum + " * 2")).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 350m), (s.RowKeys[1], 0m), (s.RowKeys[2], 5m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 355m, out2: 710m).ConfigureAwait(true);
        await ApproveSheetBAsync(s).ConfigureAwait(true);

        var document = $"/api/v1/documents/{s.Document.DocumentId}/";
        if (change == "deleted")
        {
            using var deleted = await client.DeleteAsync(
                new Uri($"{document}tables/{s.Document.TableInstanceId}/rows/{s.RowKeys[0]}", UriKind.Relative)).ConfigureAwait(true);
            Assert.True(
                deleted.IsSuccessStatusCode,
                $"{(int)deleted.StatusCode}: {await deleted.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");
        }
        else
        {
            using var added = await client.PostAsJsonAsync(
                new Uri(document + "rows", UriKind.Relative), new { tableInstanceId = s.Document.TableInstanceId, rowKey = "ADDED" }).ConfigureAwait(true);
            Assert.True(
                added.IsSuccessStatusCode,
                $"{(int)added.StatusCode}: {await added.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");
            if (change == "added and typed in")
            {
                await PatchAsync(app, client, s, ("ADDED", 40m)).ConfigureAwait(true);
            }
        }

        var deadline = DateTime.UtcNow + RecalcDeadline;
        var marks = await ApprovedMarksAsync(s).ConfigureAwait(true);
        while (marks.Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500).ConfigureAwait(true);
            marks = await ApprovedMarksAsync(s).ConfigureAwait(true);
        }

        await ExpectSheetBAsync(app, client, s, out1: 355m, out2: 710m).ConfigureAwait(true);
        Assert.True(
            marks.Order().SequenceEqual(new[] { s.Out1ColumnId, s.Out2ColumnId }.Order()),
            $"A row was {change} on the sheet the formula sums. The approved sheet shows 355, today it would be "
            + $"{today.ToString(CultureInfo.InvariantCulture)}, and {marks.Count} of its 2 numbers say so. {app.ErrorsText}");

        // What the numbers would be: the sheet is a draft again and a number of A is typed in once more.
        await using (var db = s.Builder.CreateContext())
        {
            await db.ApprovalStates.Where(a => a.DocumentId == s.Document.DocumentId).ExecuteDeleteAsync().ConfigureAwait(true);
        }

        await PatchAsync(app, client, s, (s.RowKeys[1], 1m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: today + 1, out2: (today + 1) * 2).ConfigureAwait(true);
    }

    /// <summary>Lets people add and delete rows of sheet A: the stand is built with rows of the template.</summary>
    private static async Task RowsOfPeopleAsync(Scenario s, string? defaultValue)
    {
        await using var db = s.Builder.CreateContext();
        await db.RowDefs.Where(r => r.TableDefId == s.Document.TableDefId).ExecuteDeleteAsync().ConfigureAwait(false);
        await db.TableDefs.Where(t => t.Id == s.Document.TableDefId)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.RowMode, TableRowMode.Dynamic)).ConfigureAwait(false);
        if (defaultValue is not null)
        {
            await db.ColumnDefs.Where(c => c.Id == s.Document.ColumnDefIds[1])
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.DefaultValue, defaultValue)).ConfigureAwait(false);
        }
    }
}
