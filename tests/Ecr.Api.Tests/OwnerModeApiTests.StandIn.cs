// tests/Ecr.Api.Tests/OwnerModeApiTests.StandIn.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F384 over HTTP: a person who works some days in place of the owner - filling in, the workflow, what stays closed, the end.</summary>
public sealed partial class OwnerModeApiTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task In_place_of_the_owner_a_person_fills_in_and_submits_and_the_log_names_both()
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await person.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);

        var entry = await StandInAsync(s, mayApprove: false).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await person.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);

        // What the owner gave to one person alone does not stop the owner, nor who works in their place.
        var given = await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, await FillAsync(person, s, "12").ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync(DocUri(
            s.DocumentId, $"/edit-assignments/{Num(given.GetProperty("id").GetInt64())}")).ConfigureAwait(true)).StatusCode);

        await SubmitAsync(person, s, app).ConfigureAwait(true);
        Assert.Equal([(s.OtherAuthor.Id, s.Owner.Id)], await LogAsync(s, ApprovalAction.Submit).ConfigureAwait(true));

        // Neither approving nor what belongs to the owner alone.
        using (var approve = await person.PostAsJsonAsync(
                   DocUri(s.DocumentId, "/approve"),
                   new { sheetDefId = s.SheetDefId, periodKey = s.PeriodKey, approved = true, reason = (string?)null }).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.Forbidden, approve.StatusCode);
        }

        Assert.False((await person.DeleteAsync(Card(s)).ConfigureAwait(true)).IsSuccessStatusCode);
        Assert.False((await person.PostAsJsonAsync(DocUri(s.DocumentId, "/owner"), new { newOwnerUserId = s.OtherAuthor.Id }).ConfigureAwait(true))
            .IsSuccessStatusCode);
        Assert.False((await person.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true)).IsSuccessStatusCode);

        await EndAsync(entry, s.Owner.Id).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, (await person.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await FillAsync(person, s, "13", owner).ConfigureAwait(true));
        Assert.Equal(DocumentStatus.Submitted, await SheetStatusAsync(s).ConfigureAwait(true));
    }

    /// <summary>One rule for approving and for opening an approved sheet again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task An_approved_sheet_is_opened_again_only_with_the_right_to_approve(bool mayApprove)
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        await StandInAsync(s, mayApprove).ConfigureAwait(true);
        await SubmitAsync(owner, s, app).ConfigureAwait(true);
        await ApproveAsync(mayApprove ? person : owner, s, app).ConfigureAwait(true);

        using var reopened = await ReopenAsync(person, s).ConfigureAwait(true);
        Assert.True(
            mayApprove == reopened.IsSuccessStatusCode,
            $"{reopened.StatusCode}: {await reopened.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(mayApprove, await SheetStatusAsync(s).ConfigureAwait(true) != DocumentStatus.Approved);
        if (mayApprove)
        {
            Assert.Equal([(s.OtherAuthor.Id, s.Owner.Id)], await LogAsync(s, ApprovalAction.Approve).ConfigureAwait(true));
            Assert.Equal([(s.OtherAuthor.Id, s.Owner.Id)], await LogAsync(s, ApprovalAction.Reopen).ConfigureAwait(true));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task The_work_of_an_executor_is_accepted_with_the_right_to_approve(bool mayApprove)
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var executor = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        await StandInAsync(s, mayApprove).ConfigureAwait(true);
        var given = await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = given.GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await executor.PostAsync(Action(s, id, "fill"), null).ConfigureAwait(true)).StatusCode);

        // The list is for who gives the work out or accepts it.
        using (var seen = await person.GetAsync(Assignments(s)).ConfigureAwait(true))
        {
            Assert.Equal(mayApprove ? HttpStatusCode.OK : HttpStatusCode.Forbidden, seen.StatusCode);
        }

        var list = await JsonAsync(
            await (mayApprove ? person : owner).GetAsync(Assignments(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.True(list.GetProperty("canReview").GetBoolean());
        var version = list.GetProperty("assignments").EnumerateArray().Single(i => i.GetProperty("id").GetInt64() == id)
            .GetProperty("version").GetString();
        using var accepted = await person.PostAsJsonAsync(Action(s, id, "validate"), new { baseVersion = version }).ConfigureAwait(true);
        Assert.True(
            mayApprove == accepted.IsSuccessStatusCode,
            $"{accepted.StatusCode}: {await accepted.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task A_document_with_a_new_owner_leaves_the_entry_of_the_old_one()
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        await StandInAsync(s, mayApprove: false).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await person.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);

        using var moved = await admin.PostAsJsonAsync(DocUri(s.DocumentId, "/owner"), new { newOwnerUserId = s.Manager.Id }).ConfigureAwait(true);
        Assert.True(
            moved.IsSuccessStatusCode, $"{moved.StatusCode}: {await moved.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(HttpStatusCode.NotFound, (await person.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
    }

    /// <summary>The usual people with a document that has its sheet, in an open month: it can be filled in and submitted.</summary>
    private async Task<Scenario> ArrangeOpenAsync()
    {
        var s = await ArrangeAsync().ConfigureAwait(false);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(s.DocumentId, s.SheetDefId));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await SetPeriodAsync(s, PeriodState.Open).ConfigureAwait(false);
        return s;
    }

    /// <summary>A person works in the documents of the owner (none named - in all), from yesterday till tomorrow.</summary>
    private async Task<int> StandInAsync(Scenario s, bool mayApprove, Person? who = null, params long[] documents)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var entry = OwnerStandIn.Create(
            s.ProjectId, s.Owner.Id, (who ?? s.OtherAuthor).Id,
            new OwnerStandInTerms(today.AddDays(-1), today.AddDays(1), documents.Length == 0 ? null : documents, mayApprove),
            s.Owner.Id, today, DateTime.UtcNow);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        db.OwnerStandIns.Add(entry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return entry.Id;
    }

    private async Task EndAsync(int entryId, int byUserId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        (await db.OwnerStandIns.SingleAsync(e => e.Id == entryId).ConfigureAwait(false)).End(byUserId, DateTime.UtcNow);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<List<(int By, int? InPlaceOf)>> LogAsync(Scenario s, ApprovalAction action)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var rows = await db.ApprovalEvents.AsNoTracking()
            .Where(e => e.DocumentId == s.DocumentId && e.Action == action)
            .Select(e => new { e.ByUserId, e.StoodInForUserId }).ToListAsync().ConfigureAwait(false);
        return [.. rows.Select(e => (e.ByUserId ?? 0, e.StoodInForUserId))];
    }
}
