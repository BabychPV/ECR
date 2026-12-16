using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ integ-archive-test-trigger (рішення власника 16.12): <c>POST /api/v1/maintenance/archive-transfer/run-now</c> — ручний
/// запуск нічного диригента ЛИШЕ ДЛЯ ТЕСТОВИХ СТЕНДІВ. Вимкнено (типово) — 404 навіть адміністраторові; увімкнено ключем
/// <c>Testing:ArchiveTransferManualRun</c> — без <c>System.RunJob</c> 403, з правом 202 і подія безпеки; диригент уже йде —
/// 409.
/// </summary>
/// <remarks>
/// ⚠ Справжня задача диригента в цих тестах НЕ виконується (маркер підмінено порожньою задачею): спільна тестова база має
/// чужі заархівовані роки й запити повернення. Сам стиснутий шлях диригента — <c>ArchiveTransferJobTests</c>
/// (Infrastructure, «Ручний_запуск_*»).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "project-window")]
public sealed class ArchiveTransferManualRunApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-ArchiveManual-2026!";
    private const string RunJob = "System.RunJob";

    private static readonly Uri RunNowUrl = new("/api/v1/maintenance/archive-transfer/run-now", UriKind.Relative);

    [Fact]
    public async Task Вимкнено_типово_404_навіть_із_System_RunJob()
    {
        var userName = await ArrangeUserAsync(RunJob);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, app, userName);

        var response = await client.PostAsync(RunNowUrl, content: null);
        var absent = await client.PostAsync(new Uri("/api/v1/maintenance/archive-transfer/no-such-route", UriKind.Relative), content: null);

        // Та сама відповідь, що на маршрут, якого немає: ні коду помилки, ні натяку, що ручка існує.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal(await ShapeAsync(absent), await ShapeAsync(response));
    }

    /// <summary>Тіло 404 без змінних частин (traceId): імена полів, title, status.</summary>
    private static async Task<string> ShapeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (body.Length == 0)
        {
            return string.Empty;
        }

        var root = JsonDocument.Parse(body).RootElement;
        return string.Join(
            "|",
            root.EnumerateObject()
                .Where(p => p.Name != "traceId")
                .Select(p => p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? $"{p.Name}={p.Value}" : p.Name)
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Увімкнено_без_права_403_з_правом_202_і_подія_безпеки()
    {
        await ClearInFlightAsync();
        var stranger = await ArrangeUserAsync("System.ViewHealth");
        var admin = await ArrangeUserAsync(RunJob);
        using var baseApp = new EcrApiFactory(sql);
        using var app = Enabled(baseApp, window: null);
        try
        {
            var denied = await (await SignInAsync(app, baseApp, stranger)).PostAsync(RunNowUrl, content: null);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Contains(RunJob, await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            var accepted = await (await SignInAsync(app, baseApp, admin)).PostAsync(RunNowUrl, content: null);
            var body = await accepted.Content.ReadAsStringAsync();
            Assert.True(accepted.StatusCode == HttpStatusCode.Accepted, $"{(int)accepted.StatusCode}: {body}\n{baseApp.ErrorsText}");
            var jobId = JsonDocument.Parse(body).RootElement.GetProperty("jobId").GetString();
            Assert.StartsWith(nameof(IArchiveTransferJob), jobId, StringComparison.Ordinal);
            Assert.Equal(1, await SecurityEventsAsync(jobId!));
        }
        finally
        {
            await ClearInFlightAsync();
        }
    }

    [Fact]
    public async Task Диригент_у_черзі_409_ECR_JOB_0409()
    {
        await ClearInFlightAsync();
        var admin = await ArrangeUserAsync(RunJob);
        var busyId = $"ArchiveTransferJob-{Guid.NewGuid():N}";
        await using (var db = Context())
        {
            db.JobProgresses.Add(new JobProgress(busyId, "Ecr.Infrastructure.Jobs.ArchiveTransferJob", DateTime.UtcNow, null));
            await db.SaveChangesAsync();
        }

        try
        {
            using var baseApp = new EcrApiFactory(sql);
            using var app = Enabled(baseApp, window: null);
            var refused = await (await SignInAsync(app, baseApp, admin)).PostAsync(RunNowUrl, content: null);

            await AssertConflictAsync(refused);
        }
        finally
        {
            await ClearInFlightAsync();
        }
    }

    [Fact]
    public async Task Вікно_обслуговування_вже_є_409_ECR_JOB_0409()
    {
        await ClearInFlightAsync();
        var admin = await ArrangeUserAsync(RunJob);
        var now = DateTime.UtcNow;
        using var baseApp = new EcrApiFactory(sql);
        using var app = Enabled(
            baseApp, new MaintenanceWindowStatus(MaintenanceWindowState.Paused, 2025, now.AddMinutes(-1), now.AddHours(4)));

        var refused = await (await SignInAsync(app, baseApp, admin)).PostAsync(RunNowUrl, content: null);

        await AssertConflictAsync(refused);
    }

    private static WebApplicationFactory<Program> Enabled(EcrApiFactory app, MaintenanceWindowStatus? window)
        => app.WithWebHostBuilder(b =>
        {
            b.UseSetting(ArchiveTransferManualRunOptions.EnabledKey, "true");
            b.ConfigureTestServices(s =>
            {
                s.AddScoped<IArchiveTransferJob, NoopJob>();
                s.AddSingleton<IMaintenanceWindow>(new FakeWindow(window));
            });
        });

    private static async Task AssertConflictAsync(HttpResponseMessage refused)
    {
        var body = await refused.Content.ReadAsStringAsync();
        Assert.True(refused.StatusCode == HttpStatusCode.Conflict, $"{(int)refused.StatusCode}: {body}");
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal("ECR-JOB-0409", problem.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-JOB-0409.archiveTransferRunning", problem.GetProperty("messageKey").GetString());
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    /// <summary>Незавершені рядки диригента (маркер і клас) — тестова база переживає прогони.</summary>
    private async Task ClearInFlightAsync()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE itg.JobProgress WHERE State IN (N'Queued', N'Running') AND JobCode LIKE N'%ArchiveTransferJob';
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<int> SecurityEventsAsync(string jobId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = @type AND DetailsJson LIKE @job;";
        command.Parameters.AddWithValue("@type", ArchiveTransferManualRunHandler.EventType);
        command.Parameters.AddWithValue("@job", $"%{jobId}%");
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> app, EcrApiFactory baseApp, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {baseApp.ErrorsText}");
        return client;
    }

    private async Task<string> ArrangeUserAsync(string permission)
    {
        await using var db = Context();
        var userName = $"atm_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"ATM_{Guid.NewGuid():N}"[..24]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Archive manual run probe" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.Add(new RolePermission(role.Id, permission));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        await db.SaveChangesAsync();
        return userName;
    }

    private sealed class NoopJob : IArchiveTransferJob
    {
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeWindow(MaintenanceWindowStatus? status) : IMaintenanceWindow
    {
        public ValueTask<MaintenanceWindowStatus?> ReadAsync(CancellationToken ct) => ValueTask.FromResult(status);

        public void Invalidate()
        {
        }
    }
}
