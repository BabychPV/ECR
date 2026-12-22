using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging PR 1 (AC-P): the cost of opening a table (<c>/compact?rows=pageRows</c>) and of one page
/// (<c>GET …/rows</c>) does not grow with the table. Tables of 300, 6 500 and 10 000 rows x 60 columns, every cell
/// filled: SQL commands and response bytes are EQUAL (bytes compared with every digit run as one digit, because ids,
/// codes and <c>totalRows</c> differ in length between documents), page fetch p95 is within 200 ms (budget
/// 14-performance §2.0 row 4), and the logical reads of the page's SQL (replayed with <c>SET STATISTICS IO ON</c>)
/// grow only by the index-only row-order read, not by a lookup per row.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class TableRowsPagingCeilingTests(PagingDatabase database, ITestOutputHelper output)
    : IClassFixture<PagingDatabase>
{
    private readonly SqlServerFixture sql = database.Sql;
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Fact]
    public async Task Open_and_page_cost_the_same_commands_and_bytes_at_300_6500_and_10000_rows()
    {
        var sizes = new[] { 300, 6500, 10_000 };
        var docs = new List<(int Rows, TestDocument Doc, string User)>();
        foreach (var rows in sizes)
        {
            var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, rows, yearly: false).ConfigureAwait(true);
            docs.Add((rows, doc, (await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true)).User));
        }

        using var app = new EcrApiFactory(sql);
        app.Server.PreserveExecutionContext = true;
        var captured = new List<SqlCommand>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true })
            {
                return false;
            }

            lock (captured)
            {
                captured.Add(((SqlCommand)command).Clone());
            }

            return true;
        });

        var results = new List<(int Rows, int OpenCommands, int OpenBytes, int PageCommands, int PageBytes, double P95, Dictionary<string, long> Reads)>();
        foreach (var (rows, doc, user) in docs)
        {
            using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
            var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
            var open = $"{table}/compact?rows=100";
            var page = $"{table}/rows?from=100&count=100";
            await GetBodyAsync(client, open).ConfigureAwait(true);
            await GetBodyAsync(client, page).ConfigureAwait(true);

            // A cache that expires between the warm-up and the measurement (a slow, loaded run) can only add commands, never
            // remove them: the fewest of three tries is the steady-state cost.
            var (openCommands, openBody, _) = await MeasureAsync(counter, captured, client, open).ConfigureAwait(true);
            var (pageCommands, pageBody, pageSql) = await MeasureAsync(counter, captured, client, page).ConfigureAwait(true);
            for (var retry = 0; retry < 2; retry++)
            {
                var openAgain = await MeasureAsync(counter, captured, client, open).ConfigureAwait(true);
                if (openAgain.Item1 < openCommands)
                {
                    (openCommands, openBody, _) = openAgain;
                }

                var pageAgain = await MeasureAsync(counter, captured, client, page).ConfigureAwait(true);
                if (pageAgain.Item1 < pageCommands)
                {
                    (pageCommands, pageBody, pageSql) = pageAgain;
                }
            }

            var pageTally = counter.Tally.Snapshot().Format();
            var reads = await LogicalReadsAsync(pageSql).ConfigureAwait(true);
            output.WriteLine(pageTally);

            var random = new Random(rows);
            var times = new List<double>();
            for (var i = 0; i < 40; i++)
            {
                var clock = Stopwatch.StartNew();
                await GetBodyAsync(client, $"{table}/rows?from={random.Next(0, rows - 100)}&count=100").ConfigureAwait(true);
                times.Add(clock.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            results.Add((rows, openCommands, Normalized(openBody), pageCommands, Normalized(pageBody),
                times[(int)Math.Ceiling(times.Count * 0.95) - 1], reads));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{rows} rows: open {openCommands} commands {openBody.Length} B; page {pageCommands} commands {pageBody.Length} B; "
                + $"page p95 {results[^1].P95:0} ms; page logical reads {string.Join(", ", reads.Select(r => $"{r.Key} {r.Value}"))}"));
        }

        var small = results[0];
        Assert.All(results, r => Assert.Equal((small.OpenCommands, small.OpenBytes, small.PageCommands, small.PageBytes),
            (r.OpenCommands, r.OpenBytes, r.PageCommands, r.PageBytes)));
        Assert.All(results, r => Assert.True(r.P95 <= 200, $"{r.Rows} rows: page p95 {r.P95:0} ms > 200 ms"));

        // Index-only order read: + about one page per few hundred rows; a key lookup per row would add >= 2 reads per row.
        var largest = results[^1];
        var growth = largest.Reads.GetValueOrDefault("TableRow") - small.Reads.GetValueOrDefault("TableRow");
        Assert.True(growth <= (largest.Rows - small.Rows) / 20, $"TableRow logical reads grew by {growth}");
    }

    private static async Task<(int Commands, string Body, List<SqlCommand> Sql)> MeasureAsync(
        SqlClientCommandCounter counter, List<SqlCommand> captured, HttpClient client, string url)
    {
        counter.Tally.Reset();
        lock (captured)
        {
            captured.Clear();
        }

        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        string body;
        try
        {
            body = await GetBodyAsync(client, url).ConfigureAwait(false);
        }
        finally
        {
            flag.Value = false;
            Measuring.Value = null;
        }

        counter.AssertObserved();
        lock (captured)
        {
            return (counter.Tally.Snapshot().Total, body, [.. captured]);
        }
    }

    private static async Task<string> GetBodyAsync(HttpClient client, string url)
    {
        using var json = await TableRowsPagingApiTests.GetAsync(client, url).ConfigureAwait(false);
        return json.RootElement.GetRawText();
    }

    /// <summary>Length with opaque base64 (row versions, token) dropped and every digit run as one digit.</summary>
    private static int Normalized(string body) => DigitRun().Replace(Opaque().Replace(body, "\"\""), "0").Length;

    /// <summary>Replays the read commands of one request with <c>SET STATISTICS IO ON</c>; logical reads per table.</summary>
    private async Task<Dictionary<string, long>> LogicalReadsAsync(List<SqlCommand> commands)
    {
        var reads = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        connection.InfoMessage += (_, e) =>
        {
            foreach (Match m in IoLine().Matches(e.Message))
            {
                reads[m.Groups[1].Value] = reads.GetValueOrDefault(m.Groups[1].Value) + long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            }
        };
        await using (var on = new SqlCommand("SET STATISTICS IO ON", connection))
        {
            await on.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        foreach (var command in commands.Where(c => !Writes().IsMatch(c.CommandText)))
        {
            command.Connection = connection;
            command.Transaction = null;
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            do
            {
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                }
            }
            while (await reader.NextResultAsync().ConfigureAwait(false));
        }

        return reads;
    }

    [GeneratedRegex(@"""(?:v|rowVersion|rowsetToken)"":""[^""]*""")]
    private static partial Regex Opaque();

    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitRun();

    [GeneratedRegex(@"Table '([^']+)'\. Scan count \d+, logical reads (\d+)")]
    private static partial Regex IoLine();

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|SET)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Writes();
}
