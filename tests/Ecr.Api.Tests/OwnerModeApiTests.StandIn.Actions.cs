// tests/Ecr.Api.Tests/OwnerModeApiTests.StandIn.Actions.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F384 over HTTP: setting, changing and ending a person who works some days in place of an owner.</summary>
public sealed partial class OwnerModeApiTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task An_owner_sets_changes_and_the_person_ends_and_the_journal_keeps_all_three()
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        var mine = await MineAsync(owner, app).ConfigureAwait(true);
        var project = mine.GetProperty("projects").EnumerateArray().Single(p => p.GetProperty("projectId").GetInt32() == s.ProjectId);
        Assert.Equal(1, project.GetProperty("documentCount").GetInt32());
        var today = DateOnly.Parse(project.GetProperty("today").GetString()!, CultureInfo.InvariantCulture);

        foreach (var (who, expected) in new[] { (s.OtherAuthor, 1), (s.Owner, 0) })
        {
            var found = await JsonAsync(
                await owner.GetAsync(Project(s, $"stand-ins/candidates?ownerUserId={Num(s.Owner.Id)}&q={who.UserName}")).ConfigureAwait(true),
                HttpStatusCode.OK, app).ConfigureAwait(true);
            Assert.Equal(expected, found.GetProperty("items").GetArrayLength());
        }

        var set = await JsonAsync(await SetAsync(owner, s, today, today.AddDays(3)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = set.GetProperty("id").GetInt32();
        Assert.Equal("OnNow", set.GetProperty("state").GetString());
        Assert.True(set.GetProperty("canChange").GetBoolean());
        Assert.Equal(1, set.GetProperty("ownerDocumentCount").GetInt32());

        var card = await JsonAsync(await person.GetAsync(Card(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var inPlaceOf = card.GetProperty("inPlaceOf");
        Assert.Equal(s.Owner.UserName, inPlaceOf.GetProperty("ownerDisplayName").GetString());
        Assert.Equal(Day(today.AddDays(3)), inPlaceOf.GetProperty("lastDay").GetString());
        Assert.False(inPlaceOf.GetProperty("mayApprove").GetBoolean());
        var theirs = (await MineAsync(person, app).ConfigureAwait(true)).GetProperty("byMe").EnumerateArray().Single();
        Assert.Equal(id, theirs.GetProperty("id").GetInt32());
        Assert.False(theirs.GetProperty("canChange").GetBoolean());
        Assert.True(theirs.GetProperty("canEnd").GetBoolean());

        // Another person on the same days, also in one chosen document.
        await RefusedAsync(
            await SetAsync(owner, s, today.AddDays(3), today.AddDays(9), who: s.Executor, documents: [s.DocumentId]).ConfigureAwait(true),
            HttpStatusCode.Conflict, "err.ECR-DOC-0409.standInOverlap").ConfigureAwait(true);

        var first = set.GetProperty("version").GetString();
        var changed = await JsonAsync(
            await ChangeAsync(owner, id, today, today.AddDays(1), mayApprove: true, first).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.True(changed.GetProperty("mayApprove").GetBoolean());
        await RefusedAsync(
            await ChangeAsync(owner, id, today, today.AddDays(2), mayApprove: false, first).ConfigureAwait(true),
            HttpStatusCode.Conflict, "err.ECR-DOC-0409.standInStale").ConfigureAwait(true);
        await RefusedAsync(
            await ChangeAsync(person, id, today, today.AddDays(2), mayApprove: false, changed.GetProperty("version").GetString()).ConfigureAwait(true),
            HttpStatusCode.UnprocessableEntity, "err.ECR-DOC-0422.standInNamesSelf").ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.OK, await FillAsync(person, s, "12").ConfigureAwait(true));
        await SubmitAsync(person, s, app).ConfigureAwait(true);
        var history = await JsonAsync(
            await owner.GetAsync(DocUri(s.DocumentId, $"/workflow/history?periodKey={Num(s.PeriodKey)}")).ConfigureAwait(true), HttpStatusCode.OK, app)
            .ConfigureAwait(true);
        var submitted = history.EnumerateArray().First(e => e.GetProperty("action").GetString() == "Submit");
        Assert.Equal(s.OtherAuthor.UserName, submitted.GetProperty("byDisplayName").GetString());
        Assert.Equal(s.Owner.UserName, submitted.GetProperty("inPlaceOfDisplayName").GetString());

        for (var i = 0; i < 2; i++)
        {
            var ended = await JsonAsync(await EndItAsync(person, id).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
            Assert.Equal("EndedEarly", ended.GetProperty("state").GetString());
            Assert.Equal(s.OtherAuthor.UserName, ended.GetProperty("endedByDisplayName").GetString());
        }

        Assert.Equal(HttpStatusCode.NotFound, (await person.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        await RefusedAsync(
            await ChangeAsync(owner, id, today, today.AddDays(2), mayApprove: false, await VersionAsync(id).ConfigureAwait(true)).ConfigureAwait(true),
            HttpStatusCode.Conflict, "err.ECR-DOC-0409.standInOver").ConfigureAwait(true);

        var journal = await JournalAsync(s).ConfigureAwait(true);
        Assert.Equal(["OwnerStandInSet", "OwnerStandInChanged", "OwnerStandInEnded"], journal.Select(e => e.Type));
        Assert.Equal([s.Owner.Id, s.Owner.Id, s.OtherAuthor.Id], journal.Select(e => e.By));
        Assert.Equal(Day(today.AddDays(3)), journal[1].Details.GetProperty("before").GetProperty("lastDay").GetString());
        Assert.Equal(Day(today.AddDays(1)), journal[1].Details.GetProperty("after").GetProperty("lastDay").GetString());
        Assert.True(journal[2].Details.GetProperty("before").GetProperty("mayApprove").GetBoolean());
        Assert.Equal(JsonValueKind.Null, journal[2].Details.GetProperty("after").ValueKind);
    }

    /// <summary>The manager sees all documents here, but may not approve: they set a person, and only who may approve lets the person approve.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task Who_may_set_a_person_and_who_may_let_them_approve()
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var managerBefore = await SignedInAsync(app, s.Manager).ConfigureAwait(true);
        using var supervisor = await SignedInAsync(app, s.Supervisor).ConfigureAwait(true);
        using var other = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        using var stranger = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await RefusedAsync(
            await SetAsync(admin, s, today, today.AddDays(3)).ConfigureAwait(true), HttpStatusCode.UnprocessableEntity, "err.ECR-DOC-0422.standInNotHere")
            .ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        foreach (var client in new[] { managerBefore, supervisor, other })
        {
            await RefusedAsync(
                await SetAsync(client, s, today, today.AddDays(3), who: s.Executor).ConfigureAwait(true),
                HttpStatusCode.Forbidden, "err.ECR-ACCS-0403.standInForbidden").ConfigureAwait(true);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await SetAsync(stranger, s, today, today).ConfigureAwait(true)).StatusCode);
        await GiveAsync(s.Manager, "Document.ViewAll").ConfigureAwait(true);
        using var manager = await SignedInAsync(app, s.Manager).ConfigureAwait(true);

        var page = await JsonAsync(await manager.GetAsync(Project(s, "stand-ins")).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.True(page.GetProperty("managesAll").GetBoolean());
        var row = page.GetProperty("owners").EnumerateArray().Single(o => o.GetProperty("userId").GetInt32() == s.Owner.Id);
        Assert.Equal(1, row.GetProperty("documentCount").GetInt32());
        Assert.False(row.GetProperty("canAllowApproval").GetBoolean());

        const string NoApproval = "err.ECR-ACCS-0403.standInApprovalForbidden";
        await RefusedAsync(
            await SetAsync(manager, s, today, today.AddDays(3), mayApprove: true).ConfigureAwait(true), HttpStatusCode.Forbidden, NoApproval)
            .ConfigureAwait(true);
        await RefusedAsync(
            await SetAsync(manager, s, today, today.AddDays(3), who: s.Manager).ConfigureAwait(true),
            HttpStatusCode.UnprocessableEntity, "err.ECR-DOC-0422.standInNamesSelf").ConfigureAwait(true);
        var id = (await JsonAsync(await SetAsync(manager, s, today, today.AddDays(3)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true))
            .GetProperty("id").GetInt32();
        await RefusedAsync(
            await ChangeAsync(manager, id, today, today.AddDays(3), mayApprove: true, await VersionAsync(id).ConfigureAwait(true)).ConfigureAwait(true),
            HttpStatusCode.Forbidden, NoApproval).ConfigureAwait(true);

        await JsonAsync(
            await ChangeAsync(admin, id, today, today.AddDays(3), mayApprove: true, await VersionAsync(id).ConfigureAwait(true)).ConfigureAwait(true),
            HttpStatusCode.OK, app).ConfigureAwait(true);
        await RefusedAsync(
            await ChangeAsync(manager, id, today, today.AddDays(4), mayApprove: true, await VersionAsync(id).ConfigureAwait(true)).ConfigureAwait(true),
            HttpStatusCode.Forbidden, NoApproval).ConfigureAwait(true);
        await JsonAsync(
            await ChangeAsync(manager, id, today, today.AddDays(2), mayApprove: true, await VersionAsync(id).ConfigureAwait(true)).ConfigureAwait(true),
            HttpStatusCode.OK, app).ConfigureAwait(true);

        // Whom the entry does not concern does not learn that it exists.
        Assert.Equal(HttpStatusCode.NotFound, (await EndItAsync(stranger, id).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await EndItAsync(supervisor, id).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await EndItAsync(manager, id).ConfigureAwait(true)).StatusCode);
    }

    [Theory]
    [InlineData("days", "err.ECR-DOC-0422.standInDays")]
    [InlineData("past", "err.ECR-DOC-0422.standInPast")]
    [InlineData("tooLong", "err.ECR-DOC-0422.standInTooLong")]
    [InlineData("none", "err.ECR-DOC-0422.standInNoDocuments")]
    [InlineData("otherDocument", "err.ECR-DOC-0422.standInOtherDocuments")]
    [InlineData("sameOwner", "err.ECR-DOC-0422.standInIsOwner")]
    [InlineData("accountOff", "err.ECR-DOC-0422.standInPersonInvalid")]
    [InlineData("noOwnRole", "err.ECR-DOC-0422.standInOwnerNoRole")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task Terms_that_do_not_fit_are_refused_and_nothing_is_saved(string what, string key)
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            if (what == "accountOff")
            {
                await db.Users.Where(u => u.Id == s.OtherAuthor.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)).ConfigureAwait(true);
            }

            if (what == "noOwnRole")
            {
                await db.RoleAssignments.Where(a => a.UserId == s.Owner.Id).ExecuteDeleteAsync().ConfigureAwait(true);
            }
        }

        using var answer = what switch
        {
            "days" => await SetAsync(admin, s, today.AddDays(5), today.AddDays(4)).ConfigureAwait(true),
            "past" => await SetAsync(admin, s, today.AddDays(-9), today.AddDays(-4)).ConfigureAwait(true),
            "tooLong" => await SetAsync(admin, s, today, today.AddDays(366)).ConfigureAwait(true),
            "none" => await SetAsync(admin, s, today, today, documents: []).ConfigureAwait(true),
            "otherDocument" => await SetAsync(admin, s, today, today, documents: [s.DocumentId, 987_654_321]).ConfigureAwait(true),
            "sameOwner" => await SetAsync(admin, s, today, today, who: s.Owner).ConfigureAwait(true),
            _ => await SetAsync(admin, s, today, today).ConfigureAwait(true),
        };
        await RefusedAsync(answer, HttpStatusCode.UnprocessableEntity, key).ConfigureAwait(true);

        await using var after = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.False(await after.OwnerStandIns.AnyAsync(e => e.ProjectId == s.ProjectId).ConfigureAwait(true));
        Assert.Empty(await JournalAsync(s).ConfigureAwait(true));
    }

    /// <summary>The project goes back to the usual mode: entries end, and setting the mode again does not bring them back.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task The_usual_access_mode_ends_every_entry_for_good()
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await JsonAsync(await SetAsync(admin, s, today.AddDays(-1), today.AddDays(1), who: s.Executor).ConfigureAwait(true), HttpStatusCode.OK, app)
            .ConfigureAwait(true);
        await JsonAsync(await SetAsync(admin, s, today.AddDays(5), today.AddDays(9)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await person.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "Legacy").ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        // Without the entry the person has no role at all, so no document is asked about.
        Assert.Equal(HttpStatusCode.Forbidden, (await person.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        var page = await JsonAsync(await admin.GetAsync(Project(s, "stand-ins")).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal(
            ["Cancelled", "EndedEarly"],
            page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("state").GetString()!).Order(StringComparer.Ordinal));
        Assert.Equal(2, (await JournalAsync(s).ConfigureAwait(true)).Count(e => e.Type == "OwnerStandInEnded" && e.By == s.Admin.Id));
    }

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task<JsonElement> MineAsync(HttpClient client, EcrApiFactory app)
        => await JsonAsync(await client.GetAsync(new Uri("/api/v1/me/stand-ins", UriKind.Relative)).ConfigureAwait(false), HttpStatusCode.OK, app)
            .ConfigureAwait(false);

    private static Task<HttpResponseMessage> SetAsync(
        HttpClient client, Scenario s, DateOnly first, DateOnly last, bool mayApprove = false, Person? who = null, long[]? documents = null)
        => client.PostAsJsonAsync(
            Project(s, "stand-ins"),
            new
            {
                ownerUserId = s.Owner.Id, standInUserId = (who ?? s.OtherAuthor).Id, firstDay = Day(first), lastDay = Day(last), documentIds = documents,
                mayApprove,
            });

    private static Task<HttpResponseMessage> ChangeAsync(
        HttpClient client, int id, DateOnly first, DateOnly last, bool mayApprove, string? baseVersion)
        => client.PutAsJsonAsync(
            new Uri($"/api/v1/stand-ins/{Num(id)}", UriKind.Relative),
            new { firstDay = Day(first), lastDay = Day(last), documentIds = (long[]?)null, mayApprove, baseVersion });

    private static Task<HttpResponseMessage> EndItAsync(HttpClient client, int id)
        => client.PostAsync(new Uri($"/api/v1/stand-ins/{Num(id)}/end", UriKind.Relative), content: null);

    private static async Task RefusedAsync(HttpResponseMessage answer, HttpStatusCode status, string key)
    {
        var body = await answer.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(answer.StatusCode == status && body.Contains($"\"{key}\"", StringComparison.Ordinal), $"{answer.StatusCode}: {body}");
    }

    private async Task<string> VersionAsync(int id)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return Convert.ToHexString(await db.OwnerStandIns.Where(e => e.Id == id).Select(e => e.RowVersion).SingleAsync().ConfigureAwait(false));
    }

    private async Task GiveAsync(Person person, string permission)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var role = await db.RoleAssignments.Where(a => a.UserId == person.Id).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role, permission));
        (await db.Users.SingleAsync(u => u.Id == person.Id).ConfigureAwait(false)).RefreshSecurityStamp();
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<List<(string Type, int By, JsonElement Details)>> JournalAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var marker = $"%\"projectId\":{Num(s.ProjectId)},%";
        var rows = await db.Database
            .SqlQuery<JournalRow>(
                $"SELECT Id, EventType, ChangedByUserId, DetailsJson FROM aud.SecurityEvent WHERE EventType LIKE 'OwnerStandIn%' AND DetailsJson LIKE {marker}")
            .ToListAsync().ConfigureAwait(false);
        return [.. rows.OrderBy(r => r.Id).Select(r => (r.EventType, r.ChangedByUserId, JsonDocument.Parse(r.DetailsJson).RootElement.Clone()))];
    }

    private sealed record JournalRow(long Id, string EventType, int ChangedByUserId, string DetailsJson);
}
