using System.Globalization;
using System.Text.Json;
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;
using static Ecr.Api.Tests.PagedOpenLoadKit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging AC-P: N = 1, 10, 100 users open the same large table at once (synthetic 6 500 rows x 62 columns,
/// every cell filled), before and after server-side paging.
/// <list type="bullet">
/// <item><b>Before</b> - what the grid does today: the first screen (<c>/compact?rows=100</c>), then the whole table
/// (<c>/compact</c>). The full <c>GET tables/{id}</c> of #1415 stays in <see cref="TableFilterConcurrentUsersLoadTests"/>.</item>
/// <item><b>After</b> - the paged open (<c>/compact?rows=pageRows</c>, one request: frame + page 0), the totals request that
/// follows the first screen, and one page fetch while scrolling (<c>GET …/rows?from&amp;count&amp;rowset</c>).</item>
/// </list>
/// For each: p50/p95, HTTP requests and response bytes counted on the server, SQL commands by category per user.
/// </summary>
/// <remarks>
/// Own database (<c>_paging100</c>), seeded once for both facts and dropped at the end. Full size with
/// <c>ECR_PERF_FILTER100=1</c> (run locally); CI runs the same N = 1/10/100 on 650 rows.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Perf", "TableFilter100")]
public sealed class TablePagedOpenConcurrentUsersLoadTests(PagedOpenLoadDatabase data, ITestOutputHelper output)
    : IClassFixture<PagedOpenLoadDatabase>
{
    private static readonly int[] UserCounts = [1, 10, 100];

    /// <summary>Budget of one page fetch (14-performance §2.0 row 4).</summary>
    private const double PageBudgetMs = 200;

    private const string OpenPhase = "(a) paged open";
    private const string PagePhase = "(b) page fetch";
    private const string TotalsPhase = "(c) totals";
    private const string FirstScreenPhase = "(d) open + totals together";

    [Fact]
    public async Task Before_grid_open_reads_the_whole_table_per_user()
    {
        using var app = NewHost(data.Sql);
        var clients = await SignInAllAsync(app).ConfigureAwait(true);
        try
        {
            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
            var head = $"{data.Table}/compact?rows=100";
            var whole = $"{data.Table}/compact";
            using (var json = JsonDocument.Parse(await GetAsync(app, clients[0], whole).ConfigureAwait(true)))
            {
                Assert.Equal(data.Rows, json.RootElement.GetProperty("rows").GetArrayLength());
            }

            // Warm-up outside the measurement: the whole table once (JIT, plan cache), the head per user (per-user caches).
            // 100 concurrent whole tables as a warm-up would be a second measurement of the same thing.
            await Task.WhenAll(clients.Select(c => GetAsync(app, c, head))).ConfigureAwait(true);
            var wire = await BrotliBytesAsync(clients[0], whole).ConfigureAwait(true);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"before: {data.Rows} rows x {data.Columns} columns; whole /compact Brotli {wire / 1024} KB on the wire"));

            var phases = new List<(string What, Phase Phase)>();
            foreach (var n in UserCounts)
            {
                phases.Add(("open (head + whole)", await MeasureAsync(counter, clients.Take(n).ToList(), async (c, _) =>
                {
                    await GetAsync(app, c, head).ConfigureAwait(false);
                    await GetAsync(app, c, whole).ConfigureAwait(false);
                }).ConfigureAwait(true)));
            }

            Report(phases);
            AssertNoGrowth(phases, requestsPerUser: 2);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task Paged_open_and_page_fetch_cost_per_user_do_not_grow_with_concurrent_users()
    {
        using var app = NewHost(data.Sql);
        var clients = await SignInAllAsync(app).ConfigureAwait(true);
        try
        {
            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
            var (pageRows, token, totalRows) = await FrameAsync(app, clients[0], data.Table).ConfigureAwait(true);
            Assert.Equal(data.Rows, totalRows);
            Assert.True(pageRows < data.Rows, $"page {pageRows} rows is not smaller than the table ({data.Rows})");
            var open = $"{data.Table}/compact?rows={pageRows}";
            var totals = $"{data.Table}/totals";

            // A different page per user, spread over the table, never the first one (that came with the open).
            string Page(int user) => string.Create(CultureInfo.InvariantCulture,
                $"{data.Table}/rows?from={pageRows + (user * 997 % Math.Max(1, data.Rows - 2 * pageRows))}&count={pageRows}&rowset={Uri.EscapeDataString(token)}");

            using (var json = JsonDocument.Parse(await GetAsync(app, clients[0], open).ConfigureAwait(true)))
            {
                Assert.Equal(pageRows, json.RootElement.GetProperty("rows").GetArrayLength());
            }

            using (var json = JsonDocument.Parse(await GetAsync(app, clients[0], Page(1)).ConfigureAwait(true)))
            {
                Assert.False(json.RootElement.GetProperty("rowsetChanged").GetBoolean());
                Assert.Equal(pageRows, json.RootElement.GetProperty("page").GetProperty("rows").GetArrayLength());
            }

            // Warm-up outside the measurement: JIT, plan cache, per-user caches.
            await Task.WhenAll(clients.Select(async (c, i) =>
            {
                await GetAsync(app, c, open).ConfigureAwait(false);
                await GetAsync(app, c, totals).ConfigureAwait(false);
                await GetAsync(app, c, Page(i)).ConfigureAwait(false);
            })).ConfigureAwait(true);
            var wire = await BrotliBytesAsync(clients[0], open).ConfigureAwait(true);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"after: {data.Rows} rows x {data.Columns} columns, pageRows {pageRows}; open Brotli {wire / 1024.0:0.#} KB on the wire"));

            // (a) the open, (b) a page fetch, (c) totals, each alone; (d) the whole first screen as a real user makes it: the
            // open and the totals request that follows it, both in flight together. Every phase is reported separately.
            var phases = new List<(string What, Phase Phase)>();
            foreach (var n in UserCounts)
            {
                var some = clients.Take(n).ToList();
                phases.Add((OpenPhase, await MeasureAsync(counter, some, (c, _) => GetAsync(app, c, open)).ConfigureAwait(true)));
                phases.Add((PagePhase, await MeasureAsync(counter, some, (c, i) => GetAsync(app, c, Page(i))).ConfigureAwait(true)));
                phases.Add((TotalsPhase, await MeasureAsync(counter, some, (c, _) => GetAsync(app, c, totals)).ConfigureAwait(true)));
                phases.Add((FirstScreenPhase, await MeasureAsync(counter, some, (c, _) =>
                    Task.WhenAll(GetAsync(app, c, open), GetAsync(app, c, totals))).ConfigureAwait(true)));
            }

            Report(phases);
            List<(string What, Phase Phase)> Of(string what) => phases.Where(p => p.What == what).ToList();

            // Asserted in CI: requests per user fixed, SQL commands per user never above the single-user cost, and the
            // same bytes per user whatever N is (every user gets the same open and the same totals).
            AssertNoGrowth(Of(OpenPhase), requestsPerUser: 1);
            AssertNoGrowth(Of(PagePhase), requestsPerUser: 1);
            AssertNoGrowth(Of(TotalsPhase), requestsPerUser: 1);
            AssertNoGrowth(Of(FirstScreenPhase), requestsPerUser: 2);
            foreach (var what in new[] { OpenPhase, TotalsPhase, FirstScreenPhase })
            {
                var list = Of(what);
                Assert.All(list, o => Assert.True(list[0].Phase.Bytes == o.Phase.Bytes / o.Phase.Users,
                    $"{what} N={o.Phase.Users}: {o.Phase.Bytes / o.Phase.Users} B per user, {list[0].Phase.Bytes} B alone"));
            }

            // Wall clock is opt-in (ECR_PERF_ASSERT_TIME=1, on a quiet machine): page fetch p95 within budget for a user
            // scrolling alone. At 10/100 users it is reported - one machine runs the server, SQL Server and every client.
            if (Environment.GetEnvironmentVariable("ECR_PERF_ASSERT_TIME") is "1")
            {
                var single = Of(PagePhase)[0].Phase;
                Assert.True(single.P95 <= PageBudgetMs, $"page fetch p95 {single.P95:0} ms > {PageBudgetMs:0} ms");
            }
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }

    private async Task<List<HttpClient>> SignInAllAsync(EcrApiFactory app)
    {
        var clients = new List<HttpClient>();
        foreach (var user in data.Users)
        {
            clients.Add(await SignInAsync(app, user).ConfigureAwait(true));
        }

        return clients;
    }

    private void Report(List<(string What, Phase Phase)> phases)
    {
        output.WriteLine(Header);
        foreach (var (what, phase) in phases)
        {
            output.WriteLine(Row(what, phase));
        }

        // Per-category breakdown, so a category that grows with N (or with wall time) is visible by name.
        foreach (var group in phases.GroupBy(p => p.What))
        {
            foreach (var category in group.SelectMany(b => b.Phase.Sql.Categories.Select(c => c.Category)).Distinct().Order(StringComparer.Ordinal))
            {
                output.WriteLine($"{group.Key}: {category} | " + string.Join(" | ", group.Select(b => string.Create(CultureInfo.InvariantCulture,
                    $"N={b.Phase.Users}: {b.Phase.Sql[category]} ({(double)b.Phase.Sql[category] / b.Phase.Users:0.##}/user)"))));
            }
        }
    }

    /// <summary>Requests per user are fixed and SQL commands per user at N users never exceed the single-user cost.</summary>
    private static void AssertNoGrowth(List<(string What, Phase Phase)> phases, int requestsPerUser)
    {
        var oneUser = phases[0].Phase.Sql.Total;
        foreach (var (what, p) in phases)
        {
            Assert.True(p.Requests == p.Users * requestsPerUser, $"{what} N={p.Users}: the server received {p.Requests} requests");
            Assert.True(p.Sql.Total <= oneUser * p.Users,
                what + ": " + string.Join(", ", phases.Select(x => $"N={x.Phase.Users}: {x.Phase.Sql.Total} commands")));
        }
    }
}

/// <summary>Own database with one synthetic document (6 500 x 62 full size, 650 x 62 in CI) and 100 readers; dropped at the end.</summary>
public sealed class PagedOpenLoadDatabase : IAsyncLifetime
{
    public SqlServerFixture Sql { get; } = SqlServerFixture.WithOwnDatabase("_paging100");

    public int Rows { get; } = FullSize ? 6500 : 650;

    public int Columns => 62;

    public string Table { get; private set; } = string.Empty;

    public IReadOnlyList<string> Users { get; private set; } = [];

    public async Task InitializeAsync()
    {
        await Sql.InitializeAsync().ConfigureAwait(false);
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var document = await SeedDocumentAsync(builder, Rows, Columns).ConfigureAwait(false);
        Table = $"/api/v1/documents/{document.DocumentId}/tables/{document.TableInstanceId}";
        Users = await NewUsersAsync(builder, [document], 100).ConfigureAwait(false);
    }

    public async Task DisposeAsync()
    {
        await Sql.DisposeAsync().ConfigureAwait(false);
        await DropAsync(Sql).ConfigureAwait(false);
    }
}
