// tests/Ecr.Infrastructure.Tests/Persistence/SharedReadChangesReaderTests.Cost.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>What the question costs: one command, and pages by the records of the one document and month after the approval.</summary>
/// <remarks>
/// Mutation: look the records up before they are counted - the pages of 10,000 records are red; drop a <c>FORCESEEK</c> - the pages with
/// 1,000 other documents can become a scan of the journal.
/// </remarks>
public sealed partial class SharedReadChangesReaderTests
{
    private const int OtherDocuments = 1_000;
    private const int RecordsOfOthers = 50;

    [Fact]
    public async Task The_pages_follow_the_records_of_the_document_up_to_the_limit()
    {
        var found = new List<(int Records, long Alone, long AmongOthers)>();
        var docs = new List<(int Records, TestDocument Doc, long Alone)>();
        foreach (var records in new[] { 0, 10, 2_000, 10_000 })
        {
            var doc = await _builder.BuildAsync(Period);
            await ManyCellsAsync([doc.DocumentId], doc.RowIds[0], doc.ColumnDefIds[1], records);
            docs.Add((records, doc, await PagesAsync(doc, records)));
        }

        var first = docs[0].Doc;
        await ManyCellsAsync(
            [.. Enumerable.Range(1, OtherDocuments).Select(n => first.DocumentId + 50_000_000 + n)], first.RowIds[0], first.ColumnDefIds[1], RecordsOfOthers);
        foreach (var (records, doc, alone) in docs)
        {
            found.Add((records, alone, await PagesAsync(doc, records)));
        }

        var measured = string.Join("; ", found.Select(f => $"{f.Records}: {f.Alone}/{f.AmongOthers}"));
        output.WriteLine($"records: pages alone/among {OtherDocuments} documents = {measured}");
        Assert.All(found, f => Assert.True(Math.Max(f.Alone, f.AmongOthers) <= MostPages(f.Records), measured));
    }

    /// <summary>Two pages for the empty answer, some for the journals and the tables, then about eight for each record that is compared.</summary>
    private static long MostPages(int records) => records > SharedReadChangesReader.MaxRecords ? 6_500 : 400 + (records * 15L);

    /// <summary>Logical reads of one question, the least of three after the first; each is one trip to the server.</summary>
    private async Task<long> PagesAsync(TestDocument doc, int records)
    {
        await using var db = _builder.CreateContext();
        await db.Database.OpenConnectionAsync();
        var connection = (SqlConnection)db.Database.GetDbConnection();
        var reader = new SharedReadChangesReader(db);
        var least = long.MaxValue;
        for (var i = 0; i < 4; i++)
        {
            var before = await ReadsAsync(connection);
            connection.StatisticsEnabled = true;
            connection.ResetStatistics();
            var answer = await reader.FindAsync(
                new SharedReadQuestion(doc.DocumentId, Period, Approved, doc.ColumnDefIds, [], [], []), CancellationToken.None);
            var trips = Convert.ToInt32(connection.RetrieveStatistics()["ServerRoundtrips"], CultureInfo.InvariantCulture);
            connection.StatisticsEnabled = false;
            Assert.Equal((1, records > SharedReadChangesReader.MaxRecords, records > SharedReadChangesReader.MaxRecords ? 0 : Math.Min(records, 200)),
                (trips, answer.Unknown, answer.Cells.Count));
            least = i == 0 ? least : Math.Min(least, await ReadsAsync(connection) - before);
        }

        return least;
    }

    private static async Task<long> ReadsAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
