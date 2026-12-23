// tests/Ecr.Infrastructure.Tests/Persistence/SourceChoiceTests.cs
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
