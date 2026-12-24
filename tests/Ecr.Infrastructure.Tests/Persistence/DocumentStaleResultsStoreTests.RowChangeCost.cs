using System.Globalization;
using System.Xml.Linq;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-stale-on-row-delete, AC-P: reading the row journal costs no extra command and no scan - the list and the card issue
/// the same number of SQL commands for 1 and for 10 documents x row changes, and the card reads <c>aud.RowChange</c> only by
/// an index seek on <c>IX_RowChange_Document</c> (the rows of its own document), whatever other documents of the period wrote.
/// </summary>
public sealed partial class DocumentStaleResultsStoreTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Row_journal_adds_no_commands_to_the_list_and_the_card_1_vs_10()
    {
        var one = await RowChangeCommandsAsync(1);
        var ten = await RowChangeCommandsAsync(10);

        Assert.True(one.List == ten.List, $"list: 1 document -> {one.List} commands, 10 documents -> {ten.List}");
        Assert.True(one.Card == ten.Card, $"card: 1 row change -> {one.Card} commands, 10 row changes -> {ten.Card}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Card_reads_the_row_journal_by_an_index_seek_on_its_own_document_only()
    {
        const int OwnRows = 3;
        const int OtherRows = 5_000;

        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        var period = chain.PeriodKey.Value;
        await using var db = builder.CreateContext();

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var other = await AddDocumentAsync(db, chain, $"RC{tag}-OTHER");
        var version = await VersionAsync(db);
        await RunAsync(db, chain, version, Now, [chain.DocumentId, other]);
        await new RowChangeAudit(db).WriteRowChangesAsync(
            [.. Enumerable.Range(1, OwnRows).Select(i => Record(
                chain, chain.DocumentId, period, RowChangeAction.Deleted, Now.AddMinutes(i), Me, CellChangeOrigins.UserEdit))],
            CancellationToken.None);
        await BulkRowChangesAsync(other, period, OtherRows);

        var capture = new CommandCapture(StaleResultsMapCache.DirectTag);
        var options = new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture);
        await using (var counted = new EcrDbContext(options.Options))
        {
            var card = await new DocumentStore(counted).FindAsync(chain.DocumentId, new PeriodKeyFilter(period), CancellationToken.None);
            Assert.True(card!.ResultsStale);
        }

        var plan = await ActualPlanAsync(Assert.Single(capture.Commands));
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var reads = XDocument.Parse(plan).Descendants(ns + "RelOp")
            .Where(op => op.Elements().Any(e => e.Elements(ns + "Object").Any(o => (string?)o.Attribute("Table") == "[RowChange]")))
            .ToList();

        Assert.NotEmpty(reads);
        foreach (var op in reads)
        {
            var index = op.Elements().SelectMany(e => e.Elements(ns + "Object")).Select(o => (string?)o.Attribute("Index")).First();
            Assert.True(
                (string?)op.Attribute("PhysicalOp") == "Index Seek" && index == "[IX_RowChange_Document]",
                $"aud.RowChange is read by {(string?)op.Attribute("PhysicalOp")} on {index}, not a seek on IX_RowChange_Document");
        }

        var rowsOfSeek = reads
            .Select(op => op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
                .Sum(t => long.Parse(
                    (string?)t.Attribute("ActualRowsRead") ?? (string?)t.Attribute("ActualRows") ?? "0", CultureInfo.InvariantCulture)))
            .ToList();
        var rowsRead = rowsOfSeek.Sum();
        var pagesRead = reads
            .SelectMany(op => op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread"))
            .Sum(t => long.Parse((string?)t.Attribute("ActualLogicalReads") ?? "0", CultureInfo.InvariantCulture));
        Console.WriteLine(
            $"ROW JOURNAL card: {pagesRead} pages, {rowsRead} rows of aud.RowChange; own {OwnRows}, other documents {OtherRows}");

        // Two seeks: the edits since the run and the stored marks of a registry change. Neither leaves its own document.
        Assert.True(reads.Count <= 2, $"the card reads the row journal {reads.Count} times");
        Assert.All(rowsOfSeek, n => Assert.True(n <= OwnRows, $"a seek read {n} row journal rows; its own document has {OwnRows}"));
    }

    /// <summary>Commands of one list page and one card when <paramref name="n"/> documents each have <paramref name="n"/> row changes.</summary>
    private async Task<(int List, int Card)> RowChangeCommandsAsync(int n)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        var period = chain.PeriodKey.Value;
        await using var db = builder.CreateContext();

        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var documents = new List<long>();
        for (var i = 0; i < n; i++)
        {
            documents.Add(await AddDocumentAsync(db, chain, $"RCC{tag}-{i:00}"));
        }

        var version = await VersionAsync(db);
        await RunAsync(db, chain, version, Now, [.. documents]);
        await new RowChangeAudit(db).WriteRowChangesAsync(
            [.. documents.SelectMany(d => Enumerable.Range(1, n).Select(i => Record(
                chain, d, period, RowChangeAction.Added, Now.AddMinutes(i), Me, CellChangeOrigins.UserEdit)))],
            CancellationToken.None);

        var counter = new DbCommandCounter();
        await using var counted = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var store = new DocumentStore(counted);

        var page = (await store.ListAsync(
            chain.ProjectId, new PeriodKeyFilter(period), new DocumentListFilter(null, null, Query: $"RCC{tag}"),
            new CursorRequest(Limit: 50), null, CancellationToken.None)).Items;
        Assert.Equal(n, page.Count);
        Assert.All(page, d => Assert.True(d.ResultsStale));
        var list = counter.Tally.Snapshot().Total;

        var card = await store.FindAsync(documents[0], new PeriodKeyFilter(period), CancellationToken.None);
        Assert.True(card!.ResultsStale);
        return (list, counter.Tally.Snapshot().Total - list);
    }

    /// <summary><paramref name="count"/> row journal entries of a document in one INSERT ... SELECT.</summary>
    private async Task BulkRowChangesAsync(long documentId, int periodKey, int count)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH d AS (SELECT v FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS x (v)),
                 n AS (SELECT a.v + 10 * b.v + 100 * c.v + 1000 * e.v + 1 AS n
                         FROM d AS a CROSS JOIN d AS b CROSS JOIN d AS c CROSS JOIN d AS e)
            INSERT INTO aud.RowChange
                (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            SELECT DATEADD(second, n.n, @at), @document, @period, 1, 1, n.n, CONCAT(N'R', n.n), 2, 1, N'UserEdit'
              FROM n
             WHERE n.n <= @count;
            """;
        command.Parameters.AddWithValue("@at", Now.AddHours(1));
        command.Parameters.AddWithValue("@document", documentId);
        command.Parameters.AddWithValue("@period", periodKey);
        command.Parameters.AddWithValue("@count", count);
        await command.ExecuteNonQueryAsync();
    }
}
