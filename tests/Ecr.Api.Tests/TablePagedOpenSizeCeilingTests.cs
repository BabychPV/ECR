using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;
using static Ecr.Api.Tests.PagedOpenLoadKit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging AC-P ceiling: the cost of OPENING a table does not grow with the table. Tables of 300, 6 500 and
/// 10 000 rows x 62 columns (full size; 300 / 650 / 1 000 in CI), every cell filled, one reader:
/// <list type="bullet">
/// <item><b>before</b> - the whole table as the grid reads it today (<c>/compact</c>): commands, bytes, logical reads,
/// reported (they grow with rows, which is the defect);</item>
/// <item><b>after</b> - the paged open (<c>/compact?rows=pageRows</c>) and one page (<c>GET …/rows</c>): SQL commands
/// and response bytes are EQUAL across the sizes (bytes compared with every digit run as one digit, because ids and
/// <c>totalRows</c> differ in length), logical reads replayed with <c>SET STATISTICS IO ON</c> and reported.</item>
/// </list>
/// The page-only ceiling with its logical-read bound is <c>TableRowsPagingCeilingTests</c> (PR 1); this class adds the
/// open at the real page size and the before numbers.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Perf", "TableFilter100")]
public sealed class TablePagedOpenSizeCeilingTests(PagedOpenSizesDatabase data, ITestOutputHelper output)
    : IClassFixture<PagedOpenSizesDatabase>
{
    [Fact]
    public async Task Before_whole_table_open_grows_with_rows()
    {
        using var app = NewHost(data.Sql);
        using var client = await SignInAsync(app, data.User).ConfigureAwait(true);
        var results = new List<Measured>();
        foreach (var (rows, table) in data.Tables)
        {
            results.Add(await MeasureOneAsync(app, client, rows, $"{table}/compact").ConfigureAwait(true));
        }

        Write("before: whole /compact", results);

        // The defect this work removes: bytes of an open grow with the table. At least half as fast as its rows, whatever sizes are measured.
        Assert.True(results[^1].Bytes * 2L * results[0].Rows > (long)results[0].Bytes * results[^1].Rows, $"whole table: {results[0].Bytes} B at {results[0].Rows} rows, {results[^1].Bytes} B at {results[^1].Rows}");
    }

    [Fact]
    public async Task Paged_open_and_page_cost_equal_commands_and_bytes_at_every_size()
    {
        using var app = NewHost(data.Sql);
        using var client = await SignInAsync(app, data.User).ConfigureAwait(true);
        var opens = new List<Measured>();
        var pages = new List<Measured>();
        var totals = new List<Measured>();
        foreach (var (rows, table) in data.Tables)
        {
            var (pageRows, token, _) = await FrameAsync(app, client, table).ConfigureAwait(true);
            Assert.True(pageRows * 2 < rows, $"{rows} rows: page {pageRows} is not smaller than half the table");
            opens.Add(await FewestAsync(app, client, rows, $"{table}/compact?rows={pageRows}").ConfigureAwait(true));
            pages.Add(await FewestAsync(app, client, rows, string.Create(CultureInfo.InvariantCulture,
                $"{table}/rows?from={rows / 2}&count={pageRows}&rowset={Uri.EscapeDataString(token)}")).ConfigureAwait(true));
            totals.Add(await FewestAsync(app, client, rows, $"{table}/totals").ConfigureAwait(true));
        }

        Write("after: paged open", opens);
        Write("after: page fetch", pages);
        Write("after: totals (reads every row by design, §4)", totals);
        foreach (var list in new[] { opens, pages })
        {
            Assert.All(list, r => Assert.True((list[0].Commands, list[0].Normalized) == (r.Commands, r.Normalized),
                $"{r.Commands} commands vs {list[0].Commands}; {FirstDifference(list[0], r)}"));
        }

        // Totals read the whole table (in chunks), so their SQL and reads grow with rows and are reported above; the
        // response is one totals row, so its size does not grow.
        Assert.All(totals, r => Assert.True(totals[0].Normalized == r.Normalized, FirstDifference(totals[0], r)));
    }

    private void Write(string what, List<Measured> results)
    {
        output.WriteLine($"{what}: rows | SQL commands | bytes | normalized bytes | ms | logical reads (replayed/skipped commands)");
        foreach (var r in results)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Rows} | {r.Commands} | {r.Bytes} | {r.Normalized} | {r.Ms:0} | total {r.Reads.Values.Sum()}: {FormatReads(r.Reads)} ({r.Replayed}/{r.Skipped})"));
        }
    }

    /// <summary>One warmed request, measured: commands, bytes, time, and logical reads of its replayed SQL.</summary>
    private async Task<Measured> MeasureOneAsync(EcrApiFactory app, HttpClient client, int rows, string url)
    {
        await GetAsync(app, client, url).ConfigureAwait(true);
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
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string body;
        try
        {
            body = await GetAsync(app, client, url).ConfigureAwait(true);
        }
        finally
        {
            clock.Stop();
            flag.Value = false;
            Measuring.Value = null;
        }

        counter.AssertObserved();
        var (reads, replayed, skipped) = await LogicalReadsAsync(data.Sql.ConnectionString, captured).ConfigureAwait(true);
        return new Measured(rows, counter.Tally.Snapshot().Total, body.Length, Normalized(body), clock.Elapsed.TotalMilliseconds, reads, replayed, skipped, Shape(body));
    }

    /// <summary>
    /// Three measurements, the one with the fewest SQL commands kept (as TableRowsPagingCeilingTests): a per-host cache that
    /// expires during one of them is not a cost of the request.
    /// </summary>
    private async Task<Measured> FewestAsync(EcrApiFactory app, HttpClient client, int rows, string url)
    {
        Measured? best = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var run = await MeasureOneAsync(app, client, rows, url).ConfigureAwait(true);
            best = best is null || run.Commands < best.Commands ? run : best;
        }

        return best!;
    }
    private sealed record Measured(int Rows, int Commands, int Bytes, int Normalized, double Ms, Dictionary<string, long> Reads, int Replayed, int Skipped, string Shape);

    /// <summary>Where two normalized responses first differ (±60 chars of each), for a failure message.</summary>
    private static string FirstDifference(Measured a, Measured b)
    {
        var at = 0;
        while (at < a.Shape.Length && at < b.Shape.Length && a.Shape[at] == b.Shape[at])
        {
            at++;
        }

        string Around(string s) => s.Substring(Math.Max(0, at - 60), Math.Min(s.Length, at + 60) - Math.Max(0, at - 60));
        return string.Create(CultureInfo.InvariantCulture, $"{a.Rows} rows vs {b.Rows} rows differ at {at}: «{Around(a.Shape)}» vs «{Around(b.Shape)}»");
    }
}

/// <summary>Own database with three synthetic documents (300 / 6 500 / 10 000 rows x 62; 300 / 650 / 1 000 in CI) and one reader.</summary>
public sealed class PagedOpenSizesDatabase : IAsyncLifetime
{
    public SqlServerFixture Sql { get; } = SqlServerFixture.WithOwnDatabase("_pagingsizes");

    public IReadOnlyList<(int Rows, string Table)> Tables { get; private set; } = [];

    public string User { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        await Sql.InitializeAsync().ConfigureAwait(false);
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var documents = new List<TestDocument>();
        var tables = new List<(int, string)>();
        foreach (var rows in FullSize ? new[] { 300, 6500, 10_000 } : [300, 650, 1000])
        {
            var document = await SeedDocumentAsync(builder, rows, 62).ConfigureAwait(false);
            documents.Add(document);
            tables.Add((rows, $"/api/v1/documents/{document.DocumentId}/tables/{document.TableInstanceId}"));
        }

        Tables = tables;
        User = (await NewUsersAsync(builder, documents, 1).ConfigureAwait(false))[0];
    }

    public async Task DisposeAsync()
    {
        await Sql.DisposeAsync().ConfigureAwait(false);
        await DropAsync(Sql).ConfigureAwait(false);
    }
}
