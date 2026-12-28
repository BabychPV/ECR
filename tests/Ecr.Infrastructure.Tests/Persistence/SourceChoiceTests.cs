// tests/Ecr.Infrastructure.Tests/Persistence/SourceChoiceTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-issues-year-panel-1s, item 1: the chosen source document of a year is found by key and not by reading all instances of the
/// year. The rule is the old one: the largest document Id with an original source table in the year, of a project that takes part in
/// sources, and the newest template version among its tables.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "perf-issues-year-panel-1s")]
public sealed class SourceChoiceTests(SqlServerFixture sql)
{
    private const int Year = 2098;
    private static readonly DateTime Stamp = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <remarks>
    /// MUTATIONS: smallest Id first; <c>SheetCopyId IS NULL</c>, <c>ExcludeFromSources = 0</c>, the project or the month list dropped; the
    /// branch for other keys of the year dropped - each red.
    /// </remarks>
    [Fact]
    public async Task The_chosen_document_equals_the_old_rule()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(periodKey: (Year * 100) + 1, monthColumns: 1);
        await using var db = sql.CreateContext();
        var tables = await SourceLinks.TableIdsAsync(db, source.TemplateId, CancellationToken.None);
        Assert.Equal([source.TableDefId], tables);

        await AssertSameAsync(db, tables, source.DocumentId, null, source.ProjectId);
        var second = await AddAsync(db, source, source.ProjectId, (Year * 100) + 12);
        await AssertSameAsync(db, tables, second, null, source.ProjectId);

        // Larger Ids that do not count: another year, only a sheet copy, a table that is no source, an excluded project.
        await AddAsync(db, source, source.ProjectId, ((Year + 1) * 100) + 1);
        await AddAsync(db, source, source.ProjectId, (Year * 100) + 2, copy: true);
        var plain = await builder.AddTableAsync(source, Ecr.Domain.Enums.TableLayoutKind.PerPeriodInstance, monthColumns: 0);
        await AddAsync(db, source, source.ProjectId, (Year * 100) + 2, tableDefId: plain.TableDefId);
        var excluded = await builder.BuildAsync(periodKey: (Year * 100) + 3);
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET ExcludeFromSources = 1 WHERE Id = {excluded.ProjectId}");
        await AddAsync(db, source, excluded.ProjectId, (Year * 100) + 2);
        await AssertSameAsync(db, tables, second, null, source.ProjectId);
        Assert.Null(await ChosenAsync(db, tables, Year, excluded.ProjectId));

        // Another project: the answer without a project differs from the one of the consumer's project.
        var elsewhere = await builder.BuildAsync(periodKey: (Year * 100) + 3);
        var foreign = await AddAsync(db, source, elsewhere.ProjectId, (Year * 100) + 5);
        await AssertSameAsync(db, tables, foreign, [null]);
        await AssertSameAsync(db, tables, second, source.ProjectId);

        // A key of the year that is not month 1-12; the schema allows it.
        var odd = await AddAsync(db, source, source.ProjectId, (Year * 100) + 40);
        await AssertSameAsync(db, tables, odd, source.ProjectId);

        Assert.Null(await ChosenAsync(db, tables, Year + 5, null));
    }

    /// <summary>
    /// The choice of a known project costs no page for a document of another project, nor for one of its own project with another template:
    /// both are left out by the key of the index, without a look-up of the document.
    /// </summary>
    /// <param name="elsewhere">
    /// <c>true</c> - a thousand other projects, each with its main document (no template named); <c>false</c> - a thousand documents of
    /// another template in the project itself.
    /// </param>
    /// <remarks>
    /// All of them are newer than the source. MUTATION: the project as a condition on <c>doc.Document</c> read by its key - the other
    /// projects are red (2,000 pages more).
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Others_cost_the_choice_of_a_known_project_almost_no_pages(bool elsewhere)
    {
        // The entries of a thousand documents in one index: 4 and 11 pages measured. A look-up of each document is 2,000.
        const long Allowed = 50;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(periodKey: (Year * 100) + 1, monthColumns: 1);
        var other = await builder.BuildAsync(periodKey: (Year * 100) + 1);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        var tables = await SourceLinks.TableIdsAsync(db, source.TemplateId, CancellationToken.None);

        // Rolled back: the database is shared by the collection.
        await using var transaction = await db.Database.BeginTransactionAsync();
        var alone = await PagesAsync();
        if (elsewhere)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId,
                                    CurrentPeriodMode, Status, IsArchiving, DocumentAccessMode, StreamEnforcement, ExcludeFromSources)
                SELECT CONCAT(N'BESIDE', n.i, N'_', p.Id), p.NameL10n, p.PeriodStart, p.PeriodEnd, p.TemplateVersionId, p.PeriodKind, p.PeriodPolicyId,
                       p.TimeZoneId, p.CurrentPeriodMode, p.Status, p.IsArchiving, p.DocumentAccessMode, p.StreamEnforcement, p.ExcludeFromSources
                  FROM doc.Project AS p
                 CROSS JOIN (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                 WHERE p.Id = {other.ProjectId};

                INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                SELECT p.Id, N'MAIN', d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, NULL
                  FROM doc.Project AS p
                 CROSS JOIN doc.Document AS d
                 WHERE d.Id = {other.DocumentId} AND p.Code LIKE CONCAT(N'BESIDE%[_]', {other.ProjectId});
                """);
        }
        else
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                SELECT d.ProjectId, CONCAT(N'BESIDE', n.i), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, {other.TemplateId}
                  FROM doc.Document AS d
                 CROSS JOIN (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                 WHERE d.Id = {source.DocumentId};
                """);
        }

        Assert.True(await db.Documents.CountAsync(d => d.Id > other.DocumentId) >= 1000);
        await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.Document; UPDATE STATISTICS doc.Project;");
        var among = await PagesAsync();
        await transaction.RollbackAsync();

        Assert.True(
            among - alone <= Allowed,
            string.Create(CultureInfo.InvariantCulture, $"pages of the choice: alone {alone}, with 1000 others {among}"));

        Task<long> PagesAsync() => PagesOfChoiceAsync(db, tables, source);
    }

    /// <summary>
    /// Ten thousand documents of another project that could be the source by their template (half of them name the template of the source, half name
    /// none) add no page to the choice of a known project: the index is sought by template and project, so not even their entries are read.
    /// </summary>
    /// <remarks>
    /// MUTATION: <c>IX_Document_Template</c> sought by the template alone and the project compared afterwards - red: 5,000 entries are some 27 pages.
    /// </remarks>
    [Fact]
    public async Task Documents_of_the_source_template_in_another_project_add_no_pages()
    {
        const long Allowed = 10;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(periodKey: (Year * 100) + 1, monthColumns: 1);
        var other = await builder.BuildAsync(periodKey: (Year * 100) + 1);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        var tables = await SourceLinks.TableIdsAsync(db, source.TemplateId, CancellationToken.None);

        // Rolled back: the database is shared by the collection.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.Document;");
        var alone = await PagesOfChoiceAsync(db, tables, source);
        var added = await db.Database.ExecuteSqlAsync(
            $"""
            INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT(N'FOREIGN', n.i), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId,
                   CASE WHEN n.i % 2 = 0 THEN {source.TemplateId} END
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
             WHERE d.Id = {other.DocumentId};
            """);
        Assert.Equal(10_000, added);
        await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.Document;");
        var among = await PagesOfChoiceAsync(db, tables, source);
        await transaction.RollbackAsync();

        Assert.True(
            among - alone <= Allowed,
            string.Create(CultureInfo.InvariantCulture, $"pages of the choice: alone {alone}, with 10,000 documents of another project {among}"));
    }

    /// <summary>Pages of the choice in the project of the source. The first call compiles the plan, the second one is the price.</summary>
    private static async Task<long> PagesOfChoiceAsync(EcrDbContext db, List<int> tables, TestDocument source)
    {
        Assert.Equal(source.DocumentId, (await ChosenAsync(db, tables, Year, source.ProjectId))!.DocumentId);
        var before = await SoFarAsync();
        await ChosenAsync(db, tables, Year, source.ProjectId);
        return await SoFarAsync() - before;

        async Task<long> SoFarAsync()
            => (await db.Database
                .SqlQueryRaw<long>("SELECT s.logical_reads AS Value FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID")
                .ToListAsync()).Single();
    }

    /// <summary>Within one read-only request tables and document are read once; the next request reads them again.</summary>
    [Fact]
    public async Task One_request_reads_the_choice_once()
    {
        var source = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: (Year * 100) + 1, monthColumns: 1);
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);

        async Task<int> AskTwiceAsync()
        {
            counter.Tally.Reset();
            for (var k = 0; k < 2; k++)
            {
                var tables = await SourceLinks.TableIdsAsync(db, source.TemplateId, CancellationToken.None);
                Assert.Equal(source.DocumentId, (await ChosenAsync(db, tables, Year, source.ProjectId))!.DocumentId);
            }

            return counter.Tally.Snapshot().Total;
        }

        Assert.Equal(4, await AskTwiceAsync());
        using (ReadBatchMemo.Begin())
        {
            Assert.Equal(2, await AskTwiceAsync());
        }

        Assert.Equal(4, await AskTwiceAsync());
    }

    private static Task<SourceDocumentFacts?> ChosenAsync(EcrDbContext db, IReadOnlyCollection<int> tables, int year, int? project)
        => new DocumentSourceStore(db, Substitute.For<IDependencyGraphProvider>())
            .ChosenSourceDocumentAsync(tables, year, CancellationToken.None, project);

    private static async Task AssertSameAsync(EcrDbContext db, List<int> tables, long expected, params int?[] projects)
    {
        foreach (var project in projects)
        {
            // The old statement (main 0ddc8e5a8). Frozen.
            var (first, last) = (Year * 100, (Year + 1) * 100);
            var old = await (
                    from i in db.TableInstances.AsNoTracking()
                    where tables.Contains(i.TableDefId) && i.SheetCopyId == null && i.PeriodKeyValue >= first && i.PeriodKeyValue < last
                    join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                    where project == null || d.ProjectId == project
                    join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                    where !p.ExcludeFromSources
                    select (long?)i.DocumentId)
                .MaxAsync();
            var chosen = await ChosenAsync(db, tables, Year, project);
            Assert.Equal(expected, old);
            Assert.Equal(expected, chosen?.DocumentId);
            Assert.Equal(await db.Documents.Where(d => d.Id == expected).Join(db.Projects, d => d.ProjectId, p => p.Id, (d, p) => p.PeriodKind).SingleAsync(), chosen!.PeriodKind);
        }
    }

    private async Task<long> AddAsync(
        EcrDbContext db, TestDocument source, int projectId, int period, bool copy = false, int? tableDefId = null)
    {
        var document = new Document(projectId, $"D{Guid.NewGuid():N}"[..20], 1, Stamp);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Document SET TemplateId = {source.TemplateId} WHERE Id = {document.Id}");
        long? copyId = null;
        if (copy)
        {
            var original = new DocumentSheet(document.Id, source.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
            var made = original.CreateCopy(2);
            db.DocumentSheets.Add(made);
            await db.SaveChangesAsync();
            copyId = made.Id;
        }

        var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(new PeriodKey(period), instance, document.Id, tableDefId ?? source.TableDefId, Stamp, copyId));
        await db.SaveChangesAsync();
        return document.Id;
    }
}
