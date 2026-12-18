// tests/Ecr.Api.Tests/JobWindowsApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Health.JobWindows;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ integ-job-windows-screen (AC-1): <c>/api/v1/settings/job-windows</c> — перелік від сервера, перегляд із попередженням
/// про вікна викладки, збереження з причиною в <c>sys_ecr.SystemSetting</c> і журнал безпеки, право зміни окреме.
/// </summary>
[Collection("SqlServer")]
public sealed class JobWindowsApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Job-Windows-2026!";

    private const string Code = "submission-snapshot-retention";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-job-windows-screen")]
    public async Task Перелік_перегляд_і_збереження_з_причиною()
    {
        var key = JobWindowCatalog.Find(Code)!.SettingKey;
        var before = await RawSettingAsync(key);
        var deploymentBefore = await RawSettingAsync(DeploymentWindowList.SettingKey);
        var admin = await ArrangeAsync(["System.ViewHealth", "System.ManageJobSchedules"]);
        var viewer = await ArrangeAsync(["System.ViewHealth"]);
        var runner = await ArrangeAsync(["System.ViewHealth", "System.RunJob"]);
        var target = before == "05:20" ? "05:25" : "05:20";
        try
        {
            using var app = new EcrApiFactory(sql);
            var client = await SignInAsync(app, admin.UserName);
            var url = new Uri("/api/v1/settings/job-windows", UriKind.Relative);
            var deploymentUrl = new Uri("/api/v1/settings/job-windows/deployment-windows", UriKind.Relative);

            var list = await JsonAsync(app, await client.GetAsync(url));
            var codes = list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToList();
            Assert.Equal(JobWindowCatalog.All.Select(d => d.Code), codes);
            Assert.Equal(DeploymentWindowList.ConfigKey, list.GetProperty("deploymentWindows").GetProperty("configKey").GetString());

            // ✎ огляд #1307: вікна викладки — дані екрана; інший набір змінює попередження.
            await AssertErrorAsync(
                await client.PutAsJsonAsync(deploymentUrl, new { value = "01:00-01:00", reason = "x" }),
                HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.deploymentWindowsInvalid");
            var deployment = await JsonAsync(app, await client.PutAsJsonAsync(deploymentUrl, new { value = "02:00-02:45", reason = "Release slot" }));
            Assert.Equal(("02:00-02:45", "System"), (deployment.GetProperty("value").GetString(), deployment.GetProperty("source").GetString()));
            Assert.Equal(1L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'{JobWindowHandlers.DeploymentWindowsUpdatedEventType}' AND ChangedByUserId = {admin.UserId}"));

            var preview = await JsonAsync(app, await client.PostAsJsonAsync(
                new Uri($"/api/v1/settings/job-windows/{Code}/preview", UriKind.Relative), new { value = "02:30" }));
            Assert.True(preview.GetProperty("valid").GetBoolean());
            Assert.Equal("02:00-02:45", Assert.Single(preview.GetProperty("deploymentOverlaps").EnumerateArray()).GetString());

            await JsonAsync(app, await client.PutAsJsonAsync(deploymentUrl, new { value = "04:00-04:30", reason = "Moved release slot" }));
            preview = await JsonAsync(app, await client.PostAsJsonAsync(
                new Uri($"/api/v1/settings/job-windows/{Code}/preview", UriKind.Relative), new { value = "02:30" }));
            Assert.Empty(preview.GetProperty("deploymentOverlaps").EnumerateArray());

            // Без причини — 422, нічого не змінено.
            await AssertErrorAsync(
                await client.PutAsJsonAsync(new Uri($"/api/v1/settings/job-windows/{Code}", UriKind.Relative), new { value = target, reason = " " }),
                HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.windowReasonRequired");
            await AssertErrorAsync(
                await client.PutAsJsonAsync(new Uri($"/api/v1/settings/job-windows/{Code}", UriKind.Relative), new { value = "25:00", reason = "x" }),
                HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.jobStartInvalid");
            Assert.Equal(before, await RawSettingAsync(key));

            var saved = await JsonAsync(app, await client.PutAsJsonAsync(
                new Uri($"/api/v1/settings/job-windows/{Code}", UriKind.Relative), new { value = target, reason = "After the deployment window" }));
            Assert.Equal(target, saved.GetProperty("value").GetString());
            Assert.Equal(target, await RawSettingAsync(key));
            Assert.Equal(1L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'{JobWindowHandlers.UpdatedEventType}' AND ChangedByUserId = {admin.UserId} AND DetailsJson LIKE N'%After the deployment window%'"));

            var item = (await JsonAsync(app, await client.GetAsync(url))).GetProperty("items").EnumerateArray()
                .Single(i => i.GetProperty("code").GetString() == Code);
            Assert.Equal((target, "System"), (item.GetProperty("value").GetString(), item.GetProperty("source").GetString()));

            // Невідома задача — 404; без System.ManageJobSchedules (лише перегляд або лише System.RunJob) — читання є,
            // зміни немає (✎ огляд #1307: RunJob вікон не рухає).
            Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(
                new Uri("/api/v1/settings/job-windows/no-such-job", UriKind.Relative), new { value = "01:00", reason = "x" })).StatusCode);
            foreach (var userName in new[] { viewer.UserName, runner.UserName })
            {
                var other = await SignInAsync(app, userName);
                Assert.Equal(HttpStatusCode.OK, (await other.GetAsync(url)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsJsonAsync(
                    new Uri($"/api/v1/settings/job-windows/{Code}", UriKind.Relative), new { value = "01:00", reason = "x" })).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsJsonAsync(
                    deploymentUrl, new { value = "01:00-01:30", reason = "x" })).StatusCode);
            }

            Assert.Equal(target, await RawSettingAsync(key));
            Assert.Equal("04:00-04:30", await RawSettingAsync(DeploymentWindowList.SettingKey));
        }
        finally
        {
            await RestoreSettingAsync(key, before);
            await RestoreSettingAsync(DeploymentWindowList.SettingKey, deploymentBefore);
        }
    }

    private static async Task<JsonElement> JsonAsync(EcrApiFactory app, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code, string messageKey)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode} (очікувано {status}): {body}");
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal(code, root.GetProperty("errorCode").GetString());
        Assert.Equal(messageKey, root.GetProperty("messageKey").GetString());
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private async Task<(string UserName, int UserId)> ArrangeAsync(IEnumerable<string> permissions)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var userName = $"jw_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"JW_{Guid.NewGuid():N}"[..24]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Job windows" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        await db.SaveChangesAsync();
        return (userName, user.Id);
    }

    private async Task<string?> RawSettingAsync(string key)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM sys_ecr.SystemSetting WHERE [Key] = @key";
        command.Parameters.AddWithValue("@key", key);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task<long> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task RestoreSettingAsync(string key, string? value)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = value is null
            ? "DELETE FROM sys_ecr.SystemSetting WHERE [Key] = @key"
            : "UPDATE sys_ecr.SystemSetting SET Value = @value WHERE [Key] = @key";
        command.Parameters.AddWithValue("@key", key);
        if (value is not null)
        {
            command.Parameters.AddWithValue("@value", value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
