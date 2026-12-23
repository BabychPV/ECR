// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.RowApproved.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-row-permit-undo-approved-months: the permits of a row «from a date» are one history for all months. Added or undone in an open
/// month, a permit appeared in or vanished from an approved later one: only the opened month was asked.
/// </summary>
/// <remarks>January is open, March is approved and has the same row. A copy per month: a year sheet refuses by its own rule.</remarks>
public sealed partial class DocumentPermitHistoryTests
{
    private const string RowApprovedKey = "err.ECR-ACCS-0403.rowPermitApprovedMonths";
    private const int March = 202603;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task A_permit_of_a_row_is_not_undone_when_an_approved_month_shows_it()
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using (var added = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true))
        {
            Assert.True(added.IsSuccessStatusCode, $"{await added.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        await ApproveAsync(s, March).ConfigureAwait(true);
        var before = await RowsOfAsync(client, s, March).ConfigureAwait(true);
        Assert.Contains("KZ-MIDJAN", before, StringComparison.Ordinal);

        using var undo = await UndoRowAsync(client, s).ConfigureAwait(true);

        Assert.Equal(before, await RowsOfAsync(client, s, March).ConfigureAwait(true));
        await AssertApprovedAsync(undo, s, "03.2026", app, RowApprovedKey).ConfigureAwait(true);
    }

    /// <summary>From January on it would reach March; from April on it doesn't.</summary>
    [Theory]
    [InlineData("2026-01-15", true)]
    [InlineData("2026-03-31", true)]
    [InlineData("2026-04-01", false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task A_permit_of_a_row_is_added_only_after_the_approved_months(string validFrom, bool refused)
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        await ApproveAsync(s, March).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await AddRowAsync(client, s, s.MidJanId, validFrom).ConfigureAwait(true);

        if (refused)
        {
            await AssertApprovedAsync(response, s, "03.2026", app, RowApprovedKey).ConfigureAwait(true);
        }
        else
        {
            Assert.True(response.IsSuccessStatusCode, $"{await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        Assert.Equal(refused ? 0 : 1, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    /// <summary>A copy of the sheet has rows, permits and an approval of its own.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task An_approved_copy_of_the_sheet_does_not_hold_the_permit_of_the_original()
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var original = await db.DocumentSheets.FirstOrDefaultAsync(x => x.DocumentId == s.DocumentId).ConfigureAwait(true);
            if (original is null)
            {
                original = new DocumentSheet(s.DocumentId, s.Document!.SheetDefId);
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync().ConfigureAwait(true);
            var state = new ApprovalState(s.DocumentId, original.SheetDefId, March, copy.Id);
            state.Submit(s.UserId, new DateTime(2026, 11, 18, 1, 0, 0, DateTimeKind.Utc));
            state.Approve(s.UserId, new DateTime(2026, 11, 18, 2, 0, 0, DateTimeKind.Utc));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true);

        Assert.True(response.IsSuccessStatusCode, $"{await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
    }

    /// <summary>The approval of March is written but not committed when the request comes: it waits, then it is refused.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task An_approval_in_between_refuses_the_permit_of_a_row()
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await using var approval = await db.Database.BeginTransactionAsync().ConfigureAwait(true);
        await ApproveAsync(db, s, March).ConfigureAwait(true);

        var request = AddRowAsync(client, s, s.MidJanId, "2026-01-15");
        await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(true);
        Assert.False(request.IsCompleted, "the request did not wait for the approval");
        await approval.CommitAsync().ConfigureAwait(true);

        using var response = await request.ConfigureAwait(true);
        await AssertApprovedAsync(response, s, "03.2026", app, RowApprovedKey).ConfigureAwait(true);
        Assert.Equal(0, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    private async Task<Scenario> ArrangeWithMarchAsync()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(false);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var month = await builder.AddPeriodInstanceAsync(s.Document!, new PeriodKey(March)).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        foreach (var cell in await db.CellValues.AsNoTracking().Where(c => c.PeriodKeyValue == 202601 && c.TableRowId == s.RowId).ToListAsync().ConfigureAwait(false))
        {
            db.CellValues.Add(new CellValue(new CellAddress(new PeriodKey(March), month.RowIds[0], cell.ColumnDefId), cell.TableDefId, cell.ToData()));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return s;
    }

    /// <summary>The rows with a permit history as the month shows them.</summary>
    private static async Task<string> RowsOfAsync(HttpClient client, Scenario s, int period)
    {
        using var response = await client.GetAsync(new Uri($"{Base(s)}?periodKey={period}", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("rows").GetRawText();
    }

    private static Task<HttpResponseMessage> UndoRowAsync(HttpClient client, Scenario s)
        => client.PostAsJsonAsync(
            new Uri($"{Base(s)}/rows/undo", UriKind.Relative),
            new { tableInstanceId = s.TableInstanceId, rowKey = s.RowKey, columnCode = s.PermitColumnCode });
}
