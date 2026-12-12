using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// <c>GET /api/v1/jobs/statistics</c> — статистика продуктивності фонових задач (екран «Jobs», вкладка «Statistics»).
/// </summary>
/// <remarks>
/// ⛔ Таблиця <c>itg.JobRunHistory</c> спільна для колекції <c>SqlServer</c>, тому числа стверджуються лише для
/// <c>mine=true</c> свіжого користувача: його запуски — єдині, що він бачить. Запуски пише справжній
/// <see cref="JobProgressStore"/> (старт → завершення), тобто перевіряється весь шлях: завершення запуску →
/// історія → відповідь.
///
/// ⛔ Мутації: прибрати фільтр автора в <c>JobRunHistoryReader.ReadAsync</c> — червоний перший тест (чужий запуск
/// у числах); прибрати перевірку права в обробнику — червоний другий.
/// </remarks>
[Collection("SqlServer")]
public sealed class JobStatisticsApiTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Password = "Api-Jobs-Statistics-2026!";
    private const string ViewHealth = "System.ViewHealth";
    private const string FastCode = "Ecr.Tests.Probe.JobStatistics.Fast";
    private const string SlowCode = "Ecr.Tests.Probe.JobStatistics.Slow";

    private static readonly DateTime From = new(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddDays(7);
    private static readonly DateTime CompareFrom = From.AddDays(-7);

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Прибирає власні рядки журналу й історії.</summary>
    public async Task DisposeAsync()
    {
        await using var db = NewContext();
        await db.JobRunHistory.Where(h => h.JobCode == FastCode || h.JobCode == SlowCode).ExecuteDeleteAsync()
            .ConfigureAwait(false);
        await db.JobProgresses.Where(j => j.JobCode == FastCode || j.JobCode == SlowCode).ExecuteDeleteAsync()
            .ConfigureAwait(false);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Мої_запуски_підсумок_групи_тренд_найдовші_і_години_а_чужі_не_входять()
    {
        using var app = new EcrApiFactory(sql);
        var (client, me) = await SignedInAsync(app).ConfigureAwait(true);
        using var _ = client;
        var (otherClient, other) = await SignedInAsync(app).ConfigureAwait(true);
        otherClient.Dispose();

        // Вікно: два швидких (2 с і 4 с, очікування 1 с і 3 с) і один повільний провал (90 хв через межу години,
        // очікування 2 с).
        await RunAsync(me, FastCode, From.AddHours(10), seconds: 2, waitSeconds: 1).ConfigureAwait(true);
        await RunAsync(me, FastCode, From.AddHours(11), seconds: 4, waitSeconds: 3).ConfigureAwait(true);
        await RunAsync(me, SlowCode, From.AddDays(1).AddMinutes(30), seconds: 90 * 60, state: "Failed", waitSeconds: 2)
            .ConfigureAwait(true);
        // Попереднє вікно: один швидкий (1 с). Поза обома вікнами і чужий — не входять.
        await RunAsync(me, FastCode, CompareFrom.AddHours(5), seconds: 1).ConfigureAwait(true);
        await RunAsync(me, FastCode, To.AddHours(1), seconds: 500).ConfigureAwait(true);
        await RunAsync(other, SlowCode, From.AddHours(12), seconds: 7000).ConfigureAwait(true);

        var stats = await GetAsync(client, Url(mine: true)).ConfigureAwait(true);

        Assert.False(stats.GetProperty("truncated").GetBoolean());
        Assert.Equal("type", stats.GetProperty("groupBy").GetString());

        var totals = stats.GetProperty("totals");
        Assert.Equal(3, totals.GetProperty("runs").GetInt32());
        Assert.Equal(5_406_000, totals.GetProperty("totalMs").GetInt64());
        Assert.Equal(4_000, totals.GetProperty("medianMs").GetInt64());
        Assert.Equal(5_400_000, totals.GetProperty("p95Ms").GetInt64());
        Assert.Equal(2_000, totals.GetProperty("avgWaitMs").GetInt64());
        Assert.Equal(1, totals.GetProperty("failed").GetInt32());
        Assert.Equal(5_400_000, totals.GetProperty("failedMs").GetInt64());
        Assert.Equal(1, stats.GetProperty("previous").GetProperty("runs").GetInt32());

        var groups = stats.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal([SlowCode, FastCode], groups.Select(g => g.GetProperty("jobCode").GetString()));
        Assert.Equal(2, groups[1].GetProperty("runs").GetInt32());
        Assert.Equal(4_000, groups[1].GetProperty("p95Ms").GetInt64());
        Assert.Equal(1, groups[1].GetProperty("previousRuns").GetInt32());
        Assert.Equal(1_000, groups[1].GetProperty("previousP95Ms").GetInt64());
        Assert.Equal(JsonValueKind.Null, groups[0].GetProperty("previousP95Ms").ValueKind);

        var slowest = stats.GetProperty("slowest").EnumerateArray().First();
        Assert.Equal(SlowCode, slowest.GetProperty("jobCode").GetString());
        Assert.Equal("Failed", slowest.GetProperty("state").GetString());
        Assert.Equal(5_400_000, slowest.GetProperty("durationMs").GetInt64());

        // 00:30 → 02:00 наступної доби: 30 хв + 60 хв у двох годинах.
        var busy = stats.GetProperty("hours").EnumerateArray()
            .Where(h => h.GetProperty("start").GetDateTime().ToUniversalTime() >= From.AddDays(1))
            .Select(h => h.GetProperty("busyMs").GetInt64())
            .ToList();
        Assert.Equal([30 * 60_000L, 60 * 60_000L], busy);

        // Групування за автором: одна група — я, з ім'ям.
        var byAuthor = await GetAsync(client, Url(mine: true, groupBy: "author")).ConfigureAwait(true);
        var author = Assert.Single(byAuthor.GetProperty("groups").EnumerateArray().ToList());
        Assert.Equal(me, author.GetProperty("userId").GetInt32());
        Assert.False(string.IsNullOrEmpty(author.GetProperty("userDisplayName").GetString()));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_mine_і_без_права_відмова_з_правом_чужі_запуски_видно()
    {
        using var app = new EcrApiFactory(sql);
        var (stranger, strangerId) = await SignedInAsync(app).ConfigureAwait(true);
        using var _s = stranger;

        await RunAsync(strangerId, SlowCode, From.AddHours(3), seconds: 77).ConfigureAwait(true);

        // ⛔ 403, а не порожня статистика.
        var denied = await stranger.GetAsync(new Uri(Url(mine: false), UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains(ViewHealth, await denied.Content.ReadAsStringAsync().ConfigureAwait(true), StringComparison.Ordinal);

        var (admin, _) = await SignedInAsync(app, ViewHealth).ConfigureAwait(true);
        using var _a = admin;

        var all = await GetAsync(admin, Url(mine: false)).ConfigureAwait(true);
        Assert.Contains(
            all.GetProperty("groups").EnumerateArray(),
            g => g.GetProperty("jobCode").GetString() == SlowCode && g.GetProperty("maxMs").GetInt64() >= 77_000);

        // Власних запусків у адміністратора немає: `mine=true` — нулі, не відмова.
        var own = await GetAsync(admin, Url(mine: true)).ConfigureAwait(true);
        Assert.Equal(0, own.GetProperty("totals").GetProperty("runs").GetInt32());
    }

    [Theory]
    [InlineData("groupBy=month", "jobStatisticsGroupBy")]
    [InlineData("to=2026-11-01T00:00:00Z", "jobStatisticsWindow")]
    [InlineData("to=2027-02-01T00:00:00Z", "jobStatisticsWindow")]
    [InlineData("compareFrom=2026-11-05T00:00:00Z", "jobStatisticsWindow")]
    [InlineData("compareFrom=2026-01-01T00:00:00Z", "jobStatisticsWindow")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Невідоме_групування_і_вікно_поза_межами_відхиляються(string overrideQuery, string messageKey)
    {
        using var app = new EcrApiFactory(sql);
        var (client, _) = await SignedInAsync(app).ConfigureAwait(true);
        using var _c = client;

        // Останній однойменний параметр не перемагає сам собою — базовий запит збирається без нього.
        var name = overrideQuery[..overrideQuery.IndexOf('=', StringComparison.Ordinal)];
        var query = Url(mine: true).Split('?')[1].Split('&').Where(p => !p.StartsWith(name + "=", StringComparison.Ordinal));
        var url = "/api/v1/jobs/statistics?" + string.Join('&', query.Append(overrideQuery));

        var response = await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("err.ECR-REQ-0422." + messageKey, body, StringComparison.Ordinal);
    }

    private static string Url(bool mine, string? groupBy = null)
    {
        static string Iso(DateTime value) => Uri.EscapeDataString(value.ToString("O", CultureInfo.InvariantCulture));

        return $"/api/v1/jobs/statistics?from={Iso(From)}&to={Iso(To)}&compareFrom={Iso(CompareFrom)}"
               + (groupBy is null ? string.Empty : $"&groupBy={groupBy}")
               + (mine ? "&mine=true" : string.Empty);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");

        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private EcrDbContext NewContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    /// <summary>Один запуск справжнім сховищем журналу: постановка → старт → завершення.</summary>
    private async Task RunAsync(
        int userId, string code, DateTime start, int seconds, string state = "Succeeded", int? waitSeconds = null)
    {
        await using var db = NewContext();
        var store = new JobProgressStore(db);
        var jobId = $"jstat-{Guid.NewGuid():N}";

        await store
            .QueueAsync(jobId, code, start.AddSeconds(-(waitSeconds ?? 0)), CancellationToken.None, createdByUserId: userId)
            .ConfigureAwait(false);
        await store.StartAsync(jobId, code, start, CancellationToken.None).ConfigureAwait(false);
        await store
            .FinishAsync(jobId, state, state == "Failed" ? "probe" : null, start.AddSeconds(seconds), CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task<(HttpClient Client, int UserId)> SignedInAsync(EcrApiFactory app, params string[] permissions)
    {
        var name = $"jstat_{Guid.NewGuid():N}"[..20];
        int userId;

        await using (var db = NewContext())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));

            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);
            userId = user.Id;

            if (permissions.Length > 0)
            {
                var role = new Role(
                    Ecr.Domain.ValueObjects.EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                    new Ecr.Domain.ValueObjects.LocalizedText(
                        new Dictionary<string, string> { ["en"] = "Jobs statistics test" }));
                db.Roles.Add(role);
                await db.SaveChangesAsync().ConfigureAwait(false);

                foreach (var permission in permissions)
                {
                    db.RolePermissions.Add(new RolePermission(role.Id, permission));
                }

                db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }

        var client = app.CreateClient();

        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName = name, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return (client, userId);
    }
}
