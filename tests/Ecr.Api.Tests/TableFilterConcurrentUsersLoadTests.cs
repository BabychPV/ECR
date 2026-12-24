using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// AC-P100 (integ-table-filter-sort): N users at once open the same large document (synthetic 6 500 rows x 62 columns,
/// every cell filled) and filter it. Filtering and sorting run in the browser on the slice that is already loaded
/// (`tableQuery.ts`, 0 HTTP requests per action - vitest `tableQuery.perf.test.ts`), so the server cost of one user is
/// exactly one slice request. This test measures that cost for N = 1, 10, 100 concurrent users: HTTP requests and SQL
/// commands per user must not grow with N.
/// </summary>
/// <remarks>
/// Real host, SQL Server, every SqlClient command counted while the measured requests run (same counter as
/// <see cref="CellBindingSlicePerfTests"/>). Own database (<c>_filter100</c>), dropped at the end. Opt-in: without
/// <c>ECR_PERF_FILTER100=1</c> the test does nothing (it seeds ~400 000 cells). Numbers go to the test output.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Perf", "TableFilter100")]
public sealed class TableFilterConcurrentUsersLoadTests(ITestOutputHelper output)
{
    private const string Password = "Table-Filter-Load-100!";
    /// <summary>Full size (6 500 rows) with <c>ECR_PERF_FILTER100=1</c>; CI runs the same N = 1/10/100 on a tenth of it.</summary>
    private static readonly int Rows = Environment.GetEnvironmentVariable("ECR_PERF_FILTER100") is "1" ? 6500 : 650;
    private const int Columns = 62;

    private static readonly int[] UserCounts = [1, 10, 100];
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>HTTP requests the SERVER received while measuring (counted by middleware, not assumed from N).</summary>
    private static int _serverRequests;

    [Fact]
    public async Task Requests_and_sql_commands_per_user_do_not_grow_with_concurrent_users()
    {
        var database = SqlServerFixture.WithOwnDatabase("_filter100");
        await database.InitializeAsync().ConfigureAwait(true);
        try
        {
            await MeasureAsync(database).ConfigureAwait(true);
        }
        finally
        {
            await database.DisposeAsync().ConfigureAwait(true);
            await DropAsync(database).ConfigureAwait(true);
        }
    }

    private async Task MeasureAsync(SqlServerFixture database)
    {
        var builder = new TestDocumentBuilder(database.ConnectionString);
        var seed = Stopwatch.StartNew();
        var document = await builder.BuildAsync(202601, columnCount: Columns, rowCount: Rows, rowMode: TableRowMode.Mixed)
            .ConfigureAwait(true);
        await FillCellsAsync(builder, document).ConfigureAwait(true);

        // Documents are filled on a PUBLISHED template version, as in production: its structure stays cached for the metadata
        // lifetime. A draft is cached only for the revision window (5 min here), so a long N=100 phase re-read the structure
        // once (+10 cfg.* commands): a clock effect, not growth with N.
        await using (var db = builder.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET Status = {(byte)TemplateVersionStatus.Published}, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {document.TemplateVersionId}")
                .ConfigureAwait(true);
        }
        var users = await NewUsersAsync(builder, document, UserCounts.Max()).ConfigureAwait(true);
        seed.Stop();

        // The revision window is longer than the whole run (N=100 alone takes minutes here): the test measures the cost of
        // one request at N concurrent users. Window-driven re-reads (template revision probe, binding catalogue) happen once
        // per window per process whatever N is; with a 5 min window the long N=100 phase crossed it and showed +5 commands
        // (cfg.TemplateVersion x4, ext.CellSourceBinding x1) that are a clock effect, not growth with N.
        // The security stamp of a session is the same kind of read: with 300 s a slow runner crossed the window and showed +6
        // commands of the first users. Both windows are longer than the whole run.
        // The idle limit of a session is read once per 30 s per process, and that window has no setting: when it ended before
        // the N=100 phase, the requests that came before the first answer each read it (+7 commands). It is a fixed value here.
        using var app = new EcrApiFactory(database, stampCacheSeconds: 1800, revisionWindow: TimeSpan.FromMinutes(30))
        {
            LayoutRegistry = EmptyLayoutRegistry.Instance,
            ExtraServices = services => services
                .AddSingleton<IStartupFilter, CountRequestsWhileMeasuring>()
                .AddSingleton<Ecr.Application.Ports.IIdleTimeoutPolicy>(
                    new Security.IdleSignOutApiTests.FixedPolicy(Ecr.Application.Security.SessionSettings.MaxIdleTimeoutMinutes)),

            // 100 sign-ins from one test address would hit the per-address login limit (60/min); the limit is not what
            // is measured. Set on this host only, so parallel tests of the shard keep the real limit.
            Settings = new Dictionary<string, string> { ["Security:RateLimit:LoginPermitPerMinute"] = "10000" },
        };
        app.Server.PreserveExecutionContext = true;
        var clients = new List<HttpClient>();
        try
        {
            foreach (var user in users)
            {
                clients.Add(await SignInAsync(app, user).ConfigureAwait(true));
            }

            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
            var uri = new Uri($"/api/v1/documents/{document.DocumentId}/tables/{document.TableInstanceId}", UriKind.Relative);

            // Warm-up outside the measurement: one slice per user (JIT, plan cache, per-user caches).
            var single = Stopwatch.StartNew();
            var (rowsInSlice, bytes) = await SliceAsync(app, clients[0], uri).ConfigureAwait(true);
            single.Stop();
            Assert.Equal(Rows, rowsInSlice);
            foreach (var client in clients.Skip(1))
            {
                await SliceAsync(app, client, uri).ConfigureAwait(true);
            }

            var results = new List<(int Users, int Requests, int Commands, double P50, double P95, double WallMs)>();
            var breakdown = new List<(int Users, CommandTallySnapshot Snapshot)>();
            foreach (var n in UserCounts)
            {
                counter.Tally.Reset();
                Interlocked.Exchange(ref _serverRequests, 0);
                var flag = new StrongBox<bool>(true);
                Measuring.Value = flag;
                var wall = Stopwatch.StartNew();
                double[] times;
                try
                {
                    times = await Task.WhenAll(clients.Take(n).Select(async client =>
                    {
                        var clock = Stopwatch.StartNew();
                        await SliceAsync(app, client, uri).ConfigureAwait(false);
                        return clock.Elapsed.TotalMilliseconds;
                    })).ConfigureAwait(true);
                }
                finally
                {
                    wall.Stop();
                    flag.Value = false;
                    Measuring.Value = null;
                }

                counter.AssertObserved();
                breakdown.Add((n, counter.Tally.Snapshot()));
                var sorted = times.Order().ToArray();
                results.Add((n, Volatile.Read(ref _serverRequests), counter.Tally.Snapshot().Total, sorted[sorted.Length / 2],
                    sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * 0.95) - 1)], wall.Elapsed.TotalMilliseconds));
            }

            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"slice {Rows} rows x {Columns} columns, {bytes / 1024} KB JSON; first slice {single.ElapsedMilliseconds} ms; seed {seed.ElapsedMilliseconds} ms"));
            output.WriteLine("users | HTTP requests | per user | SQL commands | per user | p50 ms | p95 ms | wall ms");
            foreach (var r in results)
            {
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{r.Users} | {r.Requests} | {(double)r.Requests / r.Users:0.##} | {r.Commands} | {(double)r.Commands / r.Users:0.##} | "
                    + $"{r.P50:0} | {r.P95:0} | {r.WallMs:0}"));
            }

            // Per-category breakdown, so a category that grows with N (or with wall time) is visible by name.
            foreach (var category in breakdown.SelectMany(b => b.Snapshot.Categories.Select(c => c.Category)).Distinct().Order(StringComparer.Ordinal))
            {
                output.WriteLine(category + " | " + string.Join(" | ", breakdown.Select(b =>
                    string.Create(CultureInfo.InvariantCulture, $"N={b.Users}: {b.Snapshot[category]} ({(double)b.Snapshot[category] / b.Users:0.##}/user)"))));
            }

            // No growth: SQL commands per user at N users never exceed the single-user cost.
            var oneUser = results[0].Commands;
            foreach (var r in results)
            {
                // One open = one request on the server, whatever N is (filtering itself never calls the server).
                Assert.True(r.Requests == r.Users, $"N={r.Users}: the server received {r.Requests} requests");
                Assert.True(r.Commands <= oneUser * r.Users,
                    string.Join(", ", results.Select(x => $"N={x.Users}: {x.Commands} commands")));
            }
        }
        finally
        {
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<(int Rows, int Bytes)> SliceAsync(EcrApiFactory app, HttpClient client, Uri uri)
    {
        using var response = await client.GetAsync(uri).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}\n{body[..Math.Min(body.Length, 2000)]}\n{app.ErrorsText}");
        using var json = JsonDocument.Parse(body);
        return (json.RootElement.GetProperty("rows").GetArrayLength(), body.Length);
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();

        // 100 concurrent slices of ~400 000 cells on one machine take longer than the default 100 s; the time is reported, not capped.
        client.Timeout = TimeSpan.FromMinutes(15);
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Sign-in {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Every cell of the instance: numeric columns get a synthetic number, the text column a synthetic word.</summary>
    private static async Task FillCellsAsync(TestDocumentBuilder builder, TestDocument document)
    {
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
    }

    private static async Task<List<string>> NewUsersAsync(TestDocumentBuilder builder, TestDocument document, int count)
    {
        await using var db = builder.CreateContext();
        var role = new Role(
            EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Filter load" }));
        db.Roles.Add(role);
        var hash = new PasswordHasher().Hash(Password);
        var names = new List<string>();
        var users = new List<User>();
        for (var i = 0; i < count; i++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"flt{i:000}_{Guid.NewGuid():N}")[..20];
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(hash);
            users.Add(user);
            names.Add(name);
        }

        db.Users.AddRange(users);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Read));
        db.RoleAssignments.AddRange(users.Select(u => new RoleAssignment(role.Id, u.Id, null)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return names;
    }

    private static async Task DropAsync(SqlServerFixture database)
    {
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(database.ConnectionString) { InitialCatalog = "master", Pooling = false };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"IF DB_ID(N'{database.DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{database.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database.DatabaseName}]; END";
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>Counts every request that reaches the server under the measurement flag (execution context is preserved).</summary>
    private sealed class CountRequestsWhileMeasuring : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, call) =>
            {
                if (Measuring.Value is { Value: true })
                {
                    Interlocked.Increment(ref _serverRequests);
                }

                await call(context).ConfigureAwait(false);
            });
            next(app);
        };
    }
}
