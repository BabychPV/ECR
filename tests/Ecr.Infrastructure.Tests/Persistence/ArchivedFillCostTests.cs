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

/// <summary>
/// The fill of an archived document scans the compressed columns of the month and does not look up cell by cell: beside other documents it
/// costs some pages more, not a multiple.
/// </summary>
/// <remarks>The rows are put straight into <c>arc.*</c>, into two months no other test uses: a real transfer empties a shared partition.</remarks>
[Collection(SqlServerLargeCollection.Name)]
public sealed partial class ArchivedFillCostTests(SqlServerFixture sql, ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    private const int Viewed = 209908;
    private const int Owner = 209911;
    private const int TableDefId = 931;
    private const int Rows = 100;
    private const int EnteredColumns = 10;
    private const int Others = 40;

    /// <summary>Pages for one more document in the compressed month: measured one, a lookup per cell would take thousands in all.</summary>
    private const int PagesPerDocument = 3;

    /// <summary>Pages for the document alone: about 60 measured, 4,391 with a lookup per cell.</summary>
    private const int PagesAlone = 200;

    private const int SetUpSeconds = 300;

    /// <summary>
    /// Documents whose cells one command adds (4,000 each). A transaction cannot give its log back before it ends: all 160,000 cells in
    /// one let the log grow by 96 MB. They stay below the size at which a command writes a compressed row group itself.
    /// </summary>
    private const int DocumentsPerPortion = 5;

    private const int CellsPerPortion = 20_000;

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("the month itself")]
    [InlineData("columns of another month")]
    public async Task Fill_of_an_archived_document_costs_little_more_beside_others(string which)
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
            Assert.True(alone.Pages is > 0 and <= PagesAlone, $"{which}: alone {alone}");
            Assert.True(beside.Pages <= alone.Pages + (Others * PagesPerDocument), $"{which}: alone {alone}\nbeside {Others} others {beside}");
        }
        finally
        {
            await ExecuteAsync($"""
                DECLARE @deleted int = 1;
                WHILE @deleted > 0
                BEGIN
                    DELETE TOP ({CellsPerPortion}) arc.CellValue WHERE PeriodKey IN ({Viewed}, {Owner}) AND TableDefId = {TableDefId};
                    SET @deleted = @@ROWCOUNT;
                    CHECKPOINT;
                END;
                DELETE arc.TableRow WHERE PeriodKey IN ({Viewed}, {Owner}) AND Id >= {rows} AND Id < {rows + (2 * (Others + 1) * Rows)};
                DELETE arc.TableInstance WHERE PeriodKey IN ({Viewed}, {Owner}) AND TableDefId = {TableDefId};
                """);
        }
    }

    /// <summary>
    /// A live month without rows is a live month: neither the fill nor the comparison takes rows or values of the archive. The archive holds a
    /// row of the same document and month here, as after a move that failed, so an answer from there would be seen.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task An_empty_live_month_is_not_read_from_the_archive()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 0);
        var month = doc.PeriodKey;
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        try
        {
            await ExecuteAsync($"""
                INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                VALUES ({month.Value}, {instance}, {doc.DocumentId}, {doc.TableDefId}, '2020-01-01', '2020-01-01');
                INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
                VALUES ({month.Value}, {row}, {instance}, N'R', NULL, 1, 0, '2020-01-01');
                INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                VALUES ({month.Value}, {row}, {doc.ColumnDefIds[0]}, {doc.TableDefId}, 5, 0, 0);
                """);

            var recorder = new Recorder();
            await using var db = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options);
            var archive = new ArchiveAwareCellReader(db);
            Assert.Empty(await new DocumentVersionStore(db, new NormalizedCellStore(db, archive), router: null, archive)
                .ReadCurrentAsync(doc.DocumentId, month, CancellationToken.None));
            Assert.NotEmpty(recorder.Commands);
            Assert.DoesNotContain(
                recorder.Commands,
                c => c.Text.Contains("arc.TableRow", StringComparison.Ordinal) || c.Text.Contains("arc.CellValue", StringComparison.Ordinal));
            Assert.Empty(await new TableFillStore(db).GetFillCountsAsync(doc.DocumentId, month, [], CancellationToken.None));

            // The same document without its live table is one of the archive: this is what the test would see.
            await ExecuteAsync($"DELETE doc.TableInstance WHERE PeriodKey = {month.Value} AND DocumentId = {doc.DocumentId}");
            Assert.Single(await new TableFillStore(db).GetFillCountsAsync(doc.DocumentId, month, [], CancellationToken.None));
        }
        finally
        {
            await ExecuteAsync($"""
                DELETE arc.CellValue WHERE PeriodKey = {month.Value} AND TableRowId = {row};
                DELETE arc.TableRow WHERE PeriodKey = {month.Value} AND Id = {row};
                DELETE arc.TableInstance WHERE PeriodKey = {month.Value} AND Id = {instance};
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

            CHECKPOINT;
            DECLARE @from int = {first};
            WHILE @from < {first + count}
            BEGIN
                INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                SELECT p.PeriodKey, {rows} + (p.Shift + d.N) * {Rows} + r.N, c.N + 1, {TableDefId}, r.N, IIF(c.N < {EnteredColumns}, 0, 1), 0
                  FROM #p p CROSS JOIN #d d CROSS JOIN #r r CROSS JOIN (SELECT N FROM #r WHERE N < {2 * EnteredColumns}) c
                 WHERE d.N >= @from AND d.N < @from + {DocumentsPerPortion};
                SET @from += {DocumentsPerPortion};
                CHECKPOINT;
            END;

            ALTER INDEX CCI_arc_TableRow ON arc.TableRow REORGANIZE WITH (COMPRESS_ALL_ROW_GROUPS = ON);
            ALTER INDEX CCI_arc_CellValue ON arc.CellValue REORGANIZE WITH (COMPRESS_ALL_ROW_GROUPS = ON);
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

        return await CostOfAsync(recorder);
    }

    /// <summary>Sends the recorded commands again and counts what they cost.</summary>
    private async Task<Cost> CostOfAsync(Recorder recorder)
    {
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
