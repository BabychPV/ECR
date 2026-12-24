// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListSourceIssuesCostTests.cs
using System.Data.Common;
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The price of the source issues in the document list for a whole year: commands, pages and processor time, beside the same list without
/// them. Every document has a current run and a saved check in each of the 12 months, so «N+» is decided for every one of them.
/// </summary>
/// <remarks>
/// The third project holds ten times as many documents as a page: whoever reads all runs of the project's month for each document is
/// cheap in the first two and red there.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "doc-list-source-issue-kinds")]
public sealed class DocumentListSourceIssuesCostTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Year = SourceIssueWorld.March / 100;

    [Fact]
    public async Task Year_list_costs_the_same_per_document_whatever_the_page_and_the_project_hold()
    {
        var small = await MeasureAsync(documents: 20, page: 20);
        var page = await MeasureAsync(documents: 200, page: 200);
        var project = await MeasureAsync(documents: 2000, page: 200);
        var numbers = $"20 of 20: {small}\n200 of 200: {page}\n200 of 2000: {project}";
        output.WriteLine(numbers);

        Assert.True(small.With.Commands == page.With.Commands && page.With.Commands == project.With.Commands, numbers);
        Assert.True(page.Added / 200.0 <= small.Added / 20.0 * 1.1, numbers);
        Assert.True(project.Added <= page.Added * 1.1, numbers);
    }

    private async Task<Pair> MeasureAsync(int documents, int page)
    {
        var land = await ArrangeAsync(documents);
        var without = await MeasureAsync(land.ProjectId, page, source: false);
        var with = await MeasureAsync(land.ProjectId, page, source: true);
        return new Pair(without, with);
    }

    /// <summary>The cheapest of several reads: the first ones also compile the plans and fill the caches.</summary>
    private async Task<Cost> MeasureAsync(int projectId, int page, bool source)
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        await db.Database.OpenConnectionAsync();
        var graph = DependencyGraphTestKit.Provider(db);
        var store = source ? new DocumentStore(db, graph: graph) : new DocumentStore(db);
        Cost best = new(0, long.MaxValue, long.MaxValue);
        for (var run = 0; run < 4; run++)
        {
            var before = await SessionAsync(db);
            counter.Tally.Reset();
            var items = (await store.ListAsync(
                projectId, new PeriodKeyFilter(null), new DocumentListFilter(null, null, Year: Year), new CursorRequest(page), [projectId],
                CancellationToken.None)).Items;
            var commands = counter.Tally.Snapshot().Total;
            var after = await SessionAsync(db);

            Assert.Equal(page, items.Count);
            Assert.True(items.Count(i => i.IssuesAtLeast == true) >= (source ? page - 1 : 0), "the runs were not compared");
            var cost = new Cost(commands, after.Reads - before.Reads, after.Cpu - before.Cpu);
            best = cost.Reads < best.Reads ? cost : best;
        }

        return best;
    }

    private static async Task<(long Reads, long Cpu)> SessionAsync(EcrDbContext db)
    {
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT logical_reads, cpu_time FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt32(1));
    }

    /// <summary>A project with the given number of documents: the source document and its readers.</summary>
    private async Task<TestDocument> ArrangeAsync(int documents)
    {
        var land = (await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any)).Land;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        foreach (var month in Enumerable.Range(1, 12))
        {
            await builder.AddPeriodAsync(land, PeriodKey.Create(Year, month));
        }

        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT(N'MANY', FORMAT(n.i, N'0000'), N'_', d.Id), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
            FROM doc.Document d
            CROSS JOIN (SELECT TOP ({documents - 2}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b) n
            WHERE d.Id = {land.DocumentId};

            INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT d.ProjectId, p.PeriodKey, d.Id, {CalculationRun.CurrentStatus}, d.CreatedAt, d.CreatedAt
            FROM doc.Document d JOIN doc.Period p ON p.ProjectId = d.ProjectId
            WHERE d.ProjectId = {land.ProjectId};

            INSERT wf.ValidationResult (DocumentId, PeriodKey, RunAt, ErrorCount, WarningCount, InfoCount, MessagesJson)
            SELECT d.Id, p.PeriodKey, d.CreatedAt, 0, 0, 0, N'[]'
            FROM doc.Document d JOIN doc.Period p ON p.ProjectId = d.ProjectId
            WHERE d.ProjectId = {land.ProjectId};

            UPDATE STATISTICS doc.Document; UPDATE STATISTICS calc.CalculationRun; UPDATE STATISTICS wf.ValidationResult;
            """);
        return land;
    }

    private sealed record Pair(Cost Without, Cost With)
    {
        public long Added => With.Reads - Without.Reads;

        public override string ToString()
            => string.Create(CultureInfo.InvariantCulture, $"without sources {Without}; with {With}; added pages {Added}");
    }

    private sealed record Cost(int Commands, long Reads, long Cpu)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"commands {Commands}, pages {Reads}, cpu {Cpu} ms");
    }
}
