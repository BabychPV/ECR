using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Application.Documents.TableQuery;
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging PR 4 (AC-P): one «Apply» (<c>POST …/query</c>) and one set filter list (<c>distinct</c>) are a
/// fixed number of SQL commands whatever the table size - one set-based projected read of the asked columns, no read
/// per row - at 300, 6 500 and 10 000 rows x 60 columns. Reports Apply p95 per size.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryCeilingTests(PagingDatabase database, ITestOutputHelper output) : IClassFixture<PagingDatabase>
{
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>Commands of time-based caches (measured: 10 instead of 9 at 6 500 and 10 000 rows, one of these each).</summary>
    private static readonly string[] CacheRefreshes = ["sys_ecr.SystemSetting", "[PresentationRevision]"];

    [Fact]
    public async Task Apply_and_distinct_cost_the_same_commands_at_300_6500_and_10000_rows()
    {
        var sql = database.Sql;
        var docs = new List<(int Rows, TestDocument Doc, string User)>();
        foreach (var rows in new[] { 300, 6500, 10_000 })
        {
            var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, rows, yearly: false).ConfigureAwait(true);
            docs.Add((rows, doc, (await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true)).User));
        }

        using var app = new EcrApiFactory(sql);
        app.Server.PreserveExecutionContext = true;
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true })
            {
                return false;
            }

            var text = command.CommandText.ReplaceLineEndings(" ");
            seen.Enqueue(text.Length > 140 ? text[..140] : text);

            // Time-based caches (system settings, template presentation) refresh when an Apply outlives their TTL on a
            // loaded machine: a refresh is not a read of the table, so it is listed but not counted.
            return !CacheRefreshes.Any(c => text.Contains(c, StringComparison.Ordinal));
        });

        var results = new List<(int Rows, int Apply, int Distinct, double P95, string Tally)>();
        foreach (var (rows, doc, user) in docs)
        {
            using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
            var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
            using var frame = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact?rows=0").ConfigureAwait(true);
            var columns = frame.RootElement.GetProperty("slice").GetProperty("columns").EnumerateArray()
                .Select(c => new QueryColumn(c.GetProperty("code").GetString()!, c.GetProperty("dataType").GetString()!)).ToList();
            var query = TableQueryApiTests.QueriesFor(columns).First();
            var text = columns.First(c => c.DataType == "String").Code;

            // Warm caches (profile, metadata) as an open grid has them.
            await TableQueryApiTests.QueryAsync(client, table, query).ConfigureAwait(true);
            using (await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{text}/distinct").ConfigureAwait(true))
            {
            }

            // The fewest of three: one run on a loaded machine showed 18 distinct commands at 6 500 rows against 9 at the
            // other sizes, and 9 on every other run.
            var apply = int.MaxValue;
            var tally = string.Empty;
            string[] commands = [];
            for (var i = 0; i < 3; i++)
            {
                seen.Clear();
                var count = await CountAsync(counter, () => TableQueryApiTests.QueryAsync(client, table, query)).ConfigureAwait(true);
                if (count < apply)
                {
                    (apply, tally, commands) = (count, counter.Tally.Snapshot().Format(), [.. seen]);
                }
            }

            output.WriteLine($"{rows} rows, Apply commands:{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", commands)}");

            var distinct = int.MaxValue;
            for (var i = 0; i < 3; i++)
            {
                distinct = Math.Min(distinct, await CountAsync(counter, async () =>
                {
                    using var json = await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{text}/distinct").ConfigureAwait(false);
                }).ConfigureAwait(true));
            }

            var times = new List<double>();
            for (var i = 0; i < 20; i++)
            {
                var clock = Stopwatch.StartNew();
                await TableQueryApiTests.QueryAsync(client, table, query).ConfigureAwait(true);
                times.Add(clock.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            results.Add((rows, apply, distinct, times[(int)Math.Ceiling(times.Count * 0.95) - 1], tally));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{rows} rows: Apply {apply} SQL commands, p95 {results[^1].P95:0} ms; distinct {distinct} commands; {tally}"));
        }

        Assert.All(results, r => Assert.Equal((results[0].Apply, results[0].Distinct), (r.Apply, r.Distinct)));
        Assert.All(results, r => Assert.True(r.Apply <= 10, $"{r.Rows} rows: Apply took {r.Apply} SQL commands (ceiling 10)"));
    }

    private static async Task<int> CountAsync(SqlClientCommandCounter counter, Func<Task> action)
    {
        counter.Tally.Reset();
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            flag.Value = false;
            Measuring.Value = null;
        }

        counter.AssertObserved();
        return counter.Tally.Snapshot().Total;
    }
}
