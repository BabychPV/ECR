using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging AC-P: shared parts of the paged-open load tests (<see cref="TablePagedOpenConcurrentUsersLoadTests"/>,
/// <see cref="TablePagedOpenSizeCeilingTests"/>). Synthetic documents only: every cell filled by one set-based INSERT, the
/// template version PUBLISHED (as in production; a draft is cached only for the revision window), and HTTP requests and
/// response bytes counted ON THE SERVER by an outermost middleware while the measurement flag is on.
/// </summary>
internal static partial class PagedOpenLoadKit
{
    public const string Password = "Paged-Open-Load-100!";

    /// <summary>Full size with <c>ECR_PERF_FILTER100=1</c> (measured locally); CI runs the same shape on smaller tables.</summary>
    public static bool FullSize => Environment.GetEnvironmentVariable("ECR_PERF_FILTER100") is "1";

    /// <summary>Requests and response bytes are counted only for calls made under this flag (execution context is preserved).</summary>
    public static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    private static long _serverRequests;
    private static long _serverBytes;

    /// <summary>A document with one table of <paramref name="rows"/> x <paramref name="columns"/>, every cell filled, on a published version.</summary>
    public static async Task<TestDocument> SeedDocumentAsync(TestDocumentBuilder builder, int rows, int columns)
    {
        var document = await builder.BuildAsync(202601, columnCount: columns, rowCount: rows, rowMode: TableRowMode.Mixed)
            .ConfigureAwait(false);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString)
            SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId,
                   CASE WHEN c.DataType = 0 THEN NULL ELSE CAST((r.Ordinal * 37 + c.Id * 11) % 10000 AS decimal(18, 4)) / 7 END,
                   CASE WHEN c.DataType = 0 THEN CONCAT(N'item ', (r.Ordinal * 13) % 500) ELSE NULL END
              FROM doc.TableRow AS r
             CROSS JOIN cfg.ColumnDef AS c
             WHERE r.PeriodKey = @pk AND r.TableInstanceId = @instance AND c.TableDefId = @tableDef;
            """,
            new SqlParameter("@pk", document.PeriodKey.Value),
            new SqlParameter("@instance", document.TableInstanceId),
            new SqlParameter("@tableDef", document.TableDefId)).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(byte)TemplateVersionStatus.Published}, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {document.TemplateVersionId}")
            .ConfigureAwait(false);
        return document;
    }

    /// <summary><paramref name="count"/> local users with read access to the projects of <paramref name="documents"/>.</summary>
    public static async Task<List<string>> NewUsersAsync(TestDocumentBuilder builder, IEnumerable<TestDocument> documents, int count)
    {
        await using var db = builder.CreateContext();
        var role = new Role(
            EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Paged open load" }));
        db.Roles.Add(role);
        var hash = new PasswordHasher().Hash(Password);
        var names = new List<string>();
        var users = new List<User>();
        for (var i = 0; i < count; i++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"pgo{i:000}_{Guid.NewGuid():N}")[..20];
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(hash);
            users.Add(user);
            names.Add(name);
        }

        db.Users.AddRange(users);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        foreach (var project in documents.Select(d => d.ProjectId).Distinct())
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, project, GrantLevel.Read));
        }

        db.RoleAssignments.AddRange(users.Select(u => new RoleAssignment(role.Id, u.Id, null)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return names;
    }

    /// <summary>The API host: published structure cached for the whole run, revision window longer than the run (lessons of #1415).</summary>
    public static EcrApiFactory NewHost(SqlServerFixture database)
    {
        var app = new EcrApiFactory(database, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(30))
        {
            LayoutRegistry = EmptyLayoutRegistry.Instance,
            ExtraServices = services => services.AddSingleton<IStartupFilter, CountWhileMeasuring>(),

            // 100 sign-ins from one test address would hit the per-address login limit (60/min); the limit is not what
            // is measured. Set on this host only, so parallel tests of the shard keep the real limit.
            Settings = new Dictionary<string, string> { ["Security:RateLimit:LoginPermitPerMinute"] = "10000" },
        };
        app.Server.PreserveExecutionContext = true;
        return app;
    }

    public static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();

        // 100 concurrent full slices take longer than the default 100 s; the time is reported, not capped.
        client.Timeout = TimeSpan.FromMinutes(60);
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Sign-in {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>GET, 200 expected; the body as text.</summary>
    public static async Task<string> GetAsync(EcrApiFactory app, HttpClient client, string url)
    {
        using var response = await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {url}: {response.StatusCode}\n{body[..Math.Min(body.Length, 2000)]}\n{app.ErrorsText}");
        return body;
    }

    /// <summary>Wire size of one response when the client accepts Brotli, as browsers do (not measured concurrently).</summary>
    public static async Task<long> BrotliBytesAsync(HttpClient client, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
        request.Headers.AcceptEncoding.ParseAdd("br");
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false)).LongLength;
    }

    /// <summary>The frame (<c>/compact?rows=0</c>): page size for this table and the row-order token.</summary>
    public static async Task<(int PageRows, string RowsetToken, int TotalRows)> FrameAsync(EcrApiFactory app, HttpClient client, string table)
    {
        using var frame = JsonDocument.Parse(await GetAsync(app, client, $"{table}/compact?rows=0").ConfigureAwait(false));
        var root = frame.RootElement;
        Assert.True(root.TryGetProperty("paging", out var paging), "the frame has no paging block (doc-server-paging PR 1)");
        return (paging.GetProperty("pageRows").GetInt32(), root.GetProperty("rowsetToken").GetString()!, root.GetProperty("totalRows").GetInt32());
    }

    /// <summary>One measured phase: every client runs <paramref name="call"/> once, all at the same time.</summary>
    public static async Task<Phase> MeasureAsync(SqlClientCommandCounter counter, IReadOnlyList<HttpClient> clients, Func<HttpClient, int, Task> call)
    {
        counter.Tally.Reset();
        Interlocked.Exchange(ref _serverRequests, 0);
        Interlocked.Exchange(ref _serverBytes, 0);
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        var wall = Stopwatch.StartNew();
        double[] times;
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        try
        {
            times = await Task.WhenAll(clients.Select(async (client, index) =>
            {
                var clock = Stopwatch.StartNew();
                try
                {
                    await call(client, index).ConfigureAwait(false);
                }
                catch (Exception e) when (e is Xunit.Sdk.XunitException or HttpRequestException or TaskCanceledException)
                {
                    // A refused or failed request is a result of the phase (reported, then asserted), not a reason to
                    // stop measuring the other phases.
                    // The answer and the server's own error go with it: a status alone does not say why it failed.
                    failures.Enqueue(e.Message.Length <= 3000 ? e.Message : e.Message[..3000]);
                }

                return clock.Elapsed.TotalMilliseconds;
            })).ConfigureAwait(false);
        }
        finally
        {
            wall.Stop();
            flag.Value = false;
            Measuring.Value = null;
        }

        counter.AssertObserved();
        var sorted = times.Order().ToArray();
        return new Phase(clients.Count, (int)Interlocked.Read(ref _serverRequests), counter.Tally.Snapshot(), Interlocked.Read(ref _serverBytes),
            sorted[sorted.Length / 2], Percentile95(sorted), wall.Elapsed.TotalMilliseconds, [.. failures]);
    }

    public static double Percentile95(IReadOnlyList<double> sorted) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(sorted.Count * 0.95) - 1)];

    public static string Row(string what, Phase p) => string.Create(CultureInfo.InvariantCulture,
        $"{what} | {p.Users} | {p.Requests} | {(double)p.Requests / p.Users:0.##} | {p.Sql.Total} | {(double)p.Sql.Total / p.Users:0.##} | "
        + $"{p.Bytes / p.Users / 1024.0:0.#} | {p.P50:0} | {p.P95:0} | {p.WallMs:0} | {p.Failures.Count}");

    public const string Header = "phase | users | HTTP requests | per user | SQL commands | per user | KB per user | p50 ms | p95 ms | wall ms | failed requests";

    /// <summary>Length with opaque base64 (row versions, token, watermark, cursor) dropped and every number (digits, optional fraction) as one digit: ids, counts and synthetic values differ in length between documents.</summary>
    public static int Normalized(string body) => Shape(body).Length;

    /// <summary>The response with opaque values emptied and every number as one digit (see <see cref="Normalized"/>).</summary>
    public static string Shape(string body) => DigitRun().Replace(Opaque().Replace(body, "\"\""), "0");

    /// <summary>Replays the read commands of one request with <c>SET STATISTICS IO ON</c>; logical reads per table.</summary>
    public static async Task<(Dictionary<string, long> Reads, int Replayed, int Skipped)> LogicalReadsAsync(string connectionString, IEnumerable<SqlCommand> commands)
    {
        var reads = new Dictionary<string, long>(StringComparer.Ordinal);
        var (replayed, skipped) = (0, 0);
        await using var connection = new SqlConnection(connectionString);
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
            try
            {
                await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
                do
                {
                    while (await reader.ReadAsync().ConfigureAwait(false))
                    {
                    }
                }
                while (await reader.NextResultAsync().ConfigureAwait(false));
                replayed++;
            }
            catch (SqlException)
            {
                // A command that depends on session state of its own connection (temp table, context) cannot be replayed
                // alone; it is reported as skipped, never hidden.
                skipped++;
            }
        }

        return (reads, replayed, skipped);
    }

    public static string FormatReads(Dictionary<string, long> reads) =>
        string.Join(", ", reads.Where(r => r.Value > 0).OrderByDescending(r => r.Value).Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Key} {r.Value}")));

    public static async Task DropAsync(SqlServerFixture database)
    {
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(database.ConnectionString) { InitialCatalog = "master", Pooling = false };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        // A database of ~1 M cells on a busy server takes longer than the default 30 s to drop.
        command.CommandTimeout = 600;
        command.CommandText =
            $"IF DB_ID(N'{database.DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{database.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database.DatabaseName}]; END";
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    [GeneratedRegex(@"""(?:v|rowVersion|rowsetToken|watermark|nextCursor)"":""[^""]*""")]
    private static partial Regex Opaque();

    [GeneratedRegex(@"\d+(?:\.\d+)?")]
    private static partial Regex DigitRun();

    [GeneratedRegex(@"Table '([^']+)'\. Scan count \d+, logical reads (\d+)")]
    private static partial Regex IoLine();

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|SET)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Writes();

    /// <summary>One phase at N users: server-counted requests and bytes, SQL commands by category, latency.</summary>
    public sealed record Phase(int Users, int Requests, CommandTallySnapshot Sql, long Bytes, double P50, double P95, double WallMs, IReadOnlyList<string> Failures);

    /// <summary>Outermost middleware: counts the requests the server received and the bytes it wrote, under the flag only.</summary>
    private sealed class CountWhileMeasuring : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, call) =>
            {
                if (Measuring.Value is not { Value: true })
                {
                    await call(context).ConfigureAwait(false);
                    return;
                }

                Interlocked.Increment(ref _serverRequests);
                var original = context.Response.Body;
                await using var counting = new CountingStream(original);
                context.Response.Body = counting;
                try
                {
                    await call(context).ConfigureAwait(false);
                }
                finally
                {
                    // Anything still buffered in the body writer over the counting stream goes out before it is unhooked.
                    await context.Response.BodyWriter.FlushAsync().ConfigureAwait(false);
                    context.Response.Body = original;
                    Interlocked.Add(ref _serverBytes, counting.Written);
                }
            });
            next(app);
        };
    }

    /// <summary>Write-through stream that counts bytes.</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        private long _written;

        public long Written => Interlocked.Read(ref _written);

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Interlocked.Add(ref _written, count);
            inner.Write(buffer, offset, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Add(ref _written, buffer.Length);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
