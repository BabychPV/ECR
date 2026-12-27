using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Application.Ports;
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
/// The tables and rows of an archived year are read in a few commands, however many tables and months there are, and the answer is that of
/// the reading table by table.
/// </summary>
/// <remarks>The rows are put straight into <c>arc.*</c> of the database of this class: a real transfer needs a closed project.</remarks>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F116")]
public sealed partial class ArchivedYearRowsRunSqlTests(SqlServerFixture sql, ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    private const int RowsPerTable = 20;
    private const int FirstTableDefId = 5_000;

    /// <summary>Rows of others in one portion, enough for the server to compress them at once (from 102,400 rows).</summary>
    private const int OtherRows = 110_000;

    private static int _year = 2040;

    [Theory]
    [InlineData("tables of the months", 2)]
    [InlineData("rows of the months", 2)]
    [InlineData("wanted rows of the months", 3)]
    [InlineData("rows of a month", 2)]
    [InlineData("versions of a month", 2)]
    [InlineData("states of a month", 2)]
    public async Task The_commands_do_not_grow_with_the_tables_and_months(string read, int ceiling)
    {
        var one = await CommandsAsync(read, tables: 1, months: 1);
        var many = await CommandsAsync(read, tables: 10, months: 10);

        output.WriteLine($"{read}: {one} commands for 1 x 1, {many} for 10 x 10");
        Assert.True(one > 0, "no command was counted");
        Assert.True(many == one && many <= ceiling, $"{read}: {one} commands for 1 x 1, {many} for 10 x 10, ceiling {ceiling}");
    }

    /// <summary>
    /// Archived months, a live one with an older copy in the archive and one without rows. A table with deleted rows only, one the archive
    /// does not hold, one that lies in two months.
    /// </summary>
    [Fact]
    public async Task The_answer_is_that_of_the_reading_table_by_table()
    {
        var (early, late, live, empty, nothing) = (203401, 203402, 203404, 203405, 203406);
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: live, ct: CancellationToken.None);
        var loader = Loader();
        var a = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 5, CancellationToken.None);
        var r = await loader.ReserveIdsAsync("doc.TableRowSeq", 20, CancellationToken.None);
        var (copy, gone, last, stale, absent) = (a, a + 1, a + 2, a + 3, a + 4);

        // The copy of a sheet has the smallest number and still stands behind the originals.
        await ExecuteAsync($"""
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            VALUES ({early}, {copy}, {doc.DocumentId}, 5001, '2020-01-01', '2020-01-01', 1),
                   ({early}, {gone}, {doc.DocumentId}, 5002, '2020-01-01', '2020-01-01', NULL),
                   ({early}, {last}, {doc.DocumentId}, 5003, '2020-01-01', '2020-01-01', NULL),
                   ({late}, {copy}, {doc.DocumentId}, 5001, '2020-01-01', '2020-01-01', NULL),
                   ({live}, {stale}, {doc.DocumentId}, 5004, '2020-01-01', '2020-01-01', NULL);
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            VALUES ({early}, {r + 3}, {copy}, N'A', NULL, 1, 0, 0, '2020-01-01'),
                   ({early}, {r}, {copy}, N'C', NULL, 2, 0, 1, '2020-01-01'),
                   ({early}, {r + 1}, {copy}, N'B', NULL, 3, 1, 0, '2020-01-01'),
                   ({early}, {r + 2}, {gone}, N'A', NULL, 1, 1, 0, '2020-01-01'),
                   ({early}, {r + 5}, {last}, N'A', NULL, 1, 0, 0, '2020-01-01'),
                   ({early}, {r + 4}, {last}, N'a2', NULL, 2, 0, 0, '2020-01-01'),
                   ({late}, {r + 6}, {copy}, N'A', NULL, 1, 0, 0, '2020-01-01'),
                   ({live}, {r + 7}, {doc.TableInstanceId}, N'STALE', NULL, 9, 0, 0, '2020-01-01'),
                   ({live}, {r + 8}, {stale}, N'STALE', NULL, 1, 0, 0, '2020-01-01');
            """);
        var asked = new Dictionary<int, IReadOnlyList<long>>
        {
            [late] = [last, copy],
            [live] = [stale, doc.TableInstanceId],
            [early] = [last, absent, copy, gone],
            [empty] = [copy],
            [nothing] = [],
        };

        await using var db = sql.CreateContext();
        var store = Store(db);
        var expected = await TableByTableAsync(db, asked);
        Assert.Equal($"{last}={r + 4}:a2,{r + 5}:A|{copy}={r}:C,{r + 3}:A", Text(expected[early]));
        Assert.Equal($"{copy}={r + 6}:A", Text(expected[late]));

        var year = await store.GetRowIdsOfPeriodsAsync(asked, CancellationToken.None);
        Assert.Equal(asked.Keys.Order(), year.Keys.Order());
        foreach (var month in new[] { early, late, empty, nothing })
        {
            Assert.Equal(Text(expected[month]), Text(year[month]));
            Assert.Equal(Text(expected[month]), Text(await store.GetRowIdsBatchAsync(asked[month], new PeriodKey(month), CancellationToken.None)));
        }

        // The live month: its own rows, nothing of the archive. The server gives them in any order.
        Assert.Equal([doc.TableInstanceId], year[live].Keys);
        Assert.Equal(expected[live][doc.TableInstanceId].OrderBy(k => k.Value), year[live][doc.TableInstanceId].OrderBy(k => k.Value));
        Assert.Equal(doc.RowIds.Order(), year[live][doc.TableInstanceId].Values.Order());

        // Wanted keys: of the live month only one the archive alone has.
        RowKeyWant[] wanted =
        [
            new(early, last, "A"), new(early, copy, "A"), new(early, copy, "B"), new(early, copy, "c"), new(early, gone, "A"), new(early, absent, "A"),
            new(late, copy, "A"), new(late, gone, "A"), new(live, stale, "STALE"), new(empty, copy, "A"),
        ];
        var keyed = await store.GetRowIdsOfKeysAsync(asked, wanted, CancellationToken.None);
        Assert.Equal(asked.Keys.Order(), keyed.Keys.Order());
        Assert.Equal($"{last}={r + 5}:A|{copy}={r + 3}:A", Text(keyed[early]));
        Assert.Equal($"{copy}={r + 6}:A", Text(keyed[late]));
        foreach (var month in new[] { live, empty, nothing })
        {
            Assert.Empty(keyed[month]);
        }

        var versions = await store.GetRowVersionsBatchAsync(asked[early], new PeriodKey(early), CancellationToken.None);
        Assert.Equal([last, copy], versions.Keys);
        Assert.Equal(["C", "A"], versions[copy].Keys);
        Assert.All(versions.Values.SelectMany(v => v.Values), v => Assert.Equal(string.Empty, v));

        var states = await store.GetRowsBatchAsync(asked[early], new PeriodKey(early), CancellationToken.None);
        Assert.Equal([last, copy], states.Keys);
        Assert.Equal([new RowState("C", r, string.Empty, true), new RowState("A", r + 3, string.Empty, false)], states[copy]);
        Assert.Equal(states[copy], await store.GetRowsAsync(copy, new PeriodKey(early), CancellationToken.None));

        // The tables of the months, asked out of order and with one between them that is not asked for.
        var tables = await store.GetTableInstancesOfPeriodsAsync(doc.DocumentId, [live, early, empty], CancellationToken.None);
        Assert.Equal([early, live, empty], tables.Keys.Order());
        Assert.Equal([gone, last, copy], tables[early].Select(t => t.TableInstanceId));
        Assert.Equal([null, null, 1L], tables[early].Select(t => t.SheetCopyId));
        Assert.All(tables[early], t => Assert.Equal((early, doc.DocumentId, doc.TemplateVersionId), (t.PeriodKey, t.DocumentId, t.TemplateVersionId)));
        Assert.Equal([doc.TableInstanceId], tables[live].Select(t => t.TableInstanceId));
        Assert.Empty(tables[empty]);
        foreach (var (month, found) in tables)
        {
            Assert.Equal(await store.GetTableInstancesAsync(doc.DocumentId, new PeriodKey(month), CancellationToken.None), found);
        }
    }

    /// <summary>
    /// The pages follow the document, not the archive: beside 440,000 rows of others in the same months they are those of the document alone.
    /// With the statistics of a small archive as well as with new ones.
    /// </summary>
    /// <remarks>
    /// The tables of others have numbers on both sides of those of the document, as in a month of many documents: no part of the compressed
    /// table can be left out by them. The rows of the document are compressed first, beside those of another year: a look-up costs what it does
    /// in a real archive, and the rows added later do not move them.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_year_costs_the_same_alone_and_beside_the_rows_of_others(bool freshStatistics)
    {
        const int Tables = 10;
        const int Months = 10;
        await AddOthersAsync(_year + 1, portion: 0);
        var own = await SeedAsync(Tables, Months);
        await ExecuteAsync("ALTER INDEX CCI_arc_TableRow ON arc.TableRow REORGANIZE WITH (COMPRESS_ALL_ROW_GROUPS = ON);");
        await ExecuteAsync("UPDATE STATISTICS arc.TableRow;");
        var alone = await CostAsync(own);
        for (var portion = 0; portion < 4; portion++)
        {
            await AddOthersAsync(own.Year, portion);
        }

        if (freshStatistics)
        {
            await ExecuteAsync("UPDATE STATISTICS arc.TableRow;");
        }

        var beside = await CostAsync(own);
        var plans = (await PlanCache.PlansAsync(sql.ConnectionString, "SELECT r.PeriodKey, r.TableInstanceId, r.Id, r.RowKey, r.IsOrphaned"))
            .Where(p => p.Contains("OPENJSON", StringComparison.Ordinal)).ToList();

        var report = $"alone {alone}; beside {4 * OtherRows} rows of others {beside}";
        output.WriteLine(report);

        // A search for each table may go a level or two deeper, a page more here and there.
        Assert.True(alone.Pages > 0 && beside.Pages <= alone.Pages + (2 * Tables * Months) + (alone.Pages / 10), report);
        Assert.NotEmpty(plans);
        Assert.All(plans, p => Assert.DoesNotContain(StepsToRows(p), step => step.Contains("Scan", StringComparison.Ordinal)));
    }

    /// <summary>How the plan gets to the rows of the archive: the names of its steps.</summary>
    private static List<string> StepsToRows(string plan)
    {
        XNamespace sp = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var steps = XDocument.Parse(plan).Descendants(sp + "RelOp")
            .Where(op => op.Elements().Elements(sp + "Object")
                .Any(o => (string?)o.Attribute("Schema") == "[arc]" && (string?)o.Attribute("Table") == "[TableRow]"))
            .Select(op => (string?)op.Attribute("PhysicalOp") ?? string.Empty)
            .ToList();
        Assert.NotEmpty(steps);
        return steps;
    }

    /// <summary>What the store did before: a month without live rows is read from the archive one table after another.</summary>
    private async Task<Dictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>> TableByTableAsync(
        EcrDbContext db, Dictionary<int, IReadOnlyList<long>> asked)
    {
        var hot = new RowStore(db, Loader(), new FixedClock());
        var archive = new ArchiveAwareCellReader(db);
        var result = new Dictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>();
        foreach (var (month, ids) in asked)
        {
            result[month] = await hot.GetRowIdsBatchAsync(ids, new PeriodKey(month), CancellationToken.None);
            if (result[month].Count > 0)
            {
                continue;
            }

            var archived = new Dictionary<long, IReadOnlyDictionary<string, long>>();
            foreach (var id in ids)
            {
                var rows = await archive.ReadArchivedRowIdsAsync(id, new PeriodKey(month), CancellationToken.None);
                if (rows.Count > 0)
                {
                    archived[id] = rows.ToDictionary(x => x.RowKey, x => x.Id, StringComparer.Ordinal);
                }
            }

            result[month] = archived;
        }

        return result;
    }

    /// <summary>Tables and rows in the order they are handed out.</summary>
    private static string Text(IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> tables)
        => string.Join('|', tables.Select(t => $"{t.Key}=" + string.Join(',', t.Value.Select(r => $"{r.Value}:{r.Key}"))));

    private async Task<int> CommandsAsync(string read, int tables, int months)
    {
        var seed = await SeedAsync(tables, months);
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        var store = Store(db);
        var first = seed.Tables.Keys.Min();
        var month = new PeriodKey(first);
        counter.Tally.Reset();
        var (found, expected) = read switch
        {
            "tables of the months" => (
                (await store.GetTableInstancesOfPeriodsAsync(seed.DocumentId, [.. seed.Tables.Keys], CancellationToken.None)).Sum(m => m.Value.Count),
                tables * months),
            "rows of the months" => (
                (await store.GetRowIdsOfPeriodsAsync(seed.Tables, CancellationToken.None)).Sum(m => m.Value.Sum(t => t.Value.Count)),
                tables * months * RowsPerTable),
            "wanted rows of the months" => (
                (await store.GetRowIdsOfKeysAsync(seed.Tables, Wanted(seed), CancellationToken.None)).Sum(m => m.Value.Sum(t => t.Value.Count)),
                tables * months),
            "rows of a month" => (
                (await store.GetRowIdsBatchAsync(seed.Tables[first], month, CancellationToken.None)).Sum(t => t.Value.Count), tables * RowsPerTable),
            "versions of a month" => (
                (await store.GetRowVersionsBatchAsync(seed.Tables[first], month, CancellationToken.None)).Sum(t => t.Value.Count), tables * RowsPerTable),
            "states of a month" => (
                (await store.GetRowsBatchAsync(seed.Tables[first], month, CancellationToken.None)).Sum(t => t.Value.Count), tables * RowsPerTable),
            _ => throw new ArgumentOutOfRangeException(nameof(read), read, null),
        };
        var commands = counter.Tally.Snapshot().Total;
        Assert.Equal(expected, found); // Few commands that read a part prove nothing.
        return commands;
    }

    private static List<RowKeyWant> Wanted(Seed seed)
        => [.. seed.Tables.SelectMany(m => m.Value.SelectMany(t => new RowKeyWant[] { new(m.Key, t, "R1"), new(m.Key, t, "NONE") }))];

    /// <summary>Sends the commands to the rows of the archive again and counts what they cost.</summary>
    private async Task<Cost> CostAsync(Seed seed)
    {
        var recorder = new Recorder();
        await using (var db = sql.CreateContext(recorder))
        {
            var found = await Store(db).GetRowIdsOfPeriodsAsync(seed.Tables, CancellationToken.None);
            Assert.Equal(seed.Tables.Sum(m => m.Value.Count) * RowsPerTable, found.Sum(m => m.Value.Sum(t => t.Value.Count)));
        }

        Assert.NotEmpty(recorder.Commands);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        foreach (var (text, parameters) in recorder.Commands)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO ON;\n{text};\nSET STATISTICS IO OFF;";
            command.Parameters.AddRange([.. parameters]);
            await command.ExecuteNonQueryAsync(); // The messages do not reach an asynchronous reader.
        }

        return new Cost(
            recorder.Commands.Count,
            messages.SelectMany(m => Reads().Matches(m)).Sum(m => Number(m, 1) + Number(m, 2)));

        static long Number(Match match, int group) => long.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>A document whose year lies in the archive. Each call takes a year of its own, two apart: the one between is that of others.</summary>
    private async Task<Seed> SeedAsync(int tables, int months)
    {
        var year = Interlocked.Add(ref _year, 2);
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        var loader = Loader();
        var instances = await loader.ReserveIdsAsync("doc.TableInstanceSeq", tables * months, CancellationToken.None);
        var rows = await loader.ReserveIdsAsync("doc.TableRowSeq", tables * months * RowsPerTable, CancellationToken.None);
        await ExecuteAsync($"""
            SELECT TOP ({tables * months * RowsPerTable}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) - 1 AS N
              INTO #n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {year * 100} + 1 + N / {tables}, {instances} + N, {doc.DocumentId}, {FirstTableDefId} + N % {tables}, '2020-01-01', '2020-01-01'
              FROM #n WHERE N < {tables * months};
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
            SELECT {year * 100} + 1 + N / {tables * RowsPerTable}, {rows} + N, {instances} + N / {RowsPerTable}, CONCAT(N'R', N % {RowsPerTable}), NULL,
                   N % {RowsPerTable} + 1, 0, '2020-01-01' FROM #n;
            """);
        return new Seed(
            year,
            doc.DocumentId,
            Enumerable.Range(0, months).ToDictionary(
                m => (year * 100) + 1 + m,
                m => (IReadOnlyList<long>)[.. Enumerable.Range(0, tables).Select(t => instances + (m * tables) + t)]));
    }

    /// <summary>Rows of tables nobody asks for, in ten months of a year. One thread, or each writes a part too small to be compressed.</summary>
    private Task AddOthersAsync(int year, int portion)
        => ExecuteAsync($"""
            INSERT INTO arc.TableRow WITH (TABLOCK) (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
            SELECT {year * 100} + 1 + n.N % 10, 8000000000 + n.N, IIF(n.N / 100 % 2 = 0, 8000000000 + n.N / 100, -n.N / 100), CONCAT(N'R', n.N % 100), NULL,
                   1, 0, '2020-01-01'
              FROM (SELECT TOP ({OtherRows}) {(long)portion * OtherRows} + CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) AS N
                      FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
            OPTION (MAXDOP 1);
            """);

    private RowStore Store(EcrDbContext db) => new(db, Loader(), new FixedClock(), new ArchiveAwareCellReader(db));

    private BulkCellLoader Loader() => new(sql.ConnectionString, 1000);

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }

    [GeneratedRegex(@"Table 'TableRow'\. Scan count \d+, logical reads (\d+).*?lob logical reads (\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Reads();

    /// <summary>The tables of the document in each month of its archived year.</summary>
    private sealed record Seed(int Year, long DocumentId, Dictionary<int, IReadOnlyList<long>> Tables);

    private sealed record Cost(int Commands, long Pages)
    {
        public override string ToString() => $"{Commands} commands, {Pages} pages";
    }

    /// <summary>Keeps the commands that read the rows of the archive.</summary>
    private sealed class Recorder : DbCommandInterceptor
    {
        public List<(string Text, List<SqlParameter> Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("arc.TableRow", StringComparison.Ordinal))
            {
                Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FixedClock : Domain.Abstractions.IClock
    {
        public DateTime UtcNow { get; } = new(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc);
    }
}
