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
using Microsoft.Data.SqlClient;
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
    private const int Rows = 6500;
    private const int Columns = 62;

    private static readonly int[] UserCounts = [1, 10, 100];
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Fact]
    public async Task Requests_and_sql_commands_per_user_do_not_grow_with_concurrent_users()
    {
        if (Environment.GetEnvironmentVariable("ECR_PERF_FILTER100") is not "1")
        {
            return;
        }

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
        var users = await NewUsersAsync(builder, document, UserCounts.Max()).ConfigureAwait(true);
        seed.Stop();

        // 100 sign-ins from one test address would hit the per-address login limit (60/min); the limit is not what is measured.
        const string LoginLimitVariable = "Security__RateLimit__LoginPermitPerMinute";
        var previousLimit = Environment.GetEnvironmentVariable(LoginLimitVariable);
        Environment.SetEnvironmentVariable(LoginLimitVariable, "10000");
        using var app = new EcrApiFactory(database, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(5))
        {
            LayoutRegistry = EmptyLayoutRegistry.Instance,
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
            foreach (var n in UserCounts)
            {
                counter.Tally.Reset();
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
                var sorted = times.Order().ToArray();
                results.Add((n, n, counter.Tally.Snapshot().Total, sorted[sorted.Length / 2],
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

            // No growth: SQL commands per user at N users never exceed the single-user cost.
            var oneUser = results[0].Commands;
            foreach (var r in results)
            {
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

            Environment.SetEnvironmentVariable(LoginLimitVariable, previousLimit);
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
}
