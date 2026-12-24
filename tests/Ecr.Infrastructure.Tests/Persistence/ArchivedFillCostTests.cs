// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedFillCostTests.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The fill of an archived document costs what the document holds, not what the archive of the month holds.</summary>
/// <remarks>The rows are put straight into <c>arc.*</c>, into two months no other test uses: a real transfer empties a shared partition.</remarks>
[Collection("SqlServer")]
public sealed partial class ArchivedFillCostTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Viewed = 209908;
    private const int Owner = 209911;
    private const int TableDefId = 931;
    private const int Rows = 100;
    private const int EnteredColumns = 10;
    private const int Others = 200;

    /// <summary>Pages that may come on top beside the other documents: deeper indexes, not a longer reading.</summary>
    private const int DeeperIndexes = 400;

    private const int SetUpSeconds = 300;

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("the month itself")]
    [InlineData("columns of another month")]
    public async Task Fill_of_an_archived_document_does_not_read_the_other_documents(string which)
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var documents = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 2 * (Others + 1), CancellationToken.None);
        var rows = await loader.ReserveIdsAsync("doc.TableRowSeq", 2 * (Others + 1) * Rows, CancellationToken.None);
        try
        {
            await AddDocumentsAsync(documents, rows, first: 0, count: 1);
            var alone = await FillAsync(documents, which);
            await AddDocumentsAsync(documents, rows, first: 1, count: Others);
            var beside = await FillAsync(documents, which);

            output.WriteLine($"{which}: alone {alone}\nbeside {Others} others {beside}");
            Assert.True(alone.Pages > 0, "the pages were not seen");
            Assert.True(beside.Pages <= alone.Pages + DeeperIndexes, $"{which}: alone {alone}\nbeside {Others} others {beside}");
        }
        finally
        {
            await ExecuteAsync($"""
                DELETE arc.CellValue WHERE PeriodKey IN ({Viewed}, {Owner}) AND TableDefId = {TableDefId};
                DELETE arc.TableRow WHERE PeriodKey IN ({Viewed}, {Owner}) AND Id >= {rows} AND Id < {rows + (2 * (Others + 1) * Rows)};
                DELETE arc.TableInstance WHERE PeriodKey IN ({Viewed}, {Owner}) AND TableDefId = {TableDefId};
                """);
        }
    }

    /// <summary>
    /// Each document has a table of 100 rows in both months, each row ten entered and ten calculated cells. The number of a document is
    /// the id of its table in the viewed month. The row groups are compressed, as they are after a transfer of a full month.
    /// </summary>
    private Task AddDocumentsAsync(long documents, long rows, int first, int count)
        => ExecuteAsync($"""
            SELECT TOP ({count}) {first} - 1 + CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) AS N
              INTO #d FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            SELECT TOP ({Rows}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) - 1 AS N INTO #r FROM sys.all_columns;
            SELECT p.PeriodKey, p.Shift INTO #p FROM (VALUES ({Viewed}, 0), ({Owner}, {Others + 1})) p (PeriodKey, Shift);

            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT p.PeriodKey, {documents} + p.Shift + d.N, {documents} + d.N, {TableDefId}, '2020-01-01', '2020-01-01' FROM #p p CROSS JOIN #d d;

            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
            SELECT p.PeriodKey, {rows} + (p.Shift + d.N) * {Rows} + r.N, {documents} + p.Shift + d.N, CONCAT(N'R', r.N), NULL, r.N + 1, 0, '2020-01-01'
              FROM #p p CROSS JOIN #d d CROSS JOIN #r r;

            INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT p.PeriodKey, {rows} + (p.Shift + d.N) * {Rows} + r.N, c.N + 1, {TableDefId}, r.N, IIF(c.N < {EnteredColumns}, 0, 1), 0
              FROM #p p CROSS JOIN #d d CROSS JOIN #r r CROSS JOIN (SELECT N FROM #r WHERE N < {2 * EnteredColumns}) c;

            DECLARE @s nvarchar(max) = N'';
            SELECT @s += N'ALTER INDEX ' + QUOTENAME(i.name) + N' ON arc.' + QUOTENAME(OBJECT_NAME(i.object_id))
                       + N' REORGANIZE PARTITION = ' + CAST(p.partition_number AS nvarchar(10)) + N' WITH (COMPRESS_ALL_ROW_GROUPS = ON);'
              FROM sys.indexes i
              JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id AND p.rows > 0
             WHERE i.type = 5 AND i.object_id IN (OBJECT_ID(N'arc.TableRow'), OBJECT_ID(N'arc.CellValue'));
            EXEC (@s);
            UPDATE STATISTICS arc.CellValue; UPDATE STATISTICS arc.TableRow;
            """);

    /// <summary>Reads the fill, checks it and sends the recorded commands again to see what they cost.</summary>
    private async Task<Cost> FillAsync(long document, string which)
    {
        var recorder = new Recorder();
        await using (var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options))
        {
            var store = new TableFillStore(db);
            if (which == "the month itself")
            {
                var table = Assert.Single(await store.GetFillCountsAsync(document, new PeriodKey(Viewed), [], CancellationToken.None));
                Assert.Equal((Rows, Rows * EnteredColumns), (table.RowCount, table.FilledCells));
            }
            else
            {
                var columns = await store.ArchivedForeignFillAsync(document, Viewed, [(TableDefId, Owner)], [], CancellationToken.None);
                Assert.Equal(EnteredColumns, columns.Count);
                Assert.All(columns, c => Assert.Equal((Owner, Rows), (c.OwnerPeriodKey, c.FilledCells)));
            }
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        foreach (var (text, parameters) in recorder.Commands)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO, TIME ON;\n{text};\nSET STATISTICS IO, TIME OFF;";
            command.Parameters.AddRange([.. parameters]);

            // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
            await command.ExecuteNonQueryAsync();
        }

        var reads = messages.SelectMany(m => Reads().Matches(m)).Select(m => (Table: m.Groups[1].Value, Pages: Number(m, 2) + Number(m, 3)))
            .Where(r => r.Pages > 0).ToList();
        var cpu = messages.SelectMany(m => Cpu().Matches(m)).Sum(m => Number(m, 1));
        return new Cost(recorder.Commands.Count, reads.Sum(r => r.Pages), cpu, string.Join(", ", reads.Select(r => $"{r.Table} {r.Pages}")));
    }

    private static long Number(Match match, int group) => long.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = SetUpSeconds;
        await command.ExecuteNonQueryAsync();
    }

    [GeneratedRegex(@"Table '([^']+)'\. Scan count \d+, logical reads (\d+).*?lob logical reads (\d+)")]
    private static partial Regex Reads();

    [GeneratedRegex(@"Execution Times:\s+CPU time = (\d+) ms")]
    private static partial Regex Cpu();

    private sealed record Cost(int Commands, long Pages, long CpuMs, string Detail)
    {
        public override string ToString() => $"{Commands} commands, {Pages} pages, {CpuMs} ms CPU ({Detail})";
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<(string Text, List<SqlParameter> Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
