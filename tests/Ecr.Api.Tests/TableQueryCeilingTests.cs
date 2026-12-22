using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Application.Documents.TableQuery;
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging PR 4 (AC-P): one Apply and one distinct cost the same SQL commands at 300, 6 500 and 10 000 rows x 60
/// columns - warm (caches as an open grid has them) and cold (first Apply after a cache drop) - and a warm Apply takes at
/// most 13, totals included; a year-layout table (month columns, Q-17 routing) at most 15. Every command counts: the caches are pinned (<see cref="PinnedCaches"/>), so one measurement is exact.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryCeilingTests(PagingDatabase database, ITestOutputHelper output) : IClassFixture<PagingDatabase>
{
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Theory]
    [InlineData(false, new[] { 300, 6500, 10_000 })]
    [InlineData(true, new[] { 300, 6500 })]
    public async Task Apply_and_distinct_cost_the_same_commands_at_every_size(bool yearly, int[] sizes)
    {
        var sql = database.Sql;
        var docs = new List<(int Rows, TestDocument Doc, string User)>();
        foreach (var rows in sizes)
        {
            var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, rows, yearly).ConfigureAwait(true);
            docs.Add((rows, doc, (await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true)).User));
        }

        using var app = PinnedCaches.Create(sql);
        app.Server.PreserveExecutionContext = true;
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });

        var results = new List<(int Rows, int Apply, int Distinct, int Cold, double P95)>();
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

            var apply = await CountAsync(counter, () => TableQueryApiTests.QueryAsync(client, table, query)).ConfigureAwait(true);
            var tally = counter.Tally.Snapshot().Format();
            var distinct = await CountAsync(counter, async () =>
            {
                using var json = await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{text}/distinct").ConfigureAwait(false);
            }).ConfigureAwait(true);

            var times = new List<double>();
            for (var i = 0; i < 20; i++)
            {
                var clock = Stopwatch.StartNew();
                await TableQueryApiTests.QueryAsync(client, table, query).ConfigureAwait(true);
                times.Add(clock.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            // Cold: the user's first Apply after a restart or a cache drop - more commands, but as many as for a small table.
            PinnedCaches.Drop(app);
            var cold = await CountAsync(counter, () => TableQueryApiTests.QueryAsync(client, table, query)).ConfigureAwait(true);
            var coldTally = counter.Tally.Snapshot().Format();

            results.Add((rows, apply, distinct, cold, times[(int)Math.Ceiling(times.Count * 0.95) - 1]));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{rows} rows: Apply {apply} SQL commands (cold {cold}), p95 {results[^1].P95:0} ms; distinct {distinct} commands"));
            output.WriteLine($"warm: {tally}{Environment.NewLine}cold: {coldTally}");
        }

        Assert.All(results, r => Assert.Equal(
            (results[0].Apply, results[0].Distinct, results[0].Cold), (r.Apply, r.Distinct, r.Cold)));

        // Apply: 9 for the view (as distinct) + 4 for the totals of its rows (version mark, archive check, sums, version state).
        // Q-17 routing adds two to both, whatever the size: the document's routing and the calendar of its year.
        var routing = yearly ? 2 : 0;
        Assert.All(results, r => Assert.True(r.Apply <= 13 + routing, $"{r.Rows} rows: Apply took {r.Apply} SQL commands (ceiling {13 + routing})"));
        Assert.All(results, r => Assert.True(r.Distinct <= 9 + routing, $"{r.Rows} rows: distinct took {r.Distinct} SQL commands (ceiling {9 + routing})"));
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
