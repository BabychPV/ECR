// tests/Ecr.Api.Tests/GasCompositionSweepScopeApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ fx-flert-ui-followups AC-1 (огляд L #1100): правка складу газу ЧЕРЕЗ СЕРВІС (справжній HTTP-шлях, справжня черга в
/// <c>itg.JobProgress</c>) ставить прохід перерахунку суб'єктів із межами — довідники кейсу й складу та діапазон
/// зачеплених місяців, а не прохід «по всьому» (<c>payload = null</c>). <c>CalcSubjectCompositionSqlTests</c> збирає межі
/// руками; цей тест доводить, що їх збирає і передає саме <c>GasCompositionService</c>.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально, не в коміті): (1) у <c>GasCompositionService.EnqueueAsync</c> замінити
/// <c>new CalcSubjectSweepScope(registryIds, …)</c> на <c>null</c> як payload → payload порожній, обидва тести червоні;
/// (2) замінити <c>PeriodKey(affected?.From)</c> на <c>null</c> → <c>fromPeriod</c> не збігається, тести червоні;
/// (3) замінити <c>PeriodKey(affected?.To)</c> на <c>null</c> →
/// <c>Правка_версії_всередині_історії__прохід_отримує_закритий_діапазон</c> червоний (<c>toPeriod</c> = null);
/// (4) передати порожній <c>registryIds</c> → <c>registryIds</c> у payload порожній, тести червоні.
/// ⚠ Рік версій випадковий (2050+): задача з тією самою ціллю, що ще чекає в черзі, зливається, і свіжий тест читав би
/// чужу постановку.
/// </remarks>
[Collection("SqlServer")]
public sealed class GasCompositionSweepScopeApiTests(SqlServerFixture sql)
{
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    private const string Password = "Gas-Sweep-Scope-Api-2026!";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "FX-FLERT-UI-FOLLOWUPS-AC-1")]
    public async Task Нова_версія_складу__прохід_отримує_довідники_і_відкритий_діапазон_від_її_місяця()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit"]);
        var year = 2050 + Random.Shared.Next(0, 40);
        var streamEntryId = await CreateStreamAsync(editor, app);

        // Перша версія кейсу з січня: зачеплено [січень, ∞).
        await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("Sweep scope case", $"{year}-01-01", ("Methane", 97m), ("Ethane", 3m))), app);

        var scope = await ScopeAsync(year * 100 + 1, toPeriod: null);
        Assert.Equal(2, scope.RegistryIds.Count);
        Assert.Equal(2, scope.RegistryIds.Distinct().Count());
        Assert.Equal(year * 100 + 1, scope.FromPeriod);
        Assert.Null(scope.ToPeriod);

        await OkAsync(await editor.DeleteAsync(Url($"streams/{streamEntryId}")), app);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "FX-FLERT-UI-FOLLOWUPS-AC-1")]
    public async Task Правка_версії_всередині_історії__прохід_отримує_закритий_діапазон()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit"]);
        var year = 2050 + Random.Shared.Next(0, 40);
        var streamEntryId = await CreateStreamAsync(editor, app);

        await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("Sweep scope case", $"{year}-01-01", ("Methane", 97m), ("Ethane", 3m))), app);
        await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("Sweep scope case", $"{year}-07-01", ("Methane", 96m), ("Ethane", 4m))), app);

        // Нова версія з березня всередині вікна першої: зачеплено [березень, липень) — діапазон закритий, не «до кінця часів».
        await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("Sweep scope case", $"{year}-03-01", ("Methane", 95m), ("Ethane", 5m))), app);

        var scope = await ScopeAsync(year * 100 + 3, toPeriod: year * 100 + 7);
        Assert.Equal(2, scope.RegistryIds.Count);
        Assert.Equal(year * 100 + 3, scope.FromPeriod);
        Assert.Equal(year * 100 + 7, scope.ToPeriod);

        await OkAsync(await editor.DeleteAsync(Url($"streams/{streamEntryId}")), app);
    }

    private sealed record SweepScopePayload(List<int> RegistryIds, int? FromPeriod, int? ToPeriod);

    /// <summary>Payload задачі проходу з потрібними межами періодів у черзі; відсутній — тест червоний.</summary>
    private async Task<SweepScopePayload> ScopeAsync(int fromPeriod, int? toPeriod)
    {
        var from = fromPeriod.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var to = toPeriod is { } t ? t.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
        var pattern = "%\"fromPeriod\":" + from + ",\"toPeriod\":" + to + "}%";
        await using var db = Context();
        var payloads = await db.Database
            .SqlQuery<string>($"SELECT TOP 5 Payload AS [Value] FROM itg.JobProgress WHERE JobCode LIKE N'%ICalcSubjectCompositionJob' AND Payload LIKE {pattern} ORDER BY StartedAt DESC")
            .ToListAsync();
        if (payloads.Count == 0)
        {
            var seen = await db.Database
                .SqlQuery<string>($"SELECT TOP 5 CONCAT(JobCode, N' | ', State, N' | ', Payload) AS [Value] FROM itg.JobProgress WHERE JobCode LIKE N'%CalcSubjectCompositionJob%' ORDER BY StartedAt DESC")
                .ToListAsync();
            Assert.Fail($"прохід суб'єктів із межами {from}..{to} не поставлено (payload = {pattern}); у черзі: {string.Join(" ;; ", seen)}");
        }

        var parsed = JsonSerializer.Deserialize<SweepScopePayload>(payloads[0], PayloadJson);
        return parsed ?? throw new InvalidOperationException("payload проходу порожній");
    }

    private async Task<long> CreateStreamAsync(HttpClient editor, EcrApiFactory app)
    {
        var name = $"Sweep scope {Guid.NewGuid():N}"[..30];
        var created = await OkAsync(await editor.PostAsJsonAsync(Url("streams"), Stream(name)), app);
        return created.GetProperty("stream").GetProperty("id").GetInt64();
    }

    private static Uri Url(string path) => new($"/api/v1/gas-composition/{path}", UriKind.Relative);

    private static object Stream(string name)
        => new { name, number = "T-1", isOnshore = true, isSour = false, isHmb = false, hmbDoc = (string?)null, group = 1, hidden = false };

    private static object Version(string caseName, string from, params (string Code, decimal Value)[] components)
        => new
        {
            caseName,
            validFrom = from,
            temperatureC = 20m,
            densityOp = (decimal?)null,
            mwHysys = (decimal?)null,
            z = (decimal?)null,
            components = components.Select(c => new { code = c.Code, molPct = c.Value }),
            acceptSumDeviation = false,
        };

    private static async Task<JsonElement> OkAsync(HttpResponseMessage response, EcrApiFactory app)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text} | {app.ErrorsText}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }
    }

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, string[] permissions)
    {
        var name = $"gsw_{Guid.NewGuid():N}"[..20];
        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync();
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Gas sweep scope test" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync();
        }

        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
