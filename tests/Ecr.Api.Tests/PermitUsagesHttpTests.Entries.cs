using System.Globalization;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A permit is an entry of a registry: "Where used" of the entry names the documents in which the reader finds the permit.</summary>
public sealed partial class PermitUsagesHttpTests
{
    /// <summary>By sheet, table, column and month, live and with the month before in the archive. The permits stand as in the test of the numbers of a permit.</summary>
    [Theory]
    [InlineData("sheet", 0, 0)]
    [InlineData("table", 0, 0)]
    [InlineData("column", 0, 0)]
    [InlineData("period", 1, 0)]
    [InlineData("elsewhere", 1, 1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task The_documents_of_an_entry_are_those_of_its_shown_places(string limits, int thisMonth, int monthBefore)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await UseInMonthBeforeAsync(s).ConfigureAwait(true);
        var reader = await RestrictedReaderAsync(s, limits).ConfigureAwait(true);
        await MayAskForEntriesAsync(s.Writer, reader).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var writer = await SignedInAsync(app, s.Writer).ConfigureAwait(true);
        using var limited = await SignedInAsync(app, reader).ConfigureAwait(true);

        await AssertAllNumbersAsync(writer, app, s, Numbers(s, 1, 1, 1)).ConfigureAwait(true);
        await AssertAllNumbersAsync(limited, app, s, Numbers(s, 1, thisMonth, monthBefore)).ConfigureAwait(true);
        try
        {
            await ArchiveMonthBeforeAsync(s).ConfigureAwait(true);
            await AssertAllNumbersAsync(writer, app, s, Numbers(s, 1, 1, 1)).ConfigureAwait(true);
            await AssertAllNumbersAsync(limited, app, s, Numbers(s, 1, thisMonth, monthBefore)).ConfigureAwait(true);
        }
        finally
        {
            await RemoveFromArchiveAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The third permit is only in the history of a row, on the column of version 2; its months are on version 1.</summary>
    [Theory]
    [InlineData("nothing", false)]
    [InlineData("column", false)]
    [InlineData("table", false)]
    [InlineData("nothing", true)]
    [InlineData("column", true)]
    [InlineData("table", true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task The_documents_of_an_entry_follow_the_history_by_the_column_of_each_month(string renamed, bool closedNow)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var reader = await RestrictedReaderAsync(s, "column").ConfigureAwait(true);
        await MayAskForEntriesAsync(s.Writer, reader).ConfigureAwait(true);
        var columnNow = await MoveFromNextMonthAsync(s, renamed).ConfigureAwait(true);
        if (closedNow)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE sec.ResourceGrant SET ResourceId = {columnNow} WHERE ResourceId = {s.PermitColumnId} AND ResourceKind = {(byte)ResourceKind.Column} AND IsDeny = 1").ConfigureAwait(true));
        }

        using var app = new EcrApiFactory(sql);
        using var writer = await SignedInAsync(app, s.Writer).ConfigureAwait(true);
        using var limited = await SignedInAsync(app, reader).ConfigureAwait(true);

        Assert.Equal(1, (await EntriesAsync(writer, app, s).ConfigureAwait(true))[s.Unused]);
        var seen = await EntriesAsync(limited, app, s).ConfigureAwait(true);
        Assert.Equal((closedNow ? 1 : 0, 1), (seen[s.Unused], seen[s.Active])); // the first permit also stands in the header
    }

    /// <summary>
    /// A project whose documents belong to their owners, and a reader somebody has let into one document: their places are asked for one by one like those
    /// of a reader with limits, and the numbers are those of what they see.
    /// </summary>
    /// <param name="reader">
    /// <c>owners</c> - the project is of owners, and the reader is none; <c>all</c> - the same, and the reader may see all of its documents;
    /// <c>participant</c> - may read the project and was let into the document; <c>invited</c> - only was let into it: such a document is not counted.
    /// </param>
    /// <param name="expected">Documents of each permit.</param>
    [Theory]
    [InlineData("owners", 0)]
    [InlineData("all", 1)]
    [InlineData("participant", 1)]
    [InlineData("invited", 0)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task The_numbers_hold_for_a_project_of_owners_and_for_a_participant(string reader, int expected)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await UseInMonthBeforeAsync(s).ConfigureAwait(true);
        var name = await RestrictedReaderAsync(s, "nothing").ConfigureAwait(true);
        await MayAskForEntriesAsync(name).ConfigureAwait(true);
        try
        {
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                var user = await db.Users.Where(u => u.UserName == name).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
                var role = await db.RoleAssignments
                    .Where(a => a.UserId == user && db.ResourceGrants.Any(g => g.RoleId == a.RoleId))
                    .Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
                if (reader is "owners" or "all")
                {
                    await db.Database.ExecuteSqlAsync(
                        $"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.OwnerScoped} WHERE Id = {s.Document.ProjectId}").ConfigureAwait(true);
                }
                else
                {
                    var now = DateTime.UtcNow;
                    var assignment = new EditAssignment(
                        s.Document.DocumentId,
                        EditAssignmentSlice.Create(s.SheetCode, tableCode: null, monthNumber: null, periodKey: null),
                        isExclusive: false, delegatedByUserId: s.WriterId, handoffId: Guid.NewGuid(), createdByUserId: s.WriterId, utcNow: now,
                        level: GrantLevel.Read);
                    assignment.AddRecipient(user, s.WriterId, now);
                    new Ecr.Infrastructure.Persistence.EditAssignmentStore(db).Add(assignment);
                }

                if (reader == "all")
                {
                    db.RolePermissions.Add(new RolePermission(role, "Document.ViewAll"));
                }

                await db.SaveChangesAsync().ConfigureAwait(true);
                if (reader == "invited")
                {
                    await db.ResourceGrants.Where(g => g.RoleId == role).ExecuteDeleteAsync().ConfigureAwait(true);
                }
            }

            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, name).ConfigureAwait(true);
            await AssertAllNumbersAsync(client, app, s, Numbers(s, expected, expected, expected)).ConfigureAwait(true);
        }
        finally
        {
            // One such project anywhere gives limits to every reader of the database.
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.Legacy} WHERE Id = {s.Document.ProjectId}").ConfigureAwait(true);
        }
    }

    /// <summary>One type on the page or twenty: the same number of commands.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task The_list_of_types_asks_as_often_for_one_type_as_for_many(bool withLimits)
    {
        const int more = 20;
        var s = await ArrangeAsync(rows: 3 + more).ConfigureAwait(true);
        await UseMoreTypesAsync(s, more).ConfigureAwait(true);
        var reader = withLimits ? await RestrictedReaderAsync(s, "period").ConfigureAwait(true) : s.Writer;
        using var app = PagedOpenLoadKit.NewHost(sql);
        using var client = await SignedInAsync(app, reader).ConfigureAwait(true);

        // From the second type on: a permit of the first one stands in the header, and no limits are asked for that.
        var list = $"/api/v1/permit-types?q={s.TypeCode}&cursor={s.TypeCode}&limit=";
        var one = await CommandsAsync(app, client, list + "1").ConfigureAwait(true);
        var many = await CommandsAsync(app, client, list + "100").ConfigureAwait(true);

        Assert.Equal([1], UsedIn(one.Answer));
        Assert.Equal(Enumerable.Repeat(1, more), UsedIn(many.Answer));
        Assert.True(one.Commands > 0);
        Assert.Equal(one.Commands, many.Commands);

        static IEnumerable<int> UsedIn(JsonElement types)
            => types.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("usedInDocumentCount").GetInt32());
    }

    /// <summary>An entry in one document or in forty: the same number of commands.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task An_entry_asks_as_often_for_one_document_as_for_many(bool withLimits)
    {
        const int more = 39;
        var s = await ArrangeAsync().ConfigureAwait(true);
        await UseInMonthBeforeAsync(s).ConfigureAwait(true);
        var reader = withLimits ? await RestrictedReaderAsync(s, "elsewhere").ConfigureAwait(true) : s.Writer;
        await MayAskForEntriesAsync(reader).ConfigureAwait(true);
        using var app = PagedOpenLoadKit.NewHost(sql);
        using var client = await SignedInAsync(app, reader).ConfigureAwait(true);
        var url = $"/api/v1/registries/{await RegistryCodeAsync(s).ConfigureAwait(true)}/entries/{s.Unused}/usage";

        var one = await CommandsAsync(app, client, url).ConfigureAwait(true);
        await UseInMoreDocumentsAsync(s, more).ConfigureAwait(true);
        var many = await CommandsAsync(app, client, url).ConfigureAwait(true);

        Assert.Equal((1, 1 + more), (one.Answer.GetProperty("total").GetInt32(), many.Answer.GetProperty("total").GetInt32()));
        Assert.True(one.Commands > 0);
        Assert.Equal(one.Commands, many.Commands);
    }

    /// <summary>The number beside each permit, the documents "Where used" shows, and the documents of the same entry.</summary>
    private async Task AssertAllNumbersAsync(HttpClient client, EcrApiFactory app, Scenario s, Dictionary<long, int> expected)
    {
        Assert.Equal(expected, await NumbersAsync(client, app, s).ConfigureAwait(false));
        Assert.Equal(expected, await ShownAsync(client, app, s).ConfigureAwait(false));
        Assert.Equal(expected, await EntriesAsync(client, app, s).ConfigureAwait(false));
    }

    /// <summary>In how many documents each permit is, asked for as an entry of its registry. The documents named are as many.</summary>
    private async Task<Dictionary<long, int>> EntriesAsync(HttpClient client, EcrApiFactory app, Scenario s)
    {
        var registry = await RegistryCodeAsync(s).ConfigureAwait(false);
        var found = new Dictionary<long, int>();
        foreach (var permit in new[] { s.Active, s.Expired, s.Unused })
        {
            var usage = await GetAsync(client, app, $"/api/v1/registries/{registry}/entries/{permit}/usage").ConfigureAwait(false);
            found[permit] = usage.GetProperty("total").GetInt32();
            Assert.Equal(found[permit], usage.GetProperty("items").GetArrayLength());
            Assert.All(
                usage.GetProperty("items").EnumerateArray(),
                i => Assert.Equal(s.Document.DocumentId.ToString(CultureInfo.InvariantCulture), i.GetProperty("id").GetString()));
        }

        return found;
    }

    private async Task<string> RegistryCodeAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.RegistryEntries.Where(e => e.Id == s.Active)
            .Join(db.RegistryDefs, e => e.RegistryDefId, d => d.Id, (_, d) => d.Code).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>The right to ask where an entry is used, in a role of its own.</summary>
    private async Task MayAskForEntriesAsync(params string[] userNames)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var role = new Role(EcrCode.Create($"PUE_{Guid.NewGuid():N}"), Text("Usage of entries"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Registry.EditDefinition"));
        var users = await db.Users.Where(u => userNames.Contains(u.UserName)).Select(u => u.Id).ToListAsync().ConfigureAwait(false);
        db.RoleAssignments.AddRange(users.Select(u => new RoleAssignment(role.Id, u, null)));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The month before is only in the archive, as a transfer leaves it.</summary>
    private async Task ArchiveMonthBeforeAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT i.PeriodKey, i.Id, i.DocumentId, i.TableDefId, i.CreatedAt, i.ModifiedAt, i.SheetCopyId
              FROM doc.TableInstance AS i WHERE i.PeriodKey = {s.PreviousPeriod} AND i.DocumentId = {s.Document.DocumentId};
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.IsOrphaned, r.ModifiedAt
              FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey = {s.PreviousPeriod} AND i.DocumentId = {s.Document.DocumentId};
            INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, IsCalculated, IsEmpty)
            SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueRegistryEntryId, c.IsCalculated, c.IsEmpty
              FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey = {s.PreviousPeriod} AND i.DocumentId = {s.Document.DocumentId};
            DELETE c FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey = {s.PreviousPeriod} AND i.DocumentId = {s.Document.DocumentId};
            DELETE r FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey = {s.PreviousPeriod} AND i.DocumentId = {s.Document.DocumentId};
            DELETE doc.TableInstance WHERE PeriodKey = {s.PreviousPeriod} AND DocumentId = {s.Document.DocumentId};
            """).ConfigureAwait(false);
        Assert.False(await db.TableInstances.AnyAsync(i => i.DocumentId == s.Document.DocumentId && i.PeriodKeyValue == s.PreviousPeriod).ConfigureAwait(false));
    }

    private async Task RemoveFromArchiveAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            DELETE c FROM arc.CellValue AS c JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {s.Document.DocumentId};
            DELETE r FROM arc.TableRow AS r JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {s.Document.DocumentId};
            DELETE FROM arc.TableInstance WHERE DocumentId = {s.Document.DocumentId};
            """).ConfigureAwait(false);
    }

    /// <summary>More published types, a permit of each in a row of its own of this month.</summary>
    private async Task UseMoreTypesAsync(Scenario s, int count)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var now = DateTime.UtcNow;
        var codes = Enumerable.Range(1, count).Select(i => string.Create(CultureInfo.InvariantCulture, $"{s.TypeCode}X{i:00}")).ToList();
        var headers = codes.Select(c => new RegistryDef(EcrCode.Create("PRM_" + c), Text(c), isTemporal: true)).ToList();
        db.RegistryDefs.AddRange(headers);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var types = headers.Select((h, i) => new PermitTypeDef(EcrCode.Create(codes[i]), Text(codes[i]), PermitCategory.Air, h.Id)).ToList();
        db.PermitTypeDefs.AddRange(types);
        var permits = headers.Select((h, i) => new RegistryEntry(h.Id, EcrCode.Create("P" + codes[i]), Text(codes[i]), 1, now)).ToList();
        db.RegistryEntries.AddRange(permits);
        await db.SaveChangesAsync().ConfigureAwait(false);
        types.ForEach(t => t.Publish(1, now));
        db.CellValues.AddRange(permits.Select((p, i) => PermitCell(s, s.Period, s.Document.RowIds[3 + i], p.Id)));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>More documents of the project, the third permit in a cell of the month before in each.</summary>
    private async Task UseInMoreDocumentsAsync(Scenario s, int count)
    {
        var prefix = $"PUM{Guid.NewGuid():N}"[..12];
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT({prefix}, n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns) AS n
             WHERE d.Id = {s.Document.DocumentId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {s.PreviousPeriod}, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, {s.Document.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME()
              FROM doc.Document AS d WHERE d.ProjectId = {s.Document.ProjectId} AND d.BusinessKey LIKE {prefix + "%"};
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, i.Id, N'R1', 1, SYSUTCDATETIME()
              FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId
             WHERE i.PeriodKey = {s.PreviousPeriod} AND d.ProjectId = {s.Document.ProjectId} AND d.BusinessKey LIKE {prefix + "%"};
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, {s.PermitColumnId}, i.TableDefId, {s.Unused}, 0, 0
              FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              JOIN doc.Document AS d ON d.Id = i.DocumentId
             WHERE i.PeriodKey = {s.PreviousPeriod} AND d.ProjectId = {s.Document.ProjectId} AND d.BusinessKey LIKE {prefix + "%"};
            """).ConfigureAwait(false);
    }
}
