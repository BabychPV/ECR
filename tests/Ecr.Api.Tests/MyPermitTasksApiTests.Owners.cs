// tests/Ecr.Api.Tests/MyPermitTasksApiTests.Owners.cs
using System.Net.Http.Json;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F376: in projects where people work with their own documents, reminders follow the document's owner: in the list and in the number alike.</summary>
public sealed partial class MyPermitTasksApiTests
{
    /// <summary>
    /// Two owners, each with a document of the same project and template: each is reminded of the permits in their own rows and header. Who takes part in a
    /// document is not its owner; who sees all documents is told of all, as before. With an assignment a document stands for itself, without one for others.
    /// </summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("?counter=true", false)]
    [InlineData("?counter=true", true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F376")]
    public async Task Reminders_follow_the_owner_of_the_document(string query, bool somebodyTakesPart)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var (owner, colleague, _) = await kit.OwnersAsync().ConfigureAwait(true);
        var participant = await kit.OwnerAsync().ConfigureAwait(true);
        if (somebodyTakesPart)
        {
            await kit.ParticipantAsync(participant).ConfigureAwait(true);
        }

        var all = await kit.UserAsync(["Registry.View", "Registry.EditData", "Document.View", "Document.ViewAll"], project: true).ConfigureAwait(true);

        Assert.Equal([("ROW", 3), ("BOTH", 4), ("HEADER", 5)], (await kit.TasksAsync(owner, query).ConfigureAwait(true)).Tasks);
        Assert.Equal([("BOTH", 4), ("OTHER-ROW", 6), ("OTHER-HEADER", 7)], (await kit.TasksAsync(colleague, query).ConfigureAwait(true)).Tasks);
        Assert.Empty((await kit.TasksAsync(participant, query).ConfigureAwait(true)).Tasks);

        // Who sees all documents of all projects also sees what other tests have made.
        using var app = new EcrApiFactory(sql);
        using var client = await Kit.SignInAsync(app, all).ConfigureAwait(true);
        Assert.Equal(["ROW", "BOTH", "HEADER", "OTHER-ROW", "OTHER-HEADER"], await NumbersAsync(client, $"{query}{(query.Length == 0 ? '?' : '&')}limit=200", kit.TypeCode).ConfigureAwait(true));
    }

    /// <summary>The owner is told only of what their role lets them read, and only of months that are open.</summary>
    [Theory]
    [InlineData("sheet", "HEADER")]
    [InlineData("table", "HEADER")]
    [InlineData("column", "HEADER")]
    [InlineData("month", "NOW,HEADER")]
    [InlineData("registry", "")]
    [InlineData("closed", "NOW,HEADER")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F376")]
    public async Task An_owner_is_reminded_within_their_rights_and_of_open_months(string limit, string expected)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UseInRowAsync(await kit.PermitAsync("NOW", 3).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("BEFORE", 4).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInHeaderAsync(await kit.PermitAsync("HEADER", 5).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.ShowOwnDocumentsOnlyAsync().ConfigureAwait(true);
        var owner = await kit.LimitedUserAsync(limit).ConfigureAwait(true);
        await kit.GiveDocumentAsync(owner).ConfigureAwait(true);
        if (limit == "closed")
        {
            Assert.Equal([("NOW", 3), ("BEFORE", 4), ("HEADER", 5)], (await kit.TasksAsync(owner).ConfigureAwait(true)).Tasks);
            await kit.CloseMonthBeforeAsync().ConfigureAwait(true);
        }

        string[] names = [.. expected.Split(',', StringSplitOptions.RemoveEmptyEntries)];
        Assert.Equal(names, (await kit.TasksAsync(owner).ConfigureAwait(true)).Tasks.Select(t => t.Number));
        Assert.Equal(names, (await kit.TasksAsync(owner, "?counter=true").ConfigureAwait(true)).Tasks.Select(t => t.Number));
    }

    /// <summary>
    /// A document is handed over in the product while the places are kept. The former owner is not told of it from that moment, neither in the list nor in the
    /// number, also when they still take part in it; the new owner has it in the list at once, and in the number after the list. A third owner's number is
    /// not looked for again: their kept places name nobody else's document.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F376")]
    public async Task Reminders_go_with_a_document_that_is_handed_over(bool manyAsk, bool staysParticipant)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var (giver, third, kept) = await kit.OwnersAsync().ConfigureAwait(true);
        await kit.UseInRowOfAsync(kept, await kit.PermitAsync("STAYS", 8).ConfigureAwait(true)).ConfigureAwait(true);
        var taker = await kit.OwnerAsync().ConfigureAwait(true);
        if (staysParticipant)
        {
            await kit.ParticipantAsync(giver).ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var givers = await Kit.SignInAsync(app, giver).ConfigureAwait(true);
        using var takers = await Kit.SignInAsync(app, taker).ConfigureAwait(true);
        using var thirds = await Kit.SignInAsync(app, third).ConfigureAwait(true);
        if (manyAsk)
        {
            await Kit.ManyAskAsync(app).ConfigureAwait(true);
        }

        string[] ofThird = ["BOTH", "OTHER-ROW", "OTHER-HEADER"];
        string[] given = ["ROW", "BOTH", "HEADER"];
        string[] before = [.. given, "STAYS"];
        Assert.Equal(before, await NumbersAsync(givers, "?counter=true").ConfigureAwait(true));
        Assert.Equal(ofThird, await NumbersAsync(thirds, "?counter=true").ConfigureAwait(true));
        Assert.Empty(await NumbersAsync(takers, "?counter=true").ConfigureAwait(true));

        var takerId = await kit.UserIdAsync(taker).ConfigureAwait(true);
        using (var handed = await givers.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{kit.Document.DocumentId}/owner", UriKind.Relative), new { newOwnerUserId = takerId }).ConfigureAwait(true))
        {
            Assert.True(handed.IsSuccessStatusCode, $"{handed.StatusCode}: {await handed.Content.ReadAsStringAsync().ConfigureAwait(true)}");
        }

        var searches = 0;
        using (new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (command.CommandText.Contains("@place", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref searches);
            }

            return false;
        }))
        {
            Assert.Equal(ofThird, await NumbersAsync(thirds, "?counter=true").ConfigureAwait(true));
        }

        Assert.Equal(0, searches);
        Assert.Equal(["STAYS"], await NumbersAsync(givers, "?counter=true").ConfigureAwait(true));
        Assert.Equal(["STAYS"], await NumbersAsync(givers, string.Empty).ConfigureAwait(true));
        Assert.Equal(["STAYS"], await NumbersAsync(givers, "?counter=true").ConfigureAwait(true));

        Assert.Empty((await NumbersAsync(takers, "?counter=true").ConfigureAwait(true)).Except(given));
        Assert.Equal(given, await NumbersAsync(takers, string.Empty).ConfigureAwait(true));
        Assert.Equal(given, await NumbersAsync(takers, "?counter=true").ConfigureAwait(true));
    }

    /// <summary>
    /// The later document of an owner is handed over and the first one stays. The number of the former owner agrees with the list at once, also when it
    /// comes from the places that everybody shares, where the first document stands for both; the new owner's after their list.
    /// </summary>
    /// <remarks>The next number is not looked for again: the exact answer is kept.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F376")]
    public async Task Reminders_go_with_a_later_document_too(bool manyAsk, bool staysParticipant)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var (giver, _, later) = await kit.OwnersAsync().ConfigureAwait(true);
        await kit.UseInRowOfAsync(later, await kit.PermitAsync("GOES", 8).ConfigureAwait(true)).ConfigureAwait(true);
        var taker = await kit.OwnerAsync().ConfigureAwait(true);
        var document = await kit.DocumentOfAsync(later).ConfigureAwait(true);
        Assert.True(document > kit.Document.DocumentId);
        if (staysParticipant)
        {
            await kit.ParticipantAsync(giver).ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var givers = await Kit.SignInAsync(app, giver).ConfigureAwait(true);
        using var takers = await Kit.SignInAsync(app, taker).ConfigureAwait(true);
        if (manyAsk)
        {
            await Kit.ManyAskAsync(app).ConfigureAwait(true);
        }

        string[] stays = ["ROW", "BOTH", "HEADER"];
        string[] before = [.. stays, "GOES"];
        Assert.Equal(before, await NumbersAsync(givers, "?counter=true").ConfigureAwait(true));
        Assert.Empty(await NumbersAsync(takers, "?counter=true").ConfigureAwait(true));

        var takerId = await kit.UserIdAsync(taker).ConfigureAwait(true);
        using (var handed = await givers.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{document}/owner", UriKind.Relative), new { newOwnerUserId = takerId }).ConfigureAwait(true))
        {
            Assert.True(handed.IsSuccessStatusCode, $"{handed.StatusCode}: {await handed.Content.ReadAsStringAsync().ConfigureAwait(true)}");
        }

        Assert.Equal(stays, await NumbersAsync(givers, "?counter=true").ConfigureAwait(true));
        var searches = 0;
        using (new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (command.CommandText.Contains("@place", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref searches);
            }

            return false;
        }))
        {
            Assert.Equal(stays, await NumbersAsync(givers, "?counter=true").ConfigureAwait(true));
        }

        Assert.Equal(0, searches);
        Assert.Equal(stays, await NumbersAsync(givers, string.Empty).ConfigureAwait(true));

        Assert.Empty((await NumbersAsync(takers, "?counter=true").ConfigureAwait(true)).Except(["GOES"]));
        Assert.Equal(["GOES"], await NumbersAsync(takers, string.Empty).ConfigureAwait(true));
        Assert.Equal(["GOES"], await NumbersAsync(takers, "?counter=true").ConfigureAwait(true));
    }

    internal sealed partial class Kit
    {
        private static readonly string[] OwnerPermissions = ["Registry.View", "Registry.EditData", "Document.View"];

        /// <summary>Maintains the permits, and may have documents of the project.</summary>
        public async Task<string> OwnerAsync()
        {
            var name = await UserAsync(OwnerPermissions, project: true).ConfigureAwait(false);
            await RunAsync($"""
                UPDATE g SET [Level] = {(byte)GrantLevel.Write}
                  FROM sec.ResourceGrant AS g JOIN sec.RoleAssignment AS a ON a.RoleId = g.RoleId JOIN sec.[User] AS u ON u.Id = a.UserId
                 WHERE u.UserName = {name} AND g.ResourceKind = {(byte)ResourceKind.Project}
                """).ConfigureAwait(false);
            return name;
        }

        /// <summary>
        /// The list of the editor when the same documents are their own and the project shows only own documents: another statement finds these places. ⛔ Every
        /// test of the list also proves that this answer is the same.
        /// </summary>
        private async Task<string> AsOwnerAsync(HttpClient client, string query)
        {
            var editor = await UserIdAsync(Editor).ConfigureAwait(false);
            await using var db = _sql.CreateContext();
            var before = await db.Projects.AsNoTracking().Where(p => p.Id == Document.ProjectId).Select(p => p.DocumentAccessMode).SingleAsync().ConfigureAwait(false);
            var former = await db.Documents.Where(d => d.ProjectId == Document.ProjectId).Select(d => d.CreatedByUserId).Distinct().SingleAsync().ConfigureAwait(false);
            await RunAsync($"""
                UPDATE doc.Document SET CreatedByUserId = {editor} WHERE ProjectId = {Document.ProjectId};
                UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.OwnerScoped} WHERE Id = {Document.ProjectId};
                """).ConfigureAwait(false);
            try
            {
                return await client.GetStringAsync(new Uri(Route + query, UriKind.Relative)).ConfigureAwait(false);
            }
            finally
            {
                await RunAsync($"""
                    UPDATE doc.Document SET CreatedByUserId = {former} WHERE ProjectId = {Document.ProjectId};
                    UPDATE doc.Project SET DocumentAccessMode = {(byte)before} WHERE Id = {Document.ProjectId};
                    """).ConfigureAwait(false);
            }
        }

        /// <summary>So many more documents of the same owner, each with a permit of its own in the header.</summary>
        public Task OwnMoreAsync(int documents)
            => RunAsync($"""
                DECLARE @n TABLE (N int NOT NULL PRIMARY KEY);
                INSERT @n (N) SELECT TOP ({documents}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_columns;
                INSERT dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidFrom, ValidTo, CreatedAt, CreatedByUserId)
                SELECT {_ids.Registry}, CONCAT(N'MORE', n.N), e.DisplayL10n, e.ValidFrom, e.ValidTo, e.CreatedAt, e.CreatedByUserId
                  FROM @n AS n CROSS JOIN (SELECT TOP (1) * FROM dic.RegistryEntry WHERE RegistryDefId = {_ids.Registry} ORDER BY Id) AS e;
                INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                SELECT d.ProjectId, CONCAT(LEFT(d.BusinessKey, 40), N'-M', n.N), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
                  FROM doc.Document AS d CROSS JOIN @n AS n WHERE d.Id = {Document.DocumentId};
                INSERT doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId)
                SELECT d.Id, {_ids.HeaderField}, e.Id
                  FROM @n AS n
                  JOIN dic.RegistryEntry AS e ON e.RegistryDefId = {_ids.Registry} AND e.Code = CONCAT(N'MORE', n.N)
                  JOIN doc.Document AS d ON d.ProjectId = {Document.ProjectId} AND d.BusinessKey LIKE CONCAT(N'%-M', n.N);
                """);

        /// <summary>The last document of the project belongs to the editor from now on.</summary>
        public async Task HandOverLastAsync()
        {
            var editor = await UserIdAsync(Editor).ConfigureAwait(false);
            await RunAsync($"""
                UPDATE doc.Document SET CreatedByUserId = {editor} WHERE Id = (SELECT MAX(Id) FROM doc.Document WHERE ProjectId = {Document.ProjectId})
                """).ConfigureAwait(false);
        }

        /// <summary>The document of a table.</summary>
        public async Task<long> DocumentOfAsync(long table)
        {
            await using var db = _sql.CreateContext();
            return await db.TableInstances.Where(i => i.Id == table).Select(i => i.DocumentId).SingleAsync().ConfigureAwait(false);
        }

        public async Task<int> UserIdAsync(string name)
        {
            await using var db = _sql.CreateContext();
            return await db.Users.Where(u => u.UserName == name).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Own documents only, and two owners: the document of the kit with ROW, BOTH and HEADER; a colleague's with BOTH, OTHER-ROW and OTHER-HEADER. The
        /// first owner has one more document, empty: its table is returned.
        /// </summary>
        public async Task<(string Owner, string Colleague, long Empty)> OwnersAsync()
        {
            var (owner, colleague) = (await OwnerAsync().ConfigureAwait(false), await OwnerAsync().ConfigureAwait(false));
            var both = await PermitAsync("BOTH", 4).ConfigureAwait(false);
            await UseInRowAsync(await PermitAsync("ROW", 3).ConfigureAwait(false)).ConfigureAwait(false);
            await UseInRowBeforeAsync(both).ConfigureAwait(false);
            await UseInHeaderAsync(await PermitAsync("HEADER", 5).ConfigureAwait(false)).ConfigureAwait(false);
            await GiveDocumentAsync(owner).ConfigureAwait(false);
            var empty = await OtherDocumentAsync().ConfigureAwait(false);
            foreach (var permit in new[] { both, await PermitAsync("OTHER-ROW", 6).ConfigureAwait(false) })
            {
                var table = await OtherDocumentAsync().ConfigureAwait(false);
                await UseInRowOfAsync(table, permit).ConfigureAwait(false);
                await RunAsync($"""
                    UPDATE d SET CreatedByUserId = (SELECT Id FROM sec.[User] WHERE UserName = {colleague})
                      FROM doc.Document AS d JOIN doc.TableInstance AS i ON i.DocumentId = d.Id WHERE i.Id = {table}
                    """).ConfigureAwait(false);
                if (permit != both)
                {
                    var header = await PermitAsync("OTHER-HEADER", 7).ConfigureAwait(false);
                    await RunAsync($"""
                        INSERT doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId)
                        SELECT DocumentId, {_ids.HeaderField}, {header} FROM doc.TableInstance WHERE Id = {table}
                        """).ConfigureAwait(false);
                }
            }

            await ShowOwnDocumentsOnlyAsync().ConfigureAwait(false);
            return (owner, colleague, empty);
        }
    }
}
