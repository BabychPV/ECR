using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Internal;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging (AC-P): what opening a table (<c>/compact?rows=pageRows</c>), one page (<c>GET …/rows</c>) and the
/// totals row (<c>GET …/totals</c>) cost at 300, 6 500 and 10 000 rows x 60 columns, every cell filled.
/// </summary>
/// <remarks>
/// Always asserted: SQL commands (equal for every size and under a ceiling, warm and after a cache drop), response bytes
/// (every digit run as one digit, because ids, codes and <c>totalRows</c> differ in length between documents) and the
/// logical reads of the page's SQL (replayed with <c>SET STATISTICS IO</c>): bounded, growing only by the index-only row
/// order, and the same whatever plan was cached first.
/// <para>
/// One exact measurement, no retries: the documents are on a PUBLISHED template version, the cache windows are 30 min, and
/// the clocks of the host and of its memory cache stand still, because some windows are constants (idle timeout 30 s, project
/// window defaults 60 s): nothing expires between warm-up and measurement however slow the run is.
/// </para>
/// <para>
/// Wall clock (page p95 within 200 ms, 14-performance §2.0 row 4) is asserted only with <c>ECR_PERF_PAGING=1</c>: on a shared
/// runner it measures the neighbours. The times are always printed.
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class TableRowsPagingCeilingTests(PagingDatabase database, ITestOutputHelper output)
    : IClassFixture<PagingDatabase>
{
    /// <summary>
    /// Commands of one page, caches warm. The design target was 10; the 13 are rights (profile, document, read scope, sheet
    /// state with locks and assignments, period rules), the instance, the archive check, the row order, row versions, cells,
    /// and three per-cell marks (conditional formats, out-of-window edits, cell styles).
    /// </summary>
    private const int PageCommandCeiling = 13;

    /// <summary>Commands of an open, caches warm (design §8: ≤ 26).</summary>
    private const int OpenCommandCeiling = 17;

    /// <summary>Commands of the totals row, caches warm, nobody editing.</summary>
    private const int TotalsCommandCeiling = 9;

    private static readonly bool AssertWallClock = Environment.GetEnvironmentVariable("ECR_PERF_PAGING") is "1";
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
            await PublishAsync(doc).ConfigureAwait(true);
            docs.Add((rows, doc, (await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true)).User));
        }

        var window = TimeSpan.FromMinutes(30);
        using var app = new EcrApiFactory(sql, stampCacheSeconds: (int)window.TotalSeconds)
        {
            ExtraServices = services =>
            {
                services.AddSingleton(new CacheLifetimes(window, window, window));
                services.AddSingleton<IClock>(new TestClock(DateTime.UtcNow));
                services.Configure<MemoryCacheOptions>(o => o.Clock = new StoppedClock());
            },
        };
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

        var results = new List<Cost>();
        foreach (var (rows, doc, user) in docs)
        {
            using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
            var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
            var open = $"{table}/compact?rows=100";
            var page = $"{table}/rows?from=100&count=100";
            var totals = $"{table}/totals";

            // Cold: the first open after a cache drop.
            await GetBodyAsync(client, open).ConfigureAwait(true);
            ((MemoryCache)app.Services.GetRequiredService<IMemoryCache>()).Clear();
            var (cold, _, _) = await MeasureAsync(counter, captured, client, open).ConfigureAwait(true);
            var coldTally = counter.Tally.Snapshot().Format();

            await GetBodyAsync(client, page).ConfigureAwait(true);
            await GetBodyAsync(client, totals).ConfigureAwait(true);
            var (openCommands, openBody, _) = await MeasureAsync(counter, captured, client, open).ConfigureAwait(true);
            var (pageCommands, pageBody, pageSql) = await MeasureAsync(counter, captured, client, page).ConfigureAwait(true);
            var pageTally = counter.Tally.Snapshot().Format();
            var (totalsCommands, _, totalsSql) = await MeasureAsync(counter, captured, client, totals).ConfigureAwait(true);
            var (_, _, sliceSql) = await MeasureAsync(counter, captured, client, $"{table}/compact").ConfigureAwait(true);
            var (pageReads, pageSqlCpu) = await ReplayAsync(pageSql).ConfigureAwait(true);
            var (totalsReads, totalsSqlCpu) = await ReplayAsync(totalsSql).ConfigureAwait(true);
            var (sliceReads, sliceSqlCpu) = await ReplayAsync(sliceSql).ConfigureAwait(true);

            var random = new Random(rows);
            var (pageMs, pageCpu) = await TimeAsync(40, () => GetBodyAsync(client, $"{table}/rows?from={random.Next(0, rows - 100)}&count=100")).ConfigureAwait(true);
            var (totalsMs, totalsCpu) = await TimeAsync(5, () => GetBodyAsync(client, totals)).ConfigureAwait(true);
            var (sliceMs, sliceCpu) = await TimeAsync(3, () => GetBodyAsync(client, $"{table}/compact")).ConfigureAwait(true);
            results.Add(new Cost(rows, cold, openCommands, Normalized(openBody), pageCommands, Normalized(pageBody), totalsCommands, pageMs, pageReads, pageSql));

            // CPU, unlike elapsed time, can be compared on a busy machine: of the statements in SQL Server, and of this process.
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"""
                {rows} rows: commands cold open {cold}, open {openCommands}, page {pageCommands}, totals {totalsCommands}; bytes open {openBody.Length}, page {pageBody.Length}
                  page:        p95 {pageMs:0} ms; CPU SQL {pageSqlCpu} ms, process {pageCpu:0} ms; reads {Reads(pageReads)}
                  totals:      p95 {totalsMs:0} ms; CPU SQL {totalsSqlCpu} ms, process {totalsCpu:0} ms; reads {Reads(totalsReads)}
                  whole slice: p95 {sliceMs:0} ms; CPU SQL {sliceSqlCpu} ms, process {sliceCpu:0} ms; reads {Reads(sliceReads)}
                """));
            output.WriteLine(pageTally);
            output.WriteLine($"{rows} rows, cold open:{Environment.NewLine}{coldTally}");
        }

        var small = results[0];
        Assert.All(results, r => Assert.Equal(
            (small.Cold, small.Open, small.OpenBytes, small.Page, small.PageBytes, small.Totals),
            (r.Cold, r.Open, r.OpenBytes, r.Page, r.PageBytes, r.Totals)));
        Assert.True(small.Page <= PageCommandCeiling, $"page: {small.Page} commands > {PageCommandCeiling}");
        Assert.True(small.Open <= OpenCommandCeiling, $"open: {small.Open} commands > {OpenCommandCeiling}");
        Assert.True(small.Totals <= TotalsCommandCeiling, $"totals: {small.Totals} commands > {TotalsCommandCeiling}");
        if (AssertWallClock)
        {
            Assert.All(results, r => Assert.True(r.PageMs <= 200, $"{r.Rows} rows: page p95 {r.PageMs:0} ms > 200 ms"));
        }

        // Reads of a page: its own 100 rows (a seek per row, for the versions and for the cells) and their cells, plus the
        // index-only row order of the table, about one page per 100 rows. A seek per cell, a lookup per row of the table or a
        // scan of the period would be thousands.
        Assert.All(results, r =>
        {
            Assert.InRange(r.PageReads.GetValueOrDefault("TableRow"), 1, 700 + (r.Rows / 100));
            Assert.InRange(r.PageReads.GetValueOrDefault("CellValue"), 1, 600);
            Assert.InRange(r.PageReads.Values.Sum(), 1, 1500 + (r.Rows / 100));
        });

        // The same whatever plan was cached first: plans made anew for the largest table, then used for the others.
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE").ConfigureAwait(true);
        foreach (var r in results.AsEnumerable().Reverse())
        {
            var (again, _) = await ReplayAsync(r.PageSql).ConfigureAwait(true);
            Assert.True(
                Math.Abs(again.GetValueOrDefault("TableRow") - r.PageReads.GetValueOrDefault("TableRow")) <= 100
                && Math.Abs(again.GetValueOrDefault("CellValue") - r.PageReads.GetValueOrDefault("CellValue")) <= 100,
                $"{r.Rows} rows: page reads depend on the cached plan: {Reads(r.PageReads)} / {Reads(again)}");
        }
    }

    private sealed class StoppedClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = DateTimeOffset.UtcNow;
    }

    private sealed record Cost(
        int Rows, int Cold, int Open, int OpenBytes, int Page, int PageBytes, int Totals, double PageMs, Dictionary<string, long> PageReads,
        List<SqlCommand> PageSql);

    private static string Reads(Dictionary<string, long> reads)
        => string.Join(", ", reads.Where(r => r.Value > 0).OrderByDescending(r => r.Value).Select(r => $"{r.Key} {r.Value}"));

    /// <summary>p95 of the elapsed time and the mean CPU time of this process per call.</summary>
    private static async Task<(double P95, double Cpu)> TimeAsync(int times, Func<Task> action)
    {
        var all = new List<double>(times);
        using var process = Process.GetCurrentProcess();
        var before = process.TotalProcessorTime;
        for (var i = 0; i < times; i++)
        {
            var clock = Stopwatch.StartNew();
            await action().ConfigureAwait(false);
            all.Add(clock.Elapsed.TotalMilliseconds);
        }

        process.Refresh();
        all.Sort();
        return (all[(int)Math.Ceiling(times * 0.95) - 1], (process.TotalProcessorTime - before).TotalMilliseconds / times);
    }

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = new SqlCommand(statement, connection);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>Documents are filled on a published version, whose structure is cached for the metadata lifetime.</summary>
    private async Task PublishAsync(TestDocument doc)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(byte)TemplateVersionStatus.Published}, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {doc.TemplateVersionId}")
            .ConfigureAwait(false);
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

    /// <summary>Replays the read commands of one request with <c>SET STATISTICS IO ON</c>: logical reads per table, CPU ms of the session.</summary>
    private async Task<(Dictionary<string, long> Reads, long Cpu)> ReplayAsync(List<SqlCommand> commands)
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

        var before = await SessionCpuAsync(connection).ConfigureAwait(false);
        foreach (var command in commands.Where(c => !Writes().IsMatch(c.CommandText)))
        {
            await using var replay = command.Clone();
            replay.Connection = connection;
            replay.Transaction = null;
            await using var reader = await replay.ExecuteReaderAsync().ConfigureAwait(false);
            do
            {
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                }
            }
            while (await reader.NextResultAsync().ConfigureAwait(false));
        }

        return (reads, await SessionCpuAsync(connection).ConfigureAwait(false) - before);
    }

    private static async Task<long> SessionCpuAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand("SELECT CAST(cpu_time AS bigint) FROM sys.dm_exec_sessions WHERE session_id = @@SPID", connection);
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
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
