using System.Globalization;
using System.Xml.Linq;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The fill counters read the document they are asked for, whatever else the year holds and whatever the server believes.</summary>
public sealed partial class TableFillMonthRoutedReadsTests
{
    private const string NeighbourPrefix = "FillNeighbour_";

    /// <summary>
    /// Index seeks of the three statements together, for 30 rows and 11 other months. An index that got one more level under the
    /// added rows costs one page more per seek; that is all a neighbour may add.
    /// </summary>
    private static readonly Dictionary<string, long> SeeksOf = new(StringComparer.Ordinal)
    {
        ["TableInstance"] = 1 + 1 + 1 + 11,
        ["TableRow"] = 1 + 1 + 1 + 11,
        ["CellValue"] = Rows + (11 * Rows),
    };

    /// <remarks>
    /// Red with the statement before (batch 16, 24.12): it read the rows of all documents of the year, so TableRow grew with each
    /// document that was added.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    public async Task The_counters_read_the_same_pages_with_one_and_with_many_foreign_documents()
    {
        var table = await ArrangeAsync(noiseDocuments: 0);
        try
        {
            await AddNeighboursAsync(table.Doc, 1);
            var one = await PagesAsync(table, "1 foreign document");

            await AddNeighboursAsync(table.Doc, 100);
            AssertSame(one, await PagesAsync(table, "101 foreign documents, statistics as they are"));

            await ExecuteAsync("UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue;");
            AssertSame(one, await PagesAsync(table, "101 foreign documents, new statistics"));

            await ExecuteAsync("UPDATE STATISTICS doc.TableInstance WITH ROWCOUNT = 1, PAGECOUNT = 1;");
            AssertSame(one, await PagesAsync(table, "TableInstance believed to have 1 row"));

            await ExecuteAsync("UPDATE STATISTICS doc.TableInstance WITH ROWCOUNT = 100000000, PAGECOUNT = 10000000;");
            AssertSame(one, await PagesAsync(table, "TableInstance believed to have 100 million rows"));

            await ExecuteAsync("UPDATE STATISTICS doc.CellValue IX_CellValue_Fill WITH ROWCOUNT = 100000000, PAGECOUNT = 10000000;");
            AssertSame(one, await PagesAsync(table, "and the cells too"));
        }
        finally
        {
            await RemoveNeighboursAsync();
            await ServerRowCounts.RestoreAsync(sql.ConnectionString, "doc.TableInstance");
            await ServerRowCounts.RestoreAsync(sql.ConnectionString, "doc.CellValue");
        }
    }

    /// <summary>A row that is late in the viewed month takes its cells of the owner months with it, and only its own.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Cells_of_owner_months_are_counted_without_the_late_rows()
    {
        var table = await ArrangeAsync(noiseDocuments: 0);
        await using var db = sql.CreateContext();
        var owners = Enumerable.Range(1, 12).Where(m => m != ViewMonth)
            .Select(m => (table.Doc.TableDefId, (Year * 100) + m)).ToList();
        async Task<int> CountAsync(IReadOnlyCollection<long> late, int months)
            => (await TableFillStore.ForeignFillAsync(
                    db, table.Doc.DocumentId, table.Doc.PeriodKey, [.. owners.Take(months)], late, CancellationToken.None))
                .Sum(r => r.FilledCells);

        var all = await CountAsync([], 11);
        var withoutFirst = await CountAsync([table.Doc.RowIds[0]], 11);
        var onlyFirst = await CountAsync([.. table.Doc.RowIds.Skip(1)], 11);

        Assert.True(onlyFirst > 0);
        Assert.Equal(all, withoutFirst + onlyFirst);
        Assert.Equal(0, await CountAsync(table.Doc.RowIds, 11));
        Assert.InRange(await CountAsync([], 1), 1, all - 1);
    }

    private static void AssertSame(Dictionary<string, long> one, Dictionary<string, long> many)
    {
        foreach (var (name, seeks) in SeeksOf)
        {
            Assert.True(
                many[name] <= one[name] + seeks,
                $"{name}: {many[name]} pages, with one foreign document {one[name]}. The counters read rows of other documents.");
        }
    }

    /// <summary>Pages of each table for one opening of the document, with a plan made now; the counted number has to stay the expected one.</summary>
    private async Task<Dictionary<string, long>> PagesAsync(Table table, string state)
    {
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = "true" })
            .Build();
        var store = new TableFillStore(db, new MonthColumnRouter(db, config), new MetadataCache(_memory, db));
        await store.GetFillCountsAsync(table.Doc.DocumentId, table.Doc.PeriodKey, [], CancellationToken.None);
        recorder.Commands.Clear();
        var counts = await store.GetFillCountsAsync(table.Doc.DocumentId, table.Doc.PeriodKey, [], CancellationToken.None);
        Assert.Equal(table.ExpectedOn, Assert.Single(counts, c => c.TableDefId == table.Doc.TableDefId).FilledCells);

        var commands = recorder.Commands.Where(c => c.Text.Contains("[doc].", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, commands.Count);
        var pages = SeeksOf.Keys.ToDictionary(k => k, _ => 0L, StringComparer.Ordinal);
        foreach (var command in commands)
        {
            foreach (var (name, read) in await PagesOfAsync(command))
            {
                pages[name] = pages.GetValueOrDefault(name) + read;
            }
        }

        output.WriteLine($"{state}: {string.Join(", ", pages.Select(p => $"{p.Key} {p.Value}"))}");
        Assert.All(SeeksOf.Keys, k => Assert.True(pages[k] > 0, $"{k}: nothing measured."));
        return pages;
    }

    /// <summary>
    /// Pages read by the steps of the plan themselves. SET STATISTICS IO isn't used: there the server also counts the pages that a join asks
    /// for ahead of its seeks, and it decides by its statistics whether to do so. The same 360 seeks read 1,311 pages and were
    /// counted as 1,311, 1,365 or 1,398.
    /// </summary>
    private async Task<List<(string Name, long Pages)>> PagesOfAsync(RecordedCommand command)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "SET STATISTICS XML ON;";
            await setup.ExecuteNonQueryAsync();
        }

        await using var replay = connection.CreateCommand();
        replay.CommandText = command.Text;
        replay.CommandTimeout = 600;
        foreach (var (name, value, dbType) in command.Parameters)
        {
            replay.Parameters.Add(new SqlParameter(name, value ?? DBNull.Value) { DbType = dbType });
        }

        var pages = new List<(string Name, long Pages)>();
        await using var reader = await replay.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount == 1 && reader.GetValue(0) is string text && text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    pages.AddRange(PagesOfPlan(XDocument.Parse(text)));
                }
            }
        }
        while (await reader.NextResultAsync());

        return pages;
    }

    private static IEnumerable<(string Name, long Pages)> PagesOfPlan(XDocument plan)
        => from step in plan.Descendants().Where(e => e.Name.LocalName == "RelOp")
           let table = step.Elements().SelectMany(e => e.Elements()).FirstOrDefault(e => e.Name.LocalName == "Object")?.Attribute("Table")
           where table is not null
           let read = step.Elements().Where(e => e.Name.LocalName == "RunTimeInformation").Elements()
               .Sum(thread => (long?)thread.Attribute("ActualLogicalReads") ?? 0)
           select (table.Value.Trim('[', ']'), read);

    /// <summary>Documents of the same project and table: 12 months, 30 rows a month, two entered cells a row.</summary>
    private Task AddNeighboursAsync(TestDocument doc, int count)
        => ExecuteAsync(string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @new TABLE (Id bigint PRIMARY KEY);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @new
            SELECT d.ProjectId, CONCAT(N'{NeighbourPrefix}', NEWID()), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({count}) 1 AS One FROM sys.all_objects) AS n
             WHERE d.Id = {doc.DocumentId};

            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT m.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, n.Id, {doc.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME()
              FROM @new AS n
             CROSS JOIN (SELECT PeriodKey FROM doc.TableInstance WHERE DocumentId = {doc.DocumentId}) AS m;

            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, i.Id, r.RowKey, r.Ordinal, 0, 0, SYSUTCDATETIME()
              FROM doc.TableInstance AS i
              JOIN @new AS n ON n.Id = i.DocumentId
             CROSS JOIN (SELECT RowKey, Ordinal FROM doc.TableRow
                          WHERE PeriodKey = {doc.PeriodKey.Value} AND TableInstanceId = {doc.TableInstanceId}) AS r;

            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
            SELECT r.PeriodKey, r.Id, c.Id, {doc.TableDefId}, 3
              FROM doc.TableInstance AS i
              JOIN @new AS n ON n.Id = i.DocumentId
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
             CROSS JOIN (VALUES ({doc.ColumnDefIds[0]}), ({doc.ColumnDefIds[1]})) AS c(Id);
            """));

    private Task RemoveNeighboursAsync()
        => ExecuteAsync($"""
            SELECT i.PeriodKey, i.Id, i.DocumentId INTO #i
              FROM doc.TableInstance AS i
              JOIN doc.Document AS d ON d.Id = i.DocumentId
             WHERE d.BusinessKey LIKE N'{NeighbourPrefix}%';
            SELECT r.PeriodKey, r.Id INTO #r
              FROM doc.TableRow AS r
              JOIN #i AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId;
            DELETE c FROM doc.CellValue AS c JOIN #r AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId;
            DELETE t FROM doc.TableRow AS t JOIN #r AS r ON r.PeriodKey = t.PeriodKey AND r.Id = t.Id;
            DELETE t FROM doc.TableInstance AS t JOIN #i AS i ON i.PeriodKey = t.PeriodKey AND i.Id = t.Id;
            DELETE FROM doc.Document WHERE BusinessKey LIKE N'{NeighbourPrefix}%';
            """);

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Constants and numbers of the test.
        command.CommandText = text;
#pragma warning restore CA2100
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }
}
