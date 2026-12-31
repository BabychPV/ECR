using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F354: one search for the permits of all projects finds the places of the readers' own question, and costs no more than one of them. A hundred projects.</summary>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F354")]
public sealed partial class PermitTaskSearchAllTests(SqlServerFixture sql, ITestOutputHelper output) : IClassFixture<SqlServerFixture>
{
    private const int Month = 202601;
    private const int Projects = 100;
    private const int RowsOfTable = 100;
    private static readonly DateOnly Today = new(2026, 1, 10);
    private static readonly DateOnly LastEnd = new(2026, 2, 9);

    /// <summary>Later months without the permit, without the row, with another permit; another permit in the history; a closed month; rows that have not changed.</summary>
    [Fact]
    public async Task The_search_for_everybody_finds_the_same_places_and_costs_one_question()
    {
        const int Permits = 50;
        var (registry, all) = await ArrangeAsync(Permits, 12_000, months: 3);
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {Month + 2} AND Id < 0 AND Id % 11 = 0;
             UPDATE doc.CellValue SET IsEmpty = 1, ValueRegistryEntryId = NULL WHERE PeriodKey = {Month + 2} AND TableRowId < 0 AND TableRowId % 13 = 0;
             UPDATE v SET ValueRegistryEntryId = (SELECT MAX(Id) FROM dic.RegistryEntry WHERE RegistryDefId = {registry})
               FROM doc.CellValue AS v WHERE v.PeriodKey = {Month + 1} AND v.TableRowId < 0 AND v.TableRowId % 17 = 0;
             INSERT INTO doc.PermitSegment (DocumentId, TableDefId, RowKey, ColumnDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
             SELECT r.TableInstanceId, v.TableDefId, r.RowKey, v.ColumnDefId, '2026-01-05', (SELECT MAX(Id) FROM dic.RegistryEntry WHERE RegistryDefId = {registry}), 1, '2026-01-01'
               FROM doc.TableRow AS r JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id
              WHERE r.PeriodKey = {Month} AND r.Id < 0 AND r.Id % 19 = 0;
             UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE PeriodKey = {Month} AND ProjectId = {all[3]};
             UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.OwnerScoped} WHERE Id = {all[5]};
             """);
        var store = new PermitTaskStore(db);

        var (ownPages, own) = await PagesOf.SmallestAsync(db, () => store.ListAsync([registry], all, Today, LastEnd, eachDocument: false, CancellationToken.None));
        var question = new PermitTaskQuestion([registry], Today, LastEnd);
        var (pages, found) = await PagesOf.SmallestAsync(db, async () => (await SearchAsync(store)).Found);
        var small = new PermitTaskStore(db) { CellsOfPart = 1_000 };
        var (inParts, parts) = await SearchAsync(small);
        var each = await store.ListAsync([registry], all, Today, LastEnd, eachDocument: true, CancellationToken.None);

        output.WriteLine($"own question {ownPages} pages, for everybody {pages} pages; {parts.Count} parts of 1,000 cells");
        var places = found.Permits.SelectMany(p => p.Places.Select(k => (Permit: p, Kind: found.Kinds[k]))).ToList();
        Assert.Equal(
            own.Select(p => (p.PermitId, p.Number, p.EndsOn, p.ProjectId, p.PeriodKey, p.ColumnDefId)).ToHashSet(),
            places.Select(p => (p.Permit.Id, p.Permit.Number, p.Permit.EndsOn, p.Kind.ProjectId, p.Kind.PeriodKey, p.Kind.ColumnDefId)).ToHashSet());
        Assert.Equal(own.Select(p => p.PermitId).Distinct(), found.Permits.Select(p => p.Id));

        // A document with an assignment stands for itself; one document stands for all others of a project, whatever the permit.
        Assert.Equal(
            each.Where(p => p.DocumentId % 10 == 0).Select(p => (p.PermitId, p.DocumentId, p.PeriodKey, p.ColumnDefId)).ToHashSet(),
            places.Where(p => p.Kind.DocumentId % 10 == 0).Select(p => (p.Permit.Id, p.Kind.DocumentId, p.Kind.PeriodKey, p.Kind.ColumnDefId)).ToHashSet());
        Assert.All(places.Where(p => p.Kind.DocumentId % 10 != 0).GroupBy(p => p.Kind.ProjectId), g => Assert.Single(g.Select(p => p.Kind.DocumentId).Distinct()));

        // Where people work with their own documents, a document that holds the permit is named as well; elsewhere that would only be more places to keep.
        var holders = places.Where(p => p.Kind.HolderId != 0).ToList();
        Assert.Equal([all[5]], holders.Select(p => p.Kind.ProjectId).Distinct());
        Assert.All(places.Where(p => p.Kind.ProjectId == all[5]), p => Assert.NotEqual(0, p.Kind.HolderId));
        Assert.True(holders.Select(p => p.Kind.HolderId).Distinct().Count() > 1);
        Assert.Subset(
            each.Select(p => (p.PermitId, p.DocumentId, p.PeriodKey, p.ColumnDefId)).ToHashSet(),
            holders.Select(p => (p.Permit.Id, p.Kind.HolderId, p.Kind.PeriodKey, p.Kind.ColumnDefId)).ToHashSet());
        Assert.True(pages * 20 < ownPages * 23, $"The own question reads {ownPages} pages, the one for everybody {pages}.");

        // In many parts it is the same answer, the documents that stand for others too: of the same groups, one of each.
        Assert.Equal(found.Permits.Select(p => p.Id), inParts.Permits.Select(p => p.Id));
        Assert.Equal(
            places.Where(p => !p.Kind.IsShared).Select(p => (p.Permit.Id, p.Kind)).ToHashSet(),
            PlacesOf(inParts).Where(p => !p.Kind.IsShared).ToHashSet());
        Assert.Equal(
            places.Select(p => (p.Permit.Id, p.Kind.ProjectId, p.Kind.PeriodKey, p.Kind.ColumnDefId, p.Kind.OwnerId, p.Kind.IsShared)).ToHashSet(),
            PlacesOf(inParts).Select(p => (p.Permit, p.Kind.ProjectId, p.Kind.PeriodKey, p.Kind.ColumnDefId, p.Kind.OwnerId, p.Kind.IsShared)).ToHashSet());
        Assert.Equal(found.Kinds.Count, inParts.Kinds.Count);

        // More cells are more parts: about 12,000 of them and the histories, in parts of 1,000 or of one permit.
        Assert.Single(await store.SplitAsync(question, CancellationToken.None));
        Assert.InRange(parts.Count, 10, Permits);

        async Task<(PermitTaskIndex Found, IReadOnlyList<IReadOnlyList<long>> Parts)> SearchAsync(PermitTaskStore by)
        {
            var index = new PermitTaskIndex.Builder();
            var split = await by.SplitAsync(question, CancellationToken.None);
            foreach (var part in split)
            {
                index.AddPart(await by.SearchAsync(question, part, CancellationToken.None));
            }

            return (index.Build(), split);
        }

        static IEnumerable<(long Permit, PermitTaskPlaceKind Kind)> PlacesOf(PermitTaskIndex index)
            => index.Permits.SelectMany(p => p.Places.Select(k => (p.Id, index.Kinds[k])));
    }

    /// <summary>
    /// F376: of a project where people work with their own documents, a look takes the places of one owner, and leaves the documents of others out before it
    /// takes the first few candidates of a permit: two documents among thousands are looked at in full at once. The question of everybody else is the same as before.
    /// </summary>
    /// <remarks>Mutation: without <c>OfOwner</c> in the header values, in the histories or in the cells there are unfinished permits.</remarks>
    [Fact]
    [Trait("Finding", "F376")]
    public async Task A_look_at_the_documents_of_one_owner_is_whole_at_once()
    {
        var (registry, all) = await ArrangeAsync(permits: 50, cells: 4_000, months: 1);
        await using var db = sql.CreateContext();
        var owner = await db.Users.Where(u => u.UserName.StartsWith("all")).MaxAsync(u => u.Id);
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Document SET CreatedByUserId = {owner} WHERE Id IN (-20, -21)");
        var store = new PermitTaskStore(db);
        var each = await store.ListAsync([registry], all, Today, LastEnd, eachDocument: true, CancellationToken.None);
        var own = each.Where(p => p.OwnerId == owner).ToHashSet();
        Assert.Equal([-21L, -20L], own.Select(p => p.DocumentId).Distinct().Order());
        Assert.Contains(own, p => p.ColumnDefId is null);

        var (pages, look) = await PagesOf.SmallestAsync(
            db, () => store.LookAsync([registry], [], new PermitTaskOwn(owner, all), Today, LastEnd, eachDocument: true, only: null, CancellationToken.None));
        output.WriteLine($"{pages} pages for two documents");

        // The 4,000 cells of the permits are read as a list, 20,000 pages with all the rest; one after another they would be 40,000 more.
        Assert.True(pages is > 0 and < 35_000, $"A look at two documents read {pages} pages.");
        Assert.Empty(look.Unfinished);
        Assert.Equal(own, look.Places.ToHashSet());

        // Half of the projects in full, of the others the documents of the owner.
        var full = all.Where((_, i) => i % 2 == 0).ToHashSet();
        IReadOnlyList<long> permits = [.. each.Select(p => p.PermitId).Distinct()];
        var both = await store.LookAsync(
            [registry], full, new PermitTaskOwn(owner, [.. all.Where(p => !full.Contains(p))]), Today, LastEnd, eachDocument: true, permits, CancellationToken.None);
        Assert.Equal(each.Where(p => full.Contains(p.ProjectId) || p.OwnerId == owner).ToHashSet(), both.Places.ToHashSet());
        Assert.NotEqual(each.Count, both.Places.Count);

        // Without such projects nothing of the owner is in the question.
        var texts = new List<string>();
        using (new SqlClientCommandCounter(new CommandTally(), command =>
        {
            lock (texts)
            {
                texts.Add(command.CommandText);
            }

            return false;
        }))
        {
            await store.LookAsync([registry], all, own: null, Today, LastEnd, eachDocument: false, only: null, CancellationToken.None);
        }

        var asked = Assert.Single(texts, t => t.Contains("@place", StringComparison.Ordinal));
        Assert.DoesNotContain("@owner", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("OwnerId int", asked, StringComparison.Ordinal);
        Assert.Equal(["g.OwnerId"], System.Text.RegularExpressions.Regex.Matches(asked, @"\w+\.OwnerId").Select(m => m.Value).Distinct());
    }

    /// <summary>The size of a part is its cells, not its permits; ten times as many cells are ten times as many parts.</summary>
    [Fact]
    public void A_part_is_as_large_as_its_uses_and_more_uses_are_more_parts()
    {
        static List<string> Of(long most, params long[] uses)
            => [.. PermitTaskStore.Share([.. uses.Select((u, i) => ((long)i + 1, u))], most).Select(p => string.Join(',', p))];

        Assert.Empty(Of(100));
        Assert.Equal(["1,2,3"], Of(100, 0, 0, 0));
        Assert.Equal(["1,2", "3", "4,5"], Of(100, 60, 40, 500, 1, 99));
        long[] few = [.. Enumerable.Repeat(100L, 1_000)];
        long[] many = [.. Enumerable.Repeat(1_000L, 1_000)];
        Assert.Equal(2, Of(50_000, few).Count);
        Assert.Equal(20, Of(50_000, many).Count);
    }

    /// <summary>
    /// The cells of the permits stand in documents of 99 projects, the same row with the same permit in each of the <paramref name="months"/>; the hundredth
    /// project has 50 documents without any of them. One document in ten has an assignment.
    /// </summary>
    private async Task<(int Registry, List<int> All)> ArrangeAsync(int permits, int cells, int months)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Month);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(900);
        var code = $"PERMIT{document.DocumentId}";
        const string Name = "{\"en\":\"synthetic\"}";
        var user = new User($"all{document.DocumentId}", "synthetic", AuthProvider.Local);
        user.SetPassword("synthetic");
        db.Users.Add(user);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"""
             SET XACT_ABORT ON;
             DECLARE @project int = {document.ProjectId}, @columns nvarchar(max), @copy nvarchar(max);
             DELETE FROM doc.CellValue WHERE TableRowId < 0;
             DELETE FROM doc.TableRow WHERE Id < 0;
             DELETE FROM doc.TableInstance WHERE Id < 0;
             DELETE FROM doc.PermitSegment;
             DELETE FROM doc.EditAssignment WHERE DocumentId < 0;
             DELETE FROM doc.DocumentHeaderValue;
             DELETE FROM doc.Document WHERE Id < 0;
             CHECKPOINT;

             SELECT @columns = STRING_AGG(CAST(QUOTENAME(name) AS nvarchar(max)), N',') FROM sys.columns
              WHERE object_id = OBJECT_ID(N'doc.Project') AND name NOT IN (N'Id', N'Code') AND is_computed = 0;
             SET @copy = N'INSERT INTO doc.Project (Code, ' + @columns + N') SELECT CONCAT(N''OTHER'', p.Id, N''-'', n.N), ' + @columns
                       + N' FROM doc.Project AS p CROSS JOIN (SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns) AS n WHERE p.Id = @project ORDER BY n.N;';
             EXEC sys.sp_executesql @copy, N'@project int', @project;
             DECLARE @prefix nvarchar(50) = CONCAT(N'OTHER', @project, N'-%');
             SELECT @columns = STRING_AGG(CAST(QUOTENAME(name) AS nvarchar(max)), N',') FROM sys.columns
              WHERE object_id = OBJECT_ID(N'doc.Period') AND name NOT IN (N'Id', N'ProjectId') AND is_computed = 0;
             SET @copy = N'INSERT INTO doc.Period (ProjectId, ' + @columns + N') SELECT o.Other, ' + @columns
                       + N' FROM doc.Period AS p CROSS JOIN (SELECT Id AS Other FROM doc.Project WHERE Code LIKE @prefix) AS o WHERE p.ProjectId = @project;';
             EXEC sys.sp_executesql @copy, N'@project int, @prefix nvarchar(50)', @project, @prefix;
             DECLARE @month int = 1, @first int = {Month};
             WHILE @month < {months}
             BEGIN
                 SELECT @columns = STRING_AGG(CAST(CASE WHEN name = N'PeriodKey' THEN CONCAT(name, N' + ', @month)
                                                        WHEN name = N'Sequence' THEN CONCAT(name, N' + ', @month)
                                                        WHEN name IN (N'PeriodStart', N'PeriodEnd') THEN CONCAT(N'DATEADD(month, ', @month, N', ', name, N')')
                                                        ELSE QUOTENAME(name) END AS nvarchar(max)), N',') WITHIN GROUP (ORDER BY column_id),
                        @copy = STRING_AGG(CAST(QUOTENAME(name) AS nvarchar(max)), N',') WITHIN GROUP (ORDER BY column_id) FROM sys.columns
                  WHERE object_id = OBJECT_ID(N'doc.Period') AND name <> N'Id' AND is_computed = 0;
                 SET @copy = N'INSERT INTO doc.Period (' + @copy + N') SELECT ' + @columns
                           + N' FROM doc.Period WHERE PeriodKey = @first AND ProjectId IN (SELECT Id FROM doc.Project WHERE Code LIKE @prefix);';
                 EXEC sys.sp_executesql @copy, N'@prefix nvarchar(50), @first int', @prefix, @first;
                 SET @month += 1;
             END;

             INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES ({code}, {Name});
             DECLARE @registry int = SCOPE_IDENTITY();
             INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidTo, CreatedAt, CreatedByUserId)
             SELECT @registry, CONCAT(N'P', n.N), {Name}, CASE WHEN n.N <= {permits} THEN '2026-01-20' ELSE '2050-01-01' END, '2026-01-01', 1
               FROM (SELECT TOP ({permits + 300}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns) AS n;
             SELECT CAST(SUBSTRING(Code, 2, 10) AS int) AS N, Id INTO #permit FROM dic.RegistryEntry WHERE RegistryDefId = @registry;
             CREATE UNIQUE CLUSTERED INDEX IX ON #permit (N);
             INSERT INTO cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType) VALUES ({document.TemplateVersionId}, N'PERMIT', {Name}, 1, 0);
             DECLARE @field int = SCOPE_IDENTITY();

             SET IDENTITY_INSERT doc.Document ON;
             INSERT INTO doc.Document (Id, ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             SELECT -n.N, p.Id, CONCAT(N'OTHER', n.N), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
               FROM (SELECT TOP (20050) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
               JOIN (SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) AS K FROM doc.Project WHERE Code LIKE @prefix) AS p
                 ON p.K = CASE WHEN n.N > 20000 THEN 100 ELSE n.N % 99 + 1 END
              CROSS JOIN doc.Document AS d
              WHERE d.Id = {document.DocumentId};
             SET IDENTITY_INSERT doc.Document OFF;

             -- One document in five has a permit that ends soon in its header and in its history.
             INSERT INTO doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId)
             SELECT d.Id, @field, p.Id
               FROM doc.Document AS d
               JOIN #permit AS p ON p.N = CASE WHEN -d.Id % 5 = 0 AND d.Id >= -20000 THEN 1 + -d.Id / 5 % {permits} ELSE {permits} + 1 + -d.Id % 300 END
              WHERE d.Id < 0;
             INSERT INTO doc.PermitSegment (DocumentId, HeaderFieldDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
             SELECT DocumentId, HeaderFieldDefId, '2026-01-01', ValueRegistryEntryId, 1, '2026-01-01' FROM doc.DocumentHeaderValue WHERE DocumentId < 0;

             DECLARE @table int = {document.TableDefId}, @column int = {document.ColumnDefIds[0]};
             INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
             SELECT {Month} + m.N, d.Id, d.Id, @table, '2026-01-01', '2026-01-01'
               FROM doc.Document AS d CROSS JOIN (SELECT TOP ({months}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS N FROM sys.all_columns) AS m
              WHERE d.Id < 0 AND d.Id >= -{cells / RowsOfTable / months};
             INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
             SELECT i.PeriodKey, (i.Id + 1) * {RowsOfTable} - r.N, i.Id, CONCAT(N'R', r.N), r.N, '2026-01-01'
               FROM doc.TableInstance AS i CROSS JOIN (SELECT TOP ({RowsOfTable}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns) AS r
              WHERE i.Id < 0;
             INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId)
             SELECT r.PeriodKey, r.Id, @column, @table, p.Id FROM doc.TableRow AS r JOIN #permit AS p ON p.N = 1 + -r.Id % {permits} WHERE r.Id < 0;

             -- One row in ten also has a history.
             INSERT INTO doc.PermitSegment (DocumentId, TableDefId, RowKey, ColumnDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
             SELECT r.TableInstanceId, @table, r.RowKey, @column, '2026-01-01', v.ValueRegistryEntryId, 1, '2026-01-01'
               FROM doc.TableRow AS r JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = @column
              WHERE r.PeriodKey = {Month} AND r.Id < 0 AND r.Id % 10 = 0;
             INSERT INTO doc.EditAssignment (DocumentId, SliceKey, [Level], IsExclusive, DelegatedByUserId, HandoffId, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId)
             SELECT Id, N'*', 1, 0, {user.Id}, NEWID(), '2026-01-01', {user.Id}, '2026-01-01', {user.Id} FROM doc.Document WHERE Id < 0 AND Id % 10 = 0;
             CHECKPOINT;
             EXEC sys.sp_updatestats;
             """);
        var registry = await db.Database.SqlQuery<int>($"SELECT Id AS Value FROM cfg.RegistryDef WHERE Code = {code}").SingleAsync();
        var prefix = $"OTHER{document.ProjectId}-";
        var all = await db.Database.SqlQuery<int>($"SELECT Id AS Value FROM doc.Project WHERE LEFT(Code, LEN({prefix})) = {prefix}").ToListAsync();
        all.Sort();
        Assert.Equal(Projects, all.Count);
        return (registry, all);
    }
}
