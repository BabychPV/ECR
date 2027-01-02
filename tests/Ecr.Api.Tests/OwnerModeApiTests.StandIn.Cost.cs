// tests/Ecr.Api.Tests/OwnerModeApiTests.StandIn.Cost.cs
using System.Net;
using Ecr.Domain.Entities.Documents;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F384 over HTTP: what the pages of people who work in place of owners cost.</summary>
public sealed partial class OwnerModeApiTests
{
    /// <summary>The own page and the page of the project send the same commands with one document and with 150 documents and more entries.</summary>
    /// <remarks>Mutation: ask for the chosen documents of each entry by itself in <c>OwnerStandInQuery.ListAsync</c>.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task The_pages_of_entries_send_as_many_commands_for_one_document_as_for_150()
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        app.Server.PreserveExecutionContext = true;
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        await StandInAsync(s, mayApprove: false, who: null, s.DocumentId).ConfigureAwait(true);
        using var commands = new CommandsOfRequest();
        var few = await MeasureAsync(documents: 1, entries: 1).ConfigureAwait(true);

        long[] added;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var templateId = await db.Documents.Where(d => d.Id == s.DocumentId).Select(d => d.TemplateId).SingleAsync().ConfigureAwait(true);
            var token = $"SC{Guid.NewGuid():N}"[..12].ToUpperInvariant();
            var documents = Enumerable.Range(1, 149)
                .Select(i => new Document(s.ProjectId, $"{token}_{Num(i)}", s.Owner.Id, DateTime.UtcNow, templateId)).ToList();
            db.Documents.AddRange(documents);
            await db.SaveChangesAsync().ConfigureAwait(true);
            added = [.. documents.Select(d => d.Id)];
        }

        await StandInAsync(s, mayApprove: true, who: null, added[..100]).ConfigureAwait(true);
        await StandInAsync(s, mayApprove: false, who: null, added[100..]).ConfigureAwait(true);
        var many = await MeasureAsync(documents: 150, entries: 3).ConfigureAwait(true);

        for (var i = 0; i < few.Count; i++)
        {
            commands.AssertSame(few[i], many[i]);
        }

        async Task<List<IReadOnlyList<string>>> MeasureAsync(int documents, int entries)
        {
            var all = new List<IReadOnlyList<string>>();
            foreach (var (client, page, list) in new[]
                     {
                         (owner, new Uri("/api/v1/me/stand-ins", UriKind.Relative), "forMe"),
                         (person, new Uri("/api/v1/me/stand-ins", UriKind.Relative), "byMe"),
                         (admin, Project(s, "stand-ins"), "items"),
                     })
            {
                // The first answer fills what is kept between requests.
                var answer = await JsonAsync(await client.GetAsync(page).ConfigureAwait(false), HttpStatusCode.OK, app).ConfigureAwait(false);
                Assert.Equal(entries, answer.GetProperty(list).GetArrayLength());
                if (client != person)
                {
                    Assert.All(
                        answer.GetProperty(list).EnumerateArray(), e => Assert.Equal(documents, e.GetProperty("ownerDocumentCount").GetInt32()));
                }

                all.Add(await commands.OfAsync(async () =>
                    Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(page).ConfigureAwait(false)).StatusCode)).ConfigureAwait(false));
            }

            return all;
        }
    }
}
