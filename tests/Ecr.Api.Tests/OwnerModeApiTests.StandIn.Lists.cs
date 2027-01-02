// tests/Ecr.Api.Tests/OwnerModeApiTests.StandIn.Lists.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F384 over HTTP: the lists, counters and tasks of a person who works some days in place of the owner.</summary>
public sealed partial class OwnerModeApiTests
{
    /// <summary>
    /// The list, its counters, the choice of owners, the search and the project itself agree about the documents of the entry, for a person who has documents
    /// of their own in the project and for one who has no role at all.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task Lists_counters_and_search_show_the_documents_of_the_entry_and_no_others(bool hasRole)
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        var who = hasRole ? s.OtherAuthor : s.Executor;
        var token = $"SI{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        long own;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var templateId = await db.Documents.Where(d => d.Id == s.DocumentId).Select(d => d.TemplateId).SingleAsync().ConfigureAwait(true);
            var other = new Document(s.ProjectId, $"{token}_B", s.Owner.Id, DateTime.UtcNow, templateId);
            var mine = new Document(s.ProjectId, $"{token}_C", s.OtherAuthor.Id, DateTime.UtcNow, templateId);
            db.Documents.AddRange(other, mine);
            await db.SaveChangesAsync().ConfigureAwait(true);
            await db.Documents.Where(d => d.Id == s.DocumentId)
                .ExecuteUpdateAsync(d => d.SetProperty(x => x.BusinessKey, token + "_A")).ConfigureAwait(true);
            own = mine.Id;
        }

        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var person = await SignedInAsync(app, who).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        long[] before = hasRole ? [own] : [];
        long[] during = [.. before, s.DocumentId];

        var entry = await StandInAsync(s, mayApprove: false, who, s.DocumentId).ConfigureAwait(true);
        await AssertSeesAsync(during).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await person.GetAsync(Project(s, "periods")).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await person.GetAsync(Project(s, "template-versions")).ConfigureAwait(true)).StatusCode);
        var card = await JsonAsync(await person.GetAsync(Card(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("StandIn", card.GetProperty("myAccess").GetString());
        Assert.True(card.GetProperty("actsAsDeputy").GetBoolean());
        Assert.False(card.GetProperty("canApproveSheets").GetBoolean());
        Assert.False(card.GetProperty("canReviewEditAccess").GetBoolean());
        Assert.False(card.GetProperty("canDelete").GetBoolean());
        Assert.False(card.GetProperty("canManageEditAccess").GetBoolean());

        await EndAsync(entry, s.Owner.Id).ConfigureAwait(true);
        if (hasRole)
        {
            await AssertSeesAsync(before).ConfigureAwait(true);
        }
        else
        {
            Assert.False((await person.GetAsync(Project(s, "periods")).ConfigureAwait(true)).IsSuccessStatusCode);
        }

        async Task AssertSeesAsync(long[] expected)
        {
            var where = $"projectId={Num(s.ProjectId)}&periodKey={Num(s.PeriodKey)}";
            var list = await GetAsync($"/api/v1/documents?{where}").ConfigureAwait(false);
            Assert.Equal(expected.Order(), list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).Order());
            var summary = await GetAsync($"/api/v1/documents/summary?{where}").ConfigureAwait(false);
            Assert.Equal(expected.Length, SummaryStates.Sum(k => summary.GetProperty(k).GetInt32()));
            var hits = await GetAsync($"/api/v1/search?q={token}&limit=20").ConfigureAwait(false);
            Assert.Equal(
                expected.Order(),
                hits.EnumerateArray().Where(h => h.GetProperty("kind").GetString() == "document").Select(h => h.GetProperty("id").GetInt64()).Order());
            if (hasRole)
            {
                var projects = await GetAsync("/api/v1/projects?limit=200").ConfigureAwait(false);
                Assert.Equal(
                    expected.Length,
                    projects.GetProperty("items").EnumerateArray().Single(p => p.GetProperty("id").GetInt32() == s.ProjectId)
                        .GetProperty("documentCount").GetInt32());
            }
        }

        async Task<System.Text.Json.JsonElement> GetAsync(string path)
            => await JsonAsync(await person.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(false), HttpStatusCode.OK, app).ConfigureAwait(false);
    }

    /// <summary>The queue asks for a decision only of who may approve; a returned sheet is work of either.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task The_tasks_of_the_owner_are_the_tasks_of_who_works_in_their_place(bool mayApprove)
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var executor = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        var given = await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = given.GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await executor.PostAsync(Action(s, id, "fill"), null).ConfigureAwait(true)).StatusCode);
        Assert.Equal(0, await AwaitingAsync(person, s, app).ConfigureAwait(true));

        var entry = await StandInAsync(s, mayApprove).ConfigureAwait(true);
        Assert.Equal(mayApprove ? 1 : 0, await AwaitingAsync(person, s, app).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync(DocUri(s.DocumentId, $"/edit-assignments/{Num(id)}")).ConfigureAwait(true)).StatusCode);

        await SubmitAsync(owner, s, app).ConfigureAwait(true);
        Assert.Equal(mayApprove ? 1 : 0, await QueueAsync(person, s, app).ConfigureAwait(true));

        await StepAsync(admin, s, app, "approve", new { sheetDefId = s.SheetDefId, periodKey = s.PeriodKey, approved = false, reason = "check the total" })
            .ConfigureAwait(true);
        Assert.Equal(0, await QueueAsync(person, s, app).ConfigureAwait(true));
        Assert.Equal(1, await ReturnedAsync().ConfigureAwait(true));

        await EndAsync(entry, s.Owner.Id).ConfigureAwait(true);
        Assert.Equal(0, await ReturnedAsync().ConfigureAwait(true));

        async Task<int> ReturnedAsync()
            => (await JsonAsync(
                    await person.GetAsync(new Uri("/api/v1/me/returned-sheets", UriKind.Relative)).ConfigureAwait(false), HttpStatusCode.OK, app)
                .ConfigureAwait(false))
                .GetProperty("items").EnumerateArray().Count(i => i.GetProperty("documentId").GetInt64() == s.DocumentId);
    }
}
