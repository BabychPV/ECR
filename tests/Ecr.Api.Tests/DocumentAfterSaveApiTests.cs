// tests/Ecr.Api.Tests/DocumentAfterSaveApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ perf phase 2 (комірка ≤ 3 запити): <c>GET …/jobs/{jobId}/settle</c> чекає кінця задачі правки на сервері й віддає разом
/// стан розрахунку; <c>POST …/revalidate</c> — тиха перевірка місяців разом зі станом таблиць, розрахунку й річним результатом.
/// </summary>
/// <remarks>
/// Мутації (локально, не комітити):
/// <list type="bullet">
///   <item><c>Settle</c>: прибрати цикл очікування — <c>Settle_чекає_кінця_задачі_і_дає_стан_розрахунку</c> червоний (стан
///   <c>Running</c>);</item>
///   <item><c>Revalidate</c>: не читати річний результат (<c>year = null</c>) — <c>Revalidate_…</c> червоний.</item>
/// </list>
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentAfterSaveApiTests(SqlServerFixture sql)
{
    private const string Password = "After-Save-Perf2-2026!";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-phase2-cell-commit")]
    public async Task Settle_чекає_кінця_задачі_і_дає_стан_розрахунку()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.GetStatusAsync("IRecalculationJob-perf2", Arg.Any<CancellationToken>()).Returns(
            new JobStatus("IRecalculationJob-perf2", "Running", 10, null, null),
            new JobStatus("IRecalculationJob-perf2", "Running", 50, null, null),
            new JobStatus("IRecalculationJob-perf2", "Succeeded", 100, null, null, WrittenCount: 3, WrittenPeriods: [202601]));
        jobs.GetStatusAsync("IRecalculationJob-gone", Arg.Any<CancellationToken>()).Returns(
            new JobStatus("IRecalculationJob-gone", "Unknown", 0, null, null));
        var (client, doc, app) = await SignInAsync(jobs).ConfigureAwait(true);
        using var _ = app;

        var settled = await client.GetFromJsonAsync<JsonElement>(SettleUri(doc, "IRecalculationJob-perf2", 5000)).ConfigureAwait(true);

        var job = settled.GetProperty("job");
        Assert.Equal("Succeeded", job.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Object, settled.GetProperty("calcStatus").ValueKind);
        Assert.True(settled.GetProperty("calcStatus").TryGetProperty("activeJobs", out var _), settled.ToString());

        using var gone = await client.GetAsync(SettleUri(doc, "IRecalculationJob-gone", 0)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-phase2-cell-commit")]
    public async Task Settle_без_очікування_відповідає_одразу_поточним_станом()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.GetStatusAsync("IRecalculationJob-busy", Arg.Any<CancellationToken>()).Returns(
            new JobStatus("IRecalculationJob-busy", "Queued", 0, null, null));
        var (client, doc, app) = await SignInAsync(jobs).ConfigureAwait(true);
        using var _ = app;

        var settled = await client.GetFromJsonAsync<JsonElement>(SettleUri(doc, "IRecalculationJob-busy", 0)).ConfigureAwait(true);

        Assert.Equal("Queued", settled.GetProperty("job").GetProperty("state").GetString());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-phase2-cell-commit")]
    public async Task Revalidate_перевіряє_місяці_і_віддає_таблиці_розрахунок_і_річний_результат()
    {
        var (client, doc, app) = await SignInAsync(null).ConfigureAwait(true);
        using var _ = app;
        var period = doc.PeriodKey.Value;

        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/revalidate", UriKind.Relative),
            new { periodKey = period, months = new[] { period, period }, year = true }).ConfigureAwait(true);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(true);
        Assert.True(response.IsSuccessStatusCode, body.ToString());

        var validation = Assert.Single(body.GetProperty("validations").EnumerateArray());
        Assert.Equal(period, validation.GetProperty("periodKey").GetInt32());
        Assert.True(validation.GetProperty("validated").GetBoolean());

        // Річний результат прочитано ПІСЛЯ перевірки — той самий, що GET …/validation?year=true.
        var year = body.GetProperty("yearValidation");
        Assert.True(year.GetProperty("validated").GetBoolean(), body.ToString());
        var stored = await client.GetFromJsonAsync<JsonElement>(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/validation?periodKey={Num(period)}&year=true", UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(stored.GetProperty("messages").GetArrayLength(), year.GetProperty("messages").GetArrayLength());

        var tables = await client.GetFromJsonAsync<JsonElement>(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/tables/status?periodKey={Num(period)}", UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(tables.GetArrayLength(), body.GetProperty("tableStatus").GetArrayLength());
        Assert.Equal(JsonValueKind.Object, body.GetProperty("calcStatus").ValueKind);

        // Без року — річного результату немає.
        using var monthOnly = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/revalidate", UriKind.Relative),
            new { periodKey = period }).ConfigureAwait(true);
        var monthBody = await monthOnly.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(true);
        Assert.Equal(JsonValueKind.Null, monthBody.GetProperty("yearValidation").ValueKind);
        Assert.Single(monthBody.GetProperty("validations").EnumerateArray());
    }

    private static Uri SettleUri(TestDocument doc, string jobId, int waitMs)
        => new(
            $"/api/v1/documents/{Num(doc.DocumentId)}/jobs/{Uri.EscapeDataString(jobId)}/settle?periodKey={Num(doc.PeriodKey.Value)}&waitMs={Num(waitMs)}",
            UriKind.Relative);

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private async Task<(HttpClient Client, TestDocument Doc, IDisposable App)> SignInAsync(IBackgroundJobScheduler? scheduler)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync().ConfigureAwait(false);
        var userName = $"aftr_{Guid.NewGuid():N}"[..20];

        await using (var db = builder.CreateContext())
        {
            var user = new User(userName, userName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);

            var role = new Role(
                EcrCode.Create($"AFTR_{Guid.NewGuid():N}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "After save" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
            db.RolePermissions.Add(new RolePermission(role.Id, "System.ViewHealth"));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Read));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var app = new EcrApiFactory(sql);
        IDisposable owner = app;
        HttpClient client;
        if (scheduler is null)
        {
            client = app.CreateClient();
        }
        else
        {
            var derived = app.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton(scheduler)));
            owner = derived;
            client = derived.CreateClient();
        }

        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return (client, doc, owner);
    }
}
