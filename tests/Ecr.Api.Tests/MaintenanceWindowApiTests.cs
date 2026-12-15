// tests/Ecr.Api.Tests/MaintenanceWindowApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window етап 7, порція 2 (P7b): <c>GET /api/v1/maintenance/window</c> — стан вікна обслуговування нічного
/// перенесення для банера. Будь-який користувач, що увійшов (без жодного права), бачить стан; анонім — 401; вікна немає
/// або воно прострочене — <c>window = null</c>; відповідь несе лише стан, рік і межі часу.
/// </summary>
/// <remarks>
/// Мутації (локально): <c>MaintenanceWindowView.From</c> завжди <c>None</c> — обидва тести червоні;
/// <c>[AllowAnonymous]</c> на дії — червоний (401).
/// <para>
/// ⚠ Рядок <c>Maintenance.ArchiveTransfer</c> один на всю тестову базу: справжній рядок пишеться лише станом
/// <c>Announced</c> (він нічого не зупиняє) і повертається як був у <c>finally</c>; <c>Paused</c> — через підмінений порт.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class MaintenanceWindowApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Maintenance-2026!";

    private static readonly Uri WindowUrl = new("/api/v1/maintenance/window", UriKind.Relative);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Стан_вікна_бачить_кожен_хто_увійшов_і_нікого_без_входу()
    {
        var userName = await ArrangeUserWithoutPermissionsAsync();
        using var app = new EcrApiFactory(sql);
        var before = await RawSettingAsync();
        try
        {
            await ExecuteAsync("DELETE FROM sys_ecr.SystemSetting WHERE [Key] = @key", MaintenanceWindowSettings.Key);

            // Без входу — 401.
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().GetAsync(WindowUrl)).StatusCode);

            var client = await SignInAsync(app, userName);

            // Рядка немає — вікна немає.
            var none = await JsonAsync(app, await client.GetAsync(WindowUrl));
            Assert.Equal(JsonValueKind.Null, none.GetProperty("window").ValueKind);

            // Оголошено (справжній рядок, як його пише диригент): стан, рік, межі часу — і більше нічого.
            var starts = DateTime.UtcNow.AddMinutes(15);
            var announced = new MaintenanceWindowStatus(
                MaintenanceWindowState.Announced, 2025, Trim(starts), Trim(starts + MaintenanceWindowSettings.DefaultLifetime));
            await WriteSettingAsync(MaintenanceWindowSettings.Format(announced));
            app.Services.GetRequiredService<IMaintenanceWindow>().Invalidate(); // кеш вузла ~5 с, як після запису диригентом

            var response = await client.GetAsync(WindowUrl);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            var window = (await JsonAsync(app, response)).GetProperty("window");
            Assert.Equal("Announced", window.GetProperty("state").GetString());
            Assert.Equal(2025, window.GetProperty("year").GetInt32());
            Assert.Equal(announced.StartsAtUtc, window.GetProperty("startsAtUtc").GetDateTime().ToUniversalTime());
            Assert.Equal(announced.ExpiresAtUtc, window.GetProperty("expiresAtUtc").GetDateTime().ToUniversalTime());
            Assert.Equal(
                ["expiresAtUtc", "startsAtUtc", "state", "year"],
                window.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        }
        finally
        {
            await RestoreSettingAsync(before);
        }
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Пауза_віддається_як_є_а_прострочений_стан_як_відсутній()
    {
        var userName = await ArrangeUserWithoutPermissionsAsync();
        var port = new FakeWindow();
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IMaintenanceWindow>(port)));
        var started = Trim(DateTime.UtcNow.AddMinutes(-5));
        port.Status = new MaintenanceWindowStatus(MaintenanceWindowState.Paused, 2024, started, started.AddHours(4.5));
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {baseApp.ErrorsText}");

        var paused = (await JsonAsync(baseApp, await client.GetAsync(WindowUrl))).GetProperty("window");
        Assert.Equal("Paused", paused.GetProperty("state").GetString());
        Assert.Equal(2024, paused.GetProperty("year").GetInt32());

        // Порт повертає null і для простроченого стану (MaintenanceWindowStore) — відповідь та сама, що «вікна немає».
        port.Status = null;
        var none = await JsonAsync(baseApp, await client.GetAsync(WindowUrl));
        Assert.Equal(JsonValueKind.Null, none.GetProperty("window").ValueKind);
    }

    private static DateTime Trim(DateTime value)
        => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);

    private static async Task<JsonElement> JsonAsync(EcrApiFactory app, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Користувач із роллю без жодного права: стан вікна — не таємниця, право не потрібне.</summary>
    private async Task<string> ArrangeUserWithoutPermissionsAsync()
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var userName = $"mw_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"MW_{Guid.NewGuid():N}"[..24]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Maintenance window reader" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        await db.SaveChangesAsync();
        return userName;
    }

    private async Task<string?> RawSettingAsync()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM sys_ecr.SystemSetting WHERE [Key] = @key";
        command.Parameters.AddWithValue("@key", MaintenanceWindowSettings.Key);
        return await command.ExecuteScalarAsync() as string;
    }

    private Task WriteSettingAsync(string value) => RestoreSettingAsync(value);

    private async Task RestoreSettingAsync(string? value)
    {
        if (value is null)
        {
            await ExecuteAsync("DELETE FROM sys_ecr.SystemSetting WHERE [Key] = @key", MaintenanceWindowSettings.Key);
            return;
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE sys_ecr.SystemSetting SET Value = @value WHERE [Key] = @key;
            IF @@ROWCOUNT = 0
                INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId)
                VALUES (@key, @value, N'written by test', SYSUTCDATETIME(), NULL);
            """;
        command.Parameters.AddWithValue("@key", MaintenanceWindowSettings.Key);
        command.Parameters.AddWithValue("@value", value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task ExecuteAsync(string text, string key)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.Parameters.AddWithValue("@key", key);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FakeWindow : IMaintenanceWindow
    {
        public MaintenanceWindowStatus? Status { get; set; }

        public ValueTask<MaintenanceWindowStatus?> ReadAsync(CancellationToken ct) => ValueTask.FromResult(Status);

        public void Invalidate()
        {
        }
    }
}
