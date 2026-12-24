// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.HeaderApproved.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-header-entry-approved-month (owner, 23.12): the permit in the header can't change for an approved month; the month is reopened
/// first. The history «from a date» never looked at the states of the sheets.
/// </summary>
public sealed partial class DocumentPermitHistoryTests
{
    private const string HeaderApprovedKey = "err.ECR-ACCS-0403.headerApprovedMonths";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-header-entry-approved-month")]
    public async Task A_permit_is_not_added_to_the_header_for_an_approved_month()
    {
        var s = await ArrangeAsync(rowBase: null).ConfigureAwait(true);
        await ApproveAsync(s, 202601).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await AddHeaderAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true);

        await AssertApprovedAsync(response, s, "01.2026", app).ConfigureAwait(true);
        Assert.Equal(0, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    /// <summary>The permit of January stays: the new one begins in February.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-header-entry-approved-month")]
    public async Task A_permit_that_begins_after_the_approved_month_is_added()
    {
        var s = await ArrangeAsync(rowBase: null).ConfigureAwait(true);
        await ApproveAsync(s, 202601).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await AddHeaderAsync(client, s, s.FebId, "2026-02-01").ConfigureAwait(true);

        Assert.True(response.IsSuccessStatusCode, $"{await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(1, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-header-entry-approved-month")]
    public async Task The_latest_permit_of_the_header_is_not_undone_for_an_approved_month()
    {
        var s = await ArrangeAsync(rowBase: null).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using (var added = await AddHeaderAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        }

        await ApproveAsync(s, 202601).ConfigureAwait(true);
        using var response = await UndoHeaderAsync(client, s).ConfigureAwait(true);

        await AssertApprovedAsync(response, s, "01.2026", app).ConfigureAwait(true);
        Assert.Equal(1, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    /// <summary>The approval is written but not committed when the request comes: it waits, then it is refused.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-header-entry-approved-month")]
    public async Task An_approval_in_between_refuses_the_permit()
    {
        var s = await ArrangeAsync(rowBase: null).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await using var approval = await db.Database.BeginTransactionAsync().ConfigureAwait(true);
        await ApproveAsync(db, s, 202601).ConfigureAwait(true);

        var request = AddHeaderAsync(client, s, s.MidJanId, "2026-01-15");
        await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(true);
        Assert.False(request.IsCompleted, "the request did not wait for the approval");
        await approval.CommitAsync().ConfigureAwait(true);

        using var response = await request.ConfigureAwait(true);
        await AssertApprovedAsync(response, s, "01.2026", app).ConfigureAwait(true);
        Assert.Equal(0, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    private async Task ApproveAsync(Scenario s, int period)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await ApproveAsync(db, s, period).ConfigureAwait(false);
    }

    private static async Task ApproveAsync(EcrDbContext db, Scenario s, int period)
    {
        var sheetId = await db.TableInstances.Where(t => t.Id == s.TableInstanceId)
            .Join(db.TableDefs, t => t.TableDefId, d => d.Id, (_, d) => d.SheetDefId).SingleAsync().ConfigureAwait(false);
        var at = new DateTime(2026, 11, 18, 1, 0, 0, DateTimeKind.Utc);
        var state = new ApprovalState(s.DocumentId, sheetId, period);
        state.Submit(s.UserId, at);
        state.Approve(s.UserId, at.AddMinutes(5));
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task AssertApprovedAsync(
        HttpResponseMessage response, Scenario s, string month, EcrApiFactory app, string messageKey = HeaderApprovedKey)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal(
            ("ECR-ACCS-0403", messageKey, "DocumentApproved"),
            (problem.GetProperty("errorCode").GetString(), problem.GetProperty("messageKey").GetString(), problem.GetProperty("reason").GetString()));
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var sheet = await db.TableInstances.Where(t => t.Id == s.TableInstanceId)
            .Join(db.TableDefs, t => t.TableDefId, d => d.Id, (_, d) => d.SheetDefId)
            .Join(db.SheetDefs, id => id, h => h.Id, (_, h) => h).AsNoTracking().SingleAsync().ConfigureAwait(false);
        Assert.Equal($"{sheet.Code}: {month}", problem.GetProperty("sheets").GetString());

        // fx-names-in-refusals: the codes stay for scripts, the sentence has the names.
        var named = $"{sheet.NameL10n.Get("en")}: {month}";
        Assert.Equal(named, problem.GetProperty("sheetNames").GetString());
        Assert.Contains(named, problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }
}
