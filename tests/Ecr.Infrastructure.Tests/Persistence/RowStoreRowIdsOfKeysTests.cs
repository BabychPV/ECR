using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// <c>RowStore.GetRowIdsOfKeysAsync</c> (year Issues panel): the live row ids of the wanted (period, instance, key) triples only.
/// The answer is the whole-period read (<c>GetRowIdsOfPeriodsAsync</c>) restricted to the wanted keys, and the cost does not follow the
/// rows of the document.
/// </summary>
/// <remarks>
/// The measured statement is the production text <see cref="RowStore.WantedRowsSql"/>, not a copy; the whole-period shape is measured
/// beside it as the control, so the comparison cannot pass on an empty table.
/// </remarks>
[Collection("SqlServer")]
public sealed class RowStoreRowIdsOfKeysTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int ArchivedPeriod = 209905;
    private const int StaleArchivePeriod = 209906;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-issues-year-panel-1s")]
    public async Task Keyed_read_is_the_whole_period_read_restricted_to_the_wanted_keys()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202603, rowMode: TableRowMode.Dynamic, rowCount: 6, ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        var store = new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new FixedClock());

        var live = await store.GetRowIdsAsync(doc.TableInstanceId, doc.PeriodKey, CancellationToken.None);
        var keys = live.Keys.Order(StringComparer.Ordinal).ToList();

        // A deleted row is not live: it is absent from both reads.
        var deletedKey = keys[2];
        await using (var seed = builder.CreateContext())
        {
            var deleted = await seed.TableRows.SingleAsync(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.Id == live[deletedKey]);
            deleted.SoftDelete(new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc));
            await seed.SaveChangesAsync(CancellationToken.None);
        }

        var instances = new Dictionary<int, IReadOnlyList<long>>
        {
            [doc.PeriodKey.Value] = [doc.TableInstanceId, 999_999_001],
            [202604] = [doc.TableInstanceId],
        };
        RowKeyWant[] wanted =
        [
            new(doc.PeriodKey.Value, doc.TableInstanceId, keys[0]),
            new(doc.PeriodKey.Value, doc.TableInstanceId, keys[1]),
            new(doc.PeriodKey.Value, doc.TableInstanceId, deletedKey),
            new(doc.PeriodKey.Value, doc.TableInstanceId, "NO-SUCH-KEY"),
            new(doc.PeriodKey.Value, 999_999_001, keys[0]),
            new(202604, doc.TableInstanceId, keys[0]),
        ];

        var keyed = await store.GetRowIdsOfKeysAsync(instances, wanted, CancellationToken.None);
        var whole = await store.GetRowIdsOfPeriodsAsync(instances, CancellationToken.None);

        Assert.Equal(Describe(Restrict(whole, wanted)), Describe(keyed));
        Assert.Equal([keys[0], keys[1]], keyed[doc.PeriodKey.Value][doc.TableInstanceId].Keys.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(deletedKey, keyed[doc.PeriodKey.Value][doc.TableInstanceId].Keys);
        Assert.Empty(keyed[202604]);
    }

    /// <summary>
    /// SQL compares keys with the column collation (case and trailing spaces ignored), the wanted triples are ordinal: two spellings of
    /// one key join the same row twice. The answer must hold the row once, and equal the whole-period read for both spellings.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-issues-year-panel-1s")]
    public async Task Two_spellings_of_one_key_do_not_break_the_read_and_match_the_whole_period_answer()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202609, rowMode: TableRowMode.Dynamic, rowCount: 3, ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var store = new RowStore(db, loader, new FixedClock());
        var key = (await store.GetRowIdsAsync(doc.TableInstanceId, doc.PeriodKey, CancellationToken.None)).Keys.First();
        var instances = new Dictionary<int, IReadOnlyList<long>> { [doc.PeriodKey.Value] = [doc.TableInstanceId] };
        RowKeyWant[] wanted =
        [
            new(doc.PeriodKey.Value, doc.TableInstanceId, key),
            new(doc.PeriodKey.Value, doc.TableInstanceId, key.ToLowerInvariant()),
            new(doc.PeriodKey.Value, doc.TableInstanceId, key + " "),
        ];

        var keyed = await store.GetRowIdsOfKeysAsync(instances, wanted, CancellationToken.None);
        var whole = await store.GetRowIdsOfPeriodsAsync(instances, CancellationToken.None);

        Assert.Equal(Describe(Restrict(whole, wanted)), Describe(keyed));
        Assert.Equal([key], keyed[doc.PeriodKey.Value][doc.TableInstanceId].Keys);
    }

    /// <summary>
    /// The archive is asked only when the period has NO hot live row at all. "No hot row with the wanted key" is not "no hot rows":
    /// a stale archive copy of a key must not appear in a hot period.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-issues-year-panel-1s")]
    public async Task Archive_is_read_only_for_a_period_without_hot_rows()
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var builder = new TestDocumentBuilder(sql.ConnectionString);

        // (1) Archived period: rows only in arc.*, none hot.
        var archivedInstance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var archivedRow = await loader.ReserveIdsAsync("doc.TableRowSeq", 2, CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({ArchivedPeriod}, {archivedInstance}, 1, 801, '2020-01-01', '2020-01-01');
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
            VALUES ({ArchivedPeriod}, {archivedRow}, {archivedInstance}, N'ARC-LIVE', NULL, 1, 0, '2020-01-01'),
                   ({ArchivedPeriod}, {archivedRow + 1}, {archivedInstance}, N'ARC-GONE', NULL, 2, 1, '2020-01-01');
            """);

        // (2) Hot period that also has a stale copy of one key in arc.*: it must stay unread.
        var doc = await builder.BuildAsync(periodKey: StaleArchivePeriod, rowMode: TableRowMode.Dynamic, rowCount: 3, ct: CancellationToken.None);
        var staleRow = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({StaleArchivePeriod}, {doc.TableInstanceId}, {doc.DocumentId}, {doc.TableDefId}, '2020-01-01', '2020-01-01');
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
            VALUES ({StaleArchivePeriod}, {staleRow}, {doc.TableInstanceId}, N'STALE-ARCHIVE-ONLY', NULL, 9, 0, '2020-01-01');
            """);

        await using var db = builder.CreateContext();
        var store = new RowStore(db, loader, new FixedClock(), new ArchiveAwareCellReader(db));
        var hotKey = (await store.GetRowIdsAsync(doc.TableInstanceId, doc.PeriodKey, CancellationToken.None)).Keys.First();

        var instances = new Dictionary<int, IReadOnlyList<long>>
        {
            [ArchivedPeriod] = [archivedInstance],
            [StaleArchivePeriod] = [doc.TableInstanceId],
        };
        RowKeyWant[] wanted =
        [
            new(ArchivedPeriod, archivedInstance, "ARC-LIVE"),
            new(ArchivedPeriod, archivedInstance, "ARC-GONE"),
            new(ArchivedPeriod, archivedInstance, "ARC-NONE"),
            new(StaleArchivePeriod, doc.TableInstanceId, hotKey),
            new(StaleArchivePeriod, doc.TableInstanceId, "STALE-ARCHIVE-ONLY"),
        ];

        var keyed = await store.GetRowIdsOfKeysAsync(instances, wanted, CancellationToken.None);
        var whole = await store.GetRowIdsOfPeriodsAsync(instances, CancellationToken.None);

        Assert.Equal(Describe(Restrict(whole, wanted)), Describe(keyed));
        Assert.Equal(["ARC-LIVE"], keyed[ArchivedPeriod][archivedInstance].Keys);
        Assert.Equal([hotKey], keyed[StaleArchivePeriod][doc.TableInstanceId].Keys);
    }

    /// <summary>
    /// Ceiling: with the same wanted keys, 300 and 3 000 rows in the instance cost the same logical reads (within 10 %), while the
    /// whole-period shape grows with the rows (the control).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-issues-year-panel-1s")]
    public async Task Reads_do_not_follow_the_rows_of_the_document()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var small = await builder.BuildAsync(periodKey: 202607, rowMode: TableRowMode.Dynamic, rowCount: 300, ct: CancellationToken.None);
        var large = await builder.BuildAsync(periodKey: 202608, rowMode: TableRowMode.Dynamic, rowCount: 3000, ct: CancellationToken.None);

        var smallKeyed = await MeasureKeyedAsync(builder, small);
        var largeKeyed = await MeasureKeyedAsync(builder, large);
        var smallWhole = await MeasureWholeAsync(small);
        var largeWhole = await MeasureWholeAsync(large);

        var report = $"keyed: 300 rows {smallKeyed} reads, 3000 rows {largeKeyed} reads; whole-period: 300 rows {smallWhole}, 3000 rows {largeWhole}";
        output.WriteLine(report);

        // The control grows with the rows - the measurement sees the table (page fill differs between databases, so no factor).
        Assert.True(largeWhole > smallWhole, report);

        // The keyed read does not: the same reads for 300 and for 3 000 rows.
        Assert.Equal(smallKeyed, largeKeyed);
    }

    private async Task<int> MeasureKeyedAsync(TestDocumentBuilder builder, TestDocument doc)
    {
        await using var db = builder.CreateContext();
        var store = new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new FixedClock());
        var keys = (await store.GetRowIdsAsync(doc.TableInstanceId, doc.PeriodKey, CancellationToken.None)).Keys.Take(2).ToList();
        var json = JsonSerializer.Serialize(keys.Select(k => new { p = doc.PeriodKey.Value, i = doc.TableInstanceId, k }));

        return await MeasureAsync(RowStore.WantedRowsSql, "@wanted", json);
    }

    private Task<int> MeasureWholeAsync(TestDocument doc)
        => MeasureAsync(
            "SELECT PeriodKey, TableInstanceId, RowKey, Id FROM doc.TableRow "
            + "WHERE PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j) "
            + "AND TableInstanceId IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON(@ids) AS j) AND IsDeleted = 0",
            "@periods", $"[{doc.PeriodKey.Value.ToString(CultureInfo.InvariantCulture)}]",
            ("@ids", $"[{doc.TableInstanceId.ToString(CultureInfo.InvariantCulture)}]"));

    /// <summary>Runs the statement under <c>SET STATISTICS IO</c> and sums the logical reads of <c>TableRow</c>.</summary>
    private async Task<int> MeasureAsync(string text, string parameter, string value, params (string Name, string Value)[] more)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);

        var messages = new List<string>();
        void Handler(object sender, SqlInfoMessageEventArgs args) => messages.Add(args.Message);
        connection.InfoMessage += Handler;
        try
        {
            await using (var setup = connection.CreateCommand())
            {
                setup.CommandText = "SET STATISTICS IO ON;";
                await setup.ExecuteNonQueryAsync(CancellationToken.None);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = text;
            command.Parameters.Add(parameter, System.Data.SqlDbType.NVarChar, -1).Value = value;
            foreach (var (name, extra) in more)
            {
                command.Parameters.Add(name, System.Data.SqlDbType.NVarChar, -1).Value = extra;
            }

            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        finally
        {
            connection.InfoMessage -= Handler;
        }

        var reads = 0;
        var seen = false;
        foreach (var message in messages)
        {
            foreach (Match match in Regex.Matches(
                         message, @"Table\s+'TableRow'\.\s+Scan count\s+\d+,\s+logical reads\s+(\d+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)))
            {
                reads += int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                seen = true;
            }
        }

        Assert.True(seen, "No STATISTICS IO line for TableRow. Received: " + string.Join(" | ", messages));
        return reads;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    /// <summary>The whole-period answer restricted to the wanted triples (the instances with no wanted key left are dropped).</summary>
    private static Dictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>> Restrict(
        IReadOnlyDictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>> whole, IReadOnlyCollection<RowKeyWant> wanted)
    {
        var wantedBy = wanted.ToLookup(w => (w.PeriodKey, w.TableInstanceId), w => w.RowKey);
        return whole.ToDictionary(
            p => p.Key,
            p => (IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>)p.Value
                .Select(i => (Id: i.Key, Rows: i.Value.Where(r => wantedBy[(p.Key, i.Key)].Contains(r.Key, StringComparer.Ordinal))
                    .ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal)))
                .Where(i => i.Rows.Count > 0)
                .ToDictionary(i => i.Id, i => (IReadOnlyDictionary<string, long>)i.Rows));
    }

    private static string Describe(IReadOnlyDictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>> answer)
        => string.Join(
            ";",
            answer.OrderBy(p => p.Key).Select(p => $"{p.Key}:" + string.Join(
                ",",
                p.Value.OrderBy(i => i.Key).Select(i => $"{i.Key}=" + string.Join(
                    "|", i.Value.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}>{r.Value}"))))));

    private sealed class FixedClock : Domain.Abstractions.IClock
    {
        public DateTime UtcNow { get; } = new(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc);
    }
}
