// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedFillCostTests.Instances.cs
using System.Globalization;
using System.Xml.Linq;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class ArchivedFillCostTests
{
    private const int InstanceYear = 2092;
    private const int InstanceTables = 100;

    /// <summary>Pages the other tables of the archive may add: it is read once, not once for each table that lies in it.</summary>
    private const int PagesForTheArchive = 100;

    /// <summary>Pages for each table that is asked for: its document and the template version of its month.</summary>
    private const int PagesPerInstance = 12;

    /// <summary>
    /// Which archived tables the given numbers are: the same question about five tables costs the same whether the archive holds five or
    /// twelve hundred, also with the plan that was made for five, and the whole year costs its own tables only.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Archived_tables_by_number_cost_one_read_of_the_archive()
    {
        const int asked = 5;
        const int all = 12 * InstanceTables;
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 0);
        var first = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", all, CancellationToken.None);
        try
        {
            await AddInstancesAsync(doc.DocumentId, first, 0, asked);
            var alone = await InstancesAsync(doc.DocumentId, first, asked);
            await AddInstancesAsync(doc.DocumentId, first, asked, all);
            var beside = await InstancesAsync(doc.DocumentId, first, asked);
            var year = await InstancesAsync(doc.DocumentId, first, all);

            output.WriteLine($"alone {alone}\nbeside {beside}\nyear {year}");
            Assert.True(alone.Pages > 0, $"alone {alone}");
            Assert.True(beside.Pages <= alone.Pages + PagesForTheArchive, $"alone {alone}\nbeside {beside}");
            Assert.True(year.Pages <= (all * PagesPerInstance) + PagesForTheArchive, $"year {year}");
        }
        finally
        {
            await ExecuteAsync($"DELETE arc.TableInstance WHERE DocumentId = {doc.DocumentId}");
        }
    }

    /// <summary>
    /// The archive is read once for one number and once for 83, with the plan that was made for one. Counted in the plan the server ran:
    /// where it expects few documents it had read the archive again for each table that lies in it, and nowhere less than twice.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Archived_tables_by_number_read_the_archive_once()
    {
        const int all = 12 * InstanceTables;
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 0);
        var first = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", all, CancellationToken.None);
        try
        {
            await AddInstancesAsync(doc.DocumentId, first, 0, all);
            var one = await ArchiveReadsAsync(first, 1);
            var many = await ArchiveReadsAsync(first, 83);

            output.WriteLine($"one number: {one}, 83 numbers: {many}");
            Assert.Equal((1, 1), (one, many));
        }
        finally
        {
            await ExecuteAsync($"DELETE arc.TableInstance WHERE DocumentId = {doc.DocumentId}");
        }
    }

    /// <summary>A number that lies in two months of the archive is answered once, with the earlier month; an unknown one not at all.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task An_archived_table_in_two_months_is_the_one_of_the_earlier()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 0);
        var first = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 3, CancellationToken.None);
        try
        {
            await ExecuteAsync($"""
                INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                VALUES ({(InstanceYear * 100) + 7}, {first}, {doc.DocumentId}, 7, '2020-01-01', '2020-01-01'),
                       ({(InstanceYear * 100) + 3}, {first}, {doc.DocumentId}, 3, '2020-01-01', '2020-01-01'),
                       ({(InstanceYear * 100) + 7}, {first + 1}, {doc.DocumentId}, 8, '2020-01-01', '2020-01-01');
                """);
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

            var found = await new ArchiveAwareCellReader(db)
                .ReadArchivedTableInstancesByIdAsync([first + 1, first, first + 2, first], CancellationToken.None);

            Assert.Equal(
                [(first, 3, (InstanceYear * 100) + 3), (first + 1, 8, (InstanceYear * 100) + 7)],
                found.OrderBy(i => i.TableInstanceId).Select(i => (i.TableInstanceId, i.TableDefId, i.PeriodKey)));
        }
        finally
        {
            await ExecuteAsync($"DELETE arc.TableInstance WHERE DocumentId = {doc.DocumentId}");
        }
    }

    /// <summary>Tables of a year, a hundred in each month, from one number to another. Compressed, as they are after a transfer.</summary>
    private Task AddInstancesAsync(long document, long first, int from, int to)
        => ExecuteAsync($"""
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {(InstanceYear * 100) + 1} + n.N / {InstanceTables}, {first} + n.N, {document}, n.N % {InstanceTables} + 1, '2020-01-01', '2020-01-01'
              FROM (SELECT TOP ({to}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) - 1 AS N FROM sys.all_columns) AS n
             WHERE n.N >= {from};
            ALTER INDEX CCI_arc_TableInstance ON arc.TableInstance REORGANIZE WITH (COMPRESS_ALL_ROW_GROUPS = ON);
            """);

    /// <summary>Asks for the first tables of the year, checks each answer and counts what the question cost.</summary>
    private async Task<Cost> InstancesAsync(long document, long first, int count)
    {
        var recorder = new Recorder();
        await using (var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options))
        {
            var found = await new ArchiveAwareCellReader(db)
                .ReadArchivedTableInstancesByIdAsync([.. Enumerable.Range(0, count).Select(n => first + n)], CancellationToken.None);
            Assert.Equal(
                Enumerable.Range(0, count).Select(n => (first + n, document, (n % InstanceTables) + 1, (InstanceYear * 100) + 1 + (n / InstanceTables))),
                found.OrderBy(i => i.TableInstanceId).Select(i => (i.TableInstanceId, i.DocumentId, i.TableDefId, i.PeriodKey)));
        }

        return await CostOfAsync(recorder);
    }

    /// <summary>How often the server started to read <c>arc.TableInstance</c> for the first tables of the year.</summary>
    private async Task<long> ArchiveReadsAsync(long first, int count)
    {
        var recorder = new Recorder();
        await using (var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options))
        {
            var found = await new ArchiveAwareCellReader(db)
                .ReadArchivedTableInstancesByIdAsync([.. Enumerable.Range(0, count).Select(n => first + n)], CancellationToken.None);
            Assert.Equal(count, found.Count);
        }

        var (text, parameters) = Assert.Single(recorder.Commands);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SET STATISTICS XML ON";
        await command.ExecuteNonQueryAsync();
        command.CommandText = text;
        command.Parameters.AddRange([.. parameters]);
        string? plan = null;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                while (await reader.ReadAsync())
                {
                    plan = reader.GetName(0).Contains("Showplan", StringComparison.Ordinal) ? reader.GetString(0) : plan;
                }
            }
            while (await reader.NextResultAsync());
        }

        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        return XDocument.Parse(Assert.IsType<string>(plan)).Descendants(ns + "RelOp")
            .Where(o => o.Elements().Elements(ns + "Object")
                .Any(t => (string?)t.Attribute("Schema") == "[arc]" && (string?)t.Attribute("Table") == "[TableInstance]"))
            .Sum(o => o.Elements(ns + "RunTimeInformation").Elements()
                .Max(t => long.Parse(t.Attribute("ActualExecutions")!.Value, CultureInfo.InvariantCulture)));
    }
}
