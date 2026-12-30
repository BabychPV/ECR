// tests/Ecr.Api.Tests/MyPermitTasksApiTests.Counter.cs
using System.Data.Common;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F352: the button asks for its number on every page of everybody. A search takes a few places of a permit and looks at the others only when these do not
/// answer; people who ask for the number share the places found, never the answer.
/// </summary>
public sealed partial class MyPermitTasksApiTests
{
    /// <summary>More places than the first look takes, and the one that counts is behind them.</summary>
    private const int Many = 12;

    [Theory]
    [InlineData("")]
    [InlineData("?counter=true")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F352")]
    public async Task A_place_behind_many_that_went_on_to_another_permit_is_found(string query)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var next = await kit.PermitAsync("NEXT", 400).ConfigureAwait(true);
        var permit = await kit.PermitAsync("BEHIND", 5).ConfigureAwait(true);
        for (var i = 0; i < Many; i++)
        {
            await kit.FollowInRowAsync(await kit.UseInRowAsync(permit).ConfigureAwait(true), next, 5).ConfigureAwait(true);
        }

        await kit.UsedAsync("LATER", 7).ConfigureAwait(true);
        Assert.Equal([("LATER", 7)], (await kit.TasksAsync(kit.Editor, query).ConfigureAwait(true)).Tasks);

        await kit.UseInRowBeforeAsync(permit).ConfigureAwait(true);
        Assert.Equal([("BEHIND", 5), ("LATER", 7)], (await kit.TasksAsync(kit.Editor, query).ConfigureAwait(true)).Tasks);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?counter=true")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F352")]
    public async Task A_place_behind_many_that_the_reader_may_not_see_is_found(string query)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var permit = await kit.PermitAsync("BEHIND", 5).ConfigureAwait(true);
        for (var i = 0; i < Many; i++)
        {
            await kit.UseInRowAsync(permit).ConfigureAwait(true);
        }

        var reader = await kit.LimitedUserAsync("column").ConfigureAwait(true);
        Assert.Empty((await kit.TasksAsync(reader, query).ConfigureAwait(true)).Tasks);

        await kit.UseInOtherColumnBeforeAsync(permit).ConfigureAwait(true);
        Assert.Equal([("BEHIND", 5)], (await kit.TasksAsync(reader, query).ConfigureAwait(true)).Tasks);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F352")]
    public async Task A_hundred_requests_of_ten_people_are_one_search()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("P-1", 3).ConfigureAwait(true);
        await kit.UsedAsync("P-2", 4).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var people = new List<HttpClient>();
        try
        {
            for (var i = 0; i < 10; i++)
            {
                var name = await kit.UserAsync(["Registry.View", "Registry.EditData", "Document.View"], project: true).ConfigureAwait(true);
                people.Add(await Kit.SignInAsync(app, name).ConfigureAwait(true));
            }

            var searches = 0;
            bool Count(DbCommand command)
            {
                if (command.CommandText.Contains("@place", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref searches);
                }

                return false;
            }

            using (new SqlClientCommandCounter(new CommandTally(), Count))
            {
                var answers = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => NumbersAsync(people[i % 10], "?counter=true"))).ConfigureAwait(true);
                Assert.All(answers, a => Assert.Equal(["P-1", "P-2"], a));
                Assert.Equal(1, Volatile.Read(ref searches));

                // The list itself is asked anew.
                await NumbersAsync(people[0], string.Empty).ConfigureAwait(true);
                Assert.Equal(2, Volatile.Read(ref searches));
            }
        }
        finally
        {
            people.ForEach(p => p.Dispose());
        }
    }

    /// <summary>Somebody who sees all has asked before; the kept places give nobody else more than they may see.</summary>
    [Theory]
    [InlineData("column")]
    [InlineData("registry")]
    [InlineData("project")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F352")]
    public async Task The_kept_places_do_not_count_for_who_may_not_see_them(string limit)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("P-1", 3).ConfigureAwait(true);
        var name = limit == "project"
            ? await kit.UserAsync(["Registry.View", "Registry.EditData", "Document.View"], project: false).ConfigureAwait(true)
            : await kit.LimitedUserAsync(limit).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var editor = await Kit.SignInAsync(app, kit.Editor).ConfigureAwait(true);
        using var reader = await Kit.SignInAsync(app, name).ConfigureAwait(true);

        Assert.Equal(["P-1"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));
        Assert.Empty(await NumbersAsync(reader, "?counter=true").ConfigureAwait(true));
        Assert.Equal(["P-1"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));
    }

    /// <summary>
    /// F354: one search for everybody, and each reader gets from it exactly their own list: by the same rights as the list itself, also who takes part in one
    /// document, whose project shows only own documents, or who sees nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F354")]
    public async Task One_search_for_everybody_gives_each_reader_exactly_their_own_list(bool ownDocumentsOnly)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UseInRowAsync(await kit.PermitAsync("NOW", 4).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("BEFORE", 5).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInOtherColumnBeforeAsync(await kit.PermitAsync("OTHER-COLUMN", 6).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInHeaderAsync(await kit.PermitAsync("HEADER", 7).ConfigureAwait(true)).ConfigureAwait(true);
        string[] all = ["NOW", "BEFORE", "OTHER-COLUMN", "HEADER"];
        string[] permissions = ["Registry.View", "Registry.EditData", "Document.View"];
        var readers = new Dictionary<string, (string Name, string[] Sees)>
        {
            ["everything"] = (kit.Editor, all),
            ["no sheet"] = (await kit.LimitedUserAsync("sheet").ConfigureAwait(true), ["HEADER"]),
            ["no table"] = (await kit.LimitedUserAsync("table").ConfigureAwait(true), ["HEADER"]),
            ["no column"] = (await kit.LimitedUserAsync("column").ConfigureAwait(true), ["OTHER-COLUMN", "HEADER"]),
            ["one month"] = (await kit.LimitedUserAsync("month").ConfigureAwait(true), ["NOW", "HEADER"]),
            ["no permits of the type"] = (await kit.LimitedUserAsync("registry").ConfigureAwait(true), []),
            ["no project"] = (await kit.UserAsync(permissions, project: false).ConfigureAwait(true), []),
            ["all documents"] = (await kit.UserAsync([.. permissions, "Document.ViewAll"], project: true).ConfigureAwait(true), all),
            ["takes part"] = (await kit.ParticipantAsync(await kit.LimitedUserAsync("month").ConfigureAwait(true)).ConfigureAwait(true), all),
        };
        if (ownDocumentsOnly)
        {
            await kit.ShowOwnDocumentsOnlyAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        await Kit.ManyAskAsync(app).ConfigureAwait(true);
        var searches = 0;
        bool Count(DbCommand command)
        {
            if (command.CommandText.Contains("@place", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref searches);
            }

            return false;
        }

        var shared = new Dictionary<string, string[]>();
        var exact = new Dictionary<string, string[]>();
        foreach (var (kind, (name, _)) in readers)
        {
            using var client = await Kit.SignInAsync(app, name).ConfigureAwait(true);
            using (new SqlClientCommandCounter(new CommandTally(), Count))
            {
                shared[kind] = await NumbersAsync(client, "?counter=true&limit=200", kit.TypeCode).ConfigureAwait(true);
            }
        }

        // After all of them: an exact list is kept for its set of projects, and the next reader of that set would be answered by it.
        foreach (var (kind, (name, _)) in readers)
        {
            using var client = await Kit.SignInAsync(app, name).ConfigureAwait(true);
            exact[kind] = await NumbersAsync(client, "?limit=200", kit.TypeCode).ConfigureAwait(true);
        }

        Assert.Equal(1, searches);
        Assert.All(readers.Keys, kind => Assert.True(
            exact[kind].SequenceEqual(shared[kind]), $"{kind}: the list is [{string.Join(", ", exact[kind])}], from the shared places [{string.Join(", ", shared[kind])}]"));
        if (ownDocumentsOnly)
        {
            Assert.Equal(all, shared["all documents"]);
            Assert.Empty(shared["everything"]);
            Assert.Empty(shared["no project"]);
        }
        else
        {
            Assert.All(readers, r => Assert.True(
                r.Value.Sees.SequenceEqual(shared[r.Key]), $"{r.Key}: expected [{string.Join(", ", r.Value.Sees)}], got [{string.Join(", ", shared[r.Key])}]"));
        }
    }

    /// <summary>
    /// The document that stands for others changes hands, or somebody begins to take part in it, while the places are kept: the new reader of this one
    /// document is not told of the permits in the others: the number never says more than the list.
    /// </summary>
    [Theory]
    [InlineData("owner")]
    [InlineData("takes part")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F354")]
    public async Task Who_is_given_one_document_is_not_told_of_permits_in_the_others(string how)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var other = await kit.OtherDocumentAsync().ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("MINE", 4).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInRowOfAsync(other, await kit.PermitAsync("NOT-MINE", 5).ConfigureAwait(true)).ConfigureAwait(true);
        if (how == "owner")
        {
            await kit.ShowOwnDocumentsOnlyAsync().ConfigureAwait(true);
        }

        // Both permits stand in the month before. An owner reads the months of their role; for who takes part that role opens only the current one.
        var reader = await kit.LimitedUserAsync(how == "owner" ? "nothing" : "month").ConfigureAwait(true);
        var all = await kit.UserAsync(["Registry.View", "Registry.EditData", "Document.View", "Document.ViewAll"], project: true).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        await Kit.ManyAskAsync(app).ConfigureAwait(true);
        using (var everybody = await Kit.SignInAsync(app, all).ConfigureAwait(true))
        {
            Assert.Equal(["MINE", "NOT-MINE"], await NumbersAsync(everybody, "?counter=true&limit=200", kit.TypeCode).ConfigureAwait(true));
        }

        if (how == "owner")
        {
            await kit.GiveDocumentAsync(reader).ConfigureAwait(true);
        }
        else
        {
            await kit.ParticipantAsync(reader).ConfigureAwait(true);
        }

        using var client = await Kit.SignInAsync(app, reader).ConfigureAwait(true);
        var number = await NumbersAsync(client, "?counter=true&limit=200", kit.TypeCode).ConfigureAwait(true);
        var exact = await NumbersAsync(client, "?limit=200", kit.TypeCode).ConfigureAwait(true);

        // The list does not ask about projects that show only own documents, so their owners are told of nothing.
        // The number may still lack what the list has: the places were found before the reader was given the document. It never says more.
        Assert.Equal(how == "owner" ? [] : ["MINE"], exact);
        Assert.Empty(number.Except(exact));
    }

    /// <summary>A right that is taken away while the places are kept closes them at once, whether they were found for this reader or for everybody.</summary>
    [Theory]
    [InlineData("sheet", false)]
    [InlineData("sheet", true)]
    [InlineData("table", false)]
    [InlineData("table", true)]
    [InlineData("column", false)]
    [InlineData("column", true)]
    [InlineData("month", false)]
    [InlineData("month", true)]
    [InlineData("registry", false)]
    [InlineData("registry", true)]
    [InlineData("project", false)]
    [InlineData("project", true)]
    [InlineData("documents", false)]
    [InlineData("documents", true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F354")]
    public async Task A_right_taken_away_while_the_places_are_kept_closes_them_at_once(string right, bool manyAsk)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UseInRowAsync(await kit.PermitAsync("NOW", 4).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("BEFORE", 5).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInOtherColumnBeforeAsync(await kit.PermitAsync("OTHER-COLUMN", 6).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInHeaderAsync(await kit.PermitAsync("HEADER", 7).ConfigureAwait(true)).ConfigureAwait(true);
        string[] left = right switch
        {
            "sheet" or "table" => ["HEADER"],
            "column" => ["OTHER-COLUMN", "HEADER"],
            "month" => ["NOW", "HEADER"],
            _ => [],
        };

        await ClosedAtOnceAsync(
            await kit.LimitedUserAsync("nothing").ConfigureAwait(true), manyAsk, ["NOW", "BEFORE", "OTHER-COLUMN", "HEADER"], reader => kit.TakeAwayAsync(reader, right), left).ConfigureAwait(true);
    }

    /// <summary>The same for who sees a month only because they take part in the document: the assignment ends, or goes to another sheet.</summary>
    [Theory]
    [InlineData("ended", false)]
    [InlineData("ended", true)]
    [InlineData("other sheet", false)]
    [InlineData("other sheet", true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F354")]
    public async Task An_assignment_changed_while_the_places_are_kept_closes_them_at_once(string change, bool manyAsk)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UseInRowAsync(await kit.PermitAsync("NOW", 4).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("BEFORE", 5).ConfigureAwait(true)).ConfigureAwait(true);
        var reader = await kit.ParticipantAsync(await kit.LimitedUserAsync("month").ConfigureAwait(true)).ConfigureAwait(true);

        await ClosedAtOnceAsync(reader, manyAsk, ["NOW", "BEFORE"], _ => kit.ChangeAssignmentAsync(change), ["NOW"]).ConfigureAwait(true);
    }

    private async Task ClosedAtOnceAsync(string reader, bool manyAsk, string[] before, Func<string, Task> change, string[] after)
    {
        using var app = new EcrApiFactory(sql);
        using var client = await Kit.SignInAsync(app, reader).ConfigureAwait(true);
        if (manyAsk)
        {
            await Kit.ManyAskAsync(app).ConfigureAwait(true);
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
            Assert.Equal(before, await NumbersAsync(client, "?counter=true").ConfigureAwait(true));
            await change(reader).ConfigureAwait(true);
            Assert.Equal(after, await NumbersAsync(client, "?counter=true").ConfigureAwait(true));
        }

        // The second answer came from the kept places. The look of one reader names their projects and registries: those are another question.
        Assert.InRange(searches, 1, manyAsk ? 1 : 2);
        Assert.Equal(after, await NumbersAsync(client, string.Empty).ConfigureAwait(true));
    }

    /// <summary>
    /// A change in a document may take five minutes to reach the number, unless somebody looks at the list. After a permit was saved the old number serves one
    /// more minute (the clock of that is in <c>PermitTaskPlacesCacheTests</c>): who saved it asks for the list.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F354")]
    public async Task The_number_is_new_after_a_look_at_the_list_and_a_little_later_after_a_permit_was_saved(bool manyAsk)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("P-1", 3).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var editor = await Kit.SignInAsync(app, kit.Editor).ConfigureAwait(true);
        if (manyAsk)
        {
            await Kit.ManyAskAsync(app).ConfigureAwait(true);
        }

        Assert.Equal(["P-1"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));

        await kit.UsedAsync("P-2", 4).ConfigureAwait(true);
        Assert.Equal(["P-1"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));
        Assert.Equal(["P-1", "P-2"], await NumbersAsync(editor, string.Empty).ConfigureAwait(true));

        Assert.Equal(["P-1", "P-2"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));

        await kit.UsedAsync("P-3", 5).ConfigureAwait(true);
        await kit.SavedAsync().ConfigureAwait(true);
        Assert.Equal(["P-1", "P-2"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));
        Assert.Equal(["P-1", "P-2", "P-3"], await NumbersAsync(editor, string.Empty).ConfigureAwait(true));
        Assert.Equal(["P-1", "P-2", "P-3"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));
    }

    /// <summary>The numbers in the order of the answer; of one type only when it is named: who sees all documents also sees what other tests have made.</summary>
    private static async Task<string[]> NumbersAsync(HttpClient client, string query, string? ofType = null)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(new Uri(Route + query, UriKind.Relative)).ConfigureAwait(false);
        return [.. body.GetProperty("items").EnumerateArray()
            .Where(i => ofType is null || i.GetProperty("typeCode").GetString() == ofType)
            .Select(i => i.GetProperty("number").GetString()!)];
    }

    internal sealed partial class Kit
    {
        /// <summary>The permit in the first column of the template, in a row of the month before.</summary>
        public async Task UseInOtherColumnBeforeAsync(long permit)
        {
            await using var db = _sql.CreateContext();
            var (period, key, column) = (_before.PeriodKey.Value, _keys[_row++], Document.ColumnDefIds[0]);
            await db.Database.ExecuteSqlAsync(
                $"""
                 DECLARE @row bigint = (SELECT Id FROM doc.TableRow WHERE PeriodKey = {period} AND TableInstanceId = {_before.TableInstanceId} AND RowKey = {key});
                 DELETE FROM doc.CellValue WHERE PeriodKey = {period} AND TableRowId = @row AND ColumnDefId = {column};
                 INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId)
                 VALUES ({period}, @row, {column}, {Document.TableDefId}, {permit});
                 """).ConfigureAwait(false);
        }

        /// <summary>The reader gets the sheet of the document to read, in every month, from somebody who manages the project.</summary>
        public async Task<string> ParticipantAsync(string reader)
        {
            var manager = await UserAsync(["Document.View", "Document.ViewAll"], project: false).ConfigureAwait(false);
            await using var db = _sql.CreateContext();
            var ids = await db.Users.Where(u => u.UserName == manager || u.UserName == reader).ToDictionaryAsync(u => u.UserName, u => u.Id).ConfigureAwait(false);
            var managerId = ids[manager];
            var role = await db.RoleAssignments.Where(a => a.UserId == managerId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
            db.ResourceGrants.Add(new ResourceGrant(role, ResourceKind.Project, Document.ProjectId, GrantLevel.Manage));
            var sheet = await db.SheetDefs.SingleAsync(s => s.Id == Document.SheetDefId).ConfigureAwait(false);
            var assignment = new EditAssignment(
                Document.DocumentId, EditAssignmentSlice.Create(sheet.Code, null, null, null), isExclusive: false, managerId, Guid.NewGuid(), managerId,
                DateTime.UtcNow, level: GrantLevel.Read);
            assignment.AddRecipient(ids[reader], managerId, DateTime.UtcNow);
            db.EditAssignments.Add(assignment);
            await db.SaveChangesAsync().ConfigureAwait(false);
            return reader;
        }

        /// <summary>One more role closes a resource; the role that opens the documents is narrowed to the current month, or goes.</summary>
        public async Task TakeAwayAsync(string reader, string right)
        {
            await using var db = _sql.CreateContext();
            var userId = await db.Users.Where(u => u.UserName == reader).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
            if (right is "month" or "documents")
            {
                var opens = await db.RoleAssignments.Where(a => a.UserId == userId).OrderByDescending(a => a.Id).Select(a => a.Id).FirstAsync().ConfigureAwait(false);
                var scope = RoleAssignmentScope.Create([Document.ProjectId], null, Document.PeriodKey, null).ToJson();
                await (right == "month"
                    ? RunAsync($"UPDATE sec.RoleAssignment SET ScopeJson = {scope} WHERE Id = {opens}")
                    : RunAsync($"DELETE FROM sec.RoleAssignment WHERE Id = {opens}")).ConfigureAwait(false);
                return;
            }

            var (kind, id) = right switch
            {
                "sheet" => (ResourceKind.Sheet, Document.SheetDefId),
                "table" => (ResourceKind.Table, Document.TableDefId),
                "column" => (ResourceKind.Column, _ids.Column),
                "registry" => (ResourceKind.Registry, _ids.Registry),
                _ => (ResourceKind.Project, Document.ProjectId),
            };
            var role = new Role(EcrCode.Create($"MTD_{Guid.NewGuid():N}"), Text("Closed"));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.ResourceGrants.Add(new ResourceGrant(role.Id, kind, id, GrantLevel.Read, isDeny: true));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, userId, null));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        public Task ChangeAssignmentAsync(string change)
            => change == "ended"
                ? RunAsync($"""
                    DELETE r FROM doc.EditAssignmentRecipient AS r JOIN doc.EditAssignment AS a ON a.Id = r.AssignmentId WHERE a.DocumentId = {Document.DocumentId};
                    DELETE FROM doc.EditAssignment WHERE DocumentId = {Document.DocumentId};
                    """)
                : RunAsync($"UPDATE doc.EditAssignment SET SheetCode = N'ELSEWHERE', SliceKey = REPLACE(SliceKey, SheetCode, N'ELSEWHERE') WHERE DocumentId = {Document.DocumentId}");

        /// <summary>A second document of the same project, template and owner, with one row in the month before: its table.</summary>
        public async Task<long> OtherDocumentAsync()
        {
            await using var db = _sql.CreateContext();
            var first = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == Document.DocumentId).ConfigureAwait(false);
            var other = new Document(first.ProjectId, $"OTHER-{Guid.NewGuid():N}"[..20], first.CreatedByUserId, DateTime.UtcNow, first.TemplateId);
            db.Documents.Add(other);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var loader = new BulkCellLoader(_sql.ConnectionString, 1000);
            var table = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
            var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
            db.TableInstances.Add(new TableInstance(_before.PeriodKey, table, other.Id, Document.TableDefId, DateTime.UtcNow));
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.TableRows.Add(new TableRow(_before.PeriodKey, row, table, RowKey.Create("ONLY"), 1, DateTime.UtcNow));
            await db.SaveChangesAsync().ConfigureAwait(false);
            return table;
        }

        public Task<string> UseInRowOfAsync(long table, long permit) => CellAsync(_before.PeriodKey.Value, table, permit, "ONLY", false);

        public Task GiveDocumentAsync(string owner)
            => RunAsync($"UPDATE doc.Document SET CreatedByUserId = (SELECT Id FROM sec.[User] WHERE UserName = {owner}) WHERE Id = {Document.DocumentId}");

        public Task ShowOwnDocumentsOnlyAsync()
            => RunAsync($"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.OwnerScoped} WHERE Id = {Document.ProjectId}");

        /// <summary>What every handler that saves a permit does to its registry.</summary>
        public async Task SavedAsync()
        {
            await using var db = _sql.CreateContext();
            (await db.RegistryDefs.SingleAsync(r => r.Id == _ids.Registry).ConfigureAwait(false)).BumpDataRevision();
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }
}
