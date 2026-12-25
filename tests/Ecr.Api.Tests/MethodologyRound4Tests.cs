// tests/Ecr.Api.Tests/MethodologyRound4Tests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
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
/// Відмови авторингу й публікації методології через HTTP — четвертий раунд UX,
/// лінія B1 (B-01, F-14, F-15/B-12).
/// </summary>
/// <remarks>
/// ⛔ Кожен випадок відтворено аналітиком на стенді <c>EcrUx</c>: неіснуючий
/// <c>unitId</c> — <c>500</c> на FK; автор, що публікує свою версію, бачив
/// «Period not found»; «{count} values diverged…» без числа. Тут — справжній
/// конвеєр (<c>ExceptionHandlingMiddleware</c> підставляє параметри лише
/// рядками), бо саме там і губилося число.
/// </remarks>
[Collection("SqlServer")]
public sealed class MethodologyRound4Tests(SqlServerFixture sql)
{
    private const string Password = "Api-Methodology-R4-2026!";

    private static readonly string[] Permissions =
    [
        "Calculation.View", "Calculation.Publish",
    ];

    // ── F-14 → D-440 ──────────────────────────────────────────────────────

    /// <remarks>
    /// D-440: правило чотирьох очей скасоване — автор, що публікує свою версію, проходить далі до
    /// справжніх перевірок публікації (тут — скрипт без виходів), а не отримує відмову
    /// «чотири ока». Мутація: повернути відмову автору в <c>PublishMethodologyHandler</c> —
    /// 409 замість 422, тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-440")]
    public async Task D440_автор_що_публікує_свою_версію_доходить_до_перевірок_публікації()
    {
        using var app = new EcrApiFactory(sql);
        var signedIn = await SignedInAsync(app).ConfigureAwait(true);
        using var client = signedIn.Client;
        var stand = await StandAsync(authorUserId: signedIn.UserId, script: Ecr.Application.Calculations.Scripting.ScriptStarter.Text)
            .ConfigureAwait(true);

        var problem = await PublishExpecting(client, stand, HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);

        // ✎ 17.12: версія-скрипт (формульну не публікують) — заготовка без виходів зупиняється на перевірках публікації
        // (`publishChecksFailed`), а не на «чотирьох очах».
        Assert.Equal("ECR-CALC-0422", problem.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-CALC-0422.publishChecksFailed", problem.GetProperty("messageKey").GetString());
    }

    // ── D-556 ─────────────────────────────────────────────────────────────

    /// <remarks>
    /// D-556: версія методології-БІБЛІОТЕКИ публікується без золотого набору (виходів у неї немає, очікувань нема
    /// чим задати), а звичайна методологія без набору і далі відмовляє <c>goldenSetEmpty</c>. Мутація: прибрати
    /// <c>RequiresGoldenSet</c> з умови в <c>PublishMethodologyHandler</c> — бібліотека отримує 422 goldenSetEmpty.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-556")]
    public async Task D556_бібліотека_публікується_без_золотого_набору()
    {
        using var app = new EcrApiFactory(sql);
        using var client = (await SignedInAsync(app).ConfigureAwait(true)).Client;
        var stand = await StandAsync(authorUserId: 1, library: true, libraryRules: false, script: "function twice(a) = a * 2;")
            .ConfigureAwait(true);

        var response = await client.PostAsJsonAsync(
            new Uri($"{VersionUrl(stand)}/publish", UriKind.Relative),
            new { changeReason = "D-556", effectiveFrom = "2026-01-01" }).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");

        await using var db = new EcrDbContext(Options());
        Assert.Equal(
            TemplateVersionStatus.Published,
            (await db.MethodologyVersions.AsNoTracking().SingleAsync(v => v.Id == stand.VersionId).ConfigureAwait(true)).Status);
    }

    // ── F-16 ──────────────────────────────────────────────────────────────

    /// <remarks>
    /// Журнал публікацій доходить до клієнта з ІМЕНЕМ того, хто публікував, і
    /// номером версії. Мутація: прибрати <c>LEFT JOIN sec.[User]</c> з
    /// <c>MethodologyStore.ListPublicationsAsync</c> (ім'я — <c>NULL</c>) —
    /// червоне; прибрати фільтр <c>v.MethodologyId</c> — видно чужі публікації.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Журнал_публікацій_віддає_версію_причину_й_ім_я()
    {
        using var app = new EcrApiFactory(sql);
        var signedIn = await SignedInAsync(app).ConfigureAwait(true);
        using var client = signedIn.Client;
        var stand = await StandAsync(authorUserId: 1).ConfigureAwait(true);
        var other = await StandAsync(authorUserId: 1).ConfigureAwait(true);

        await using (var db = new EcrDbContext(Options()))
        {
            foreach (var (versionId, reason) in new[] { (stand.VersionId, "R4M: own"), (other.VersionId, "R4M: other") })
            {
                await db.Database.ExecuteSqlAsync($$"""
                    INSERT INTO aud.PublicationEvent (ChangedAt, EntityType, EntityId, ResultDiffJson, ChangeReason, ChangedByUserId)
                    VALUES (SYSUTCDATETIME(), N'calc.MethodologyVersion', {{versionId}}, N'{"Changes":[{},{}]}', {{reason}}, {{signedIn.UserId}})
                    """).ConfigureAwait(true);
            }
        }

        var response = await client.GetAsync(
            new Uri($"/api/v1/methodologies/{stand.MethodologyId}/publications", UriKind.Relative)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");

        var root = JsonDocument.Parse(body).RootElement;
        var entry = Assert.Single(root.GetProperty("items").EnumerateArray().ToList());
        Assert.False(root.TryGetProperty("part", out var whole) && whole.ValueKind == JsonValueKind.Object);
        Assert.Equal("1.0", entry.GetProperty("version").GetString());
        Assert.Equal("R4M: own", entry.GetProperty("changeReason").GetString());
        Assert.False(string.IsNullOrEmpty(entry.GetProperty("changedByName").GetString()));

        // Each entry carries the text of its differences: the newest 500 come, and the answer says of how many.
        await using (var db = new EcrDbContext(Options()))
        {
            await db.Database.ExecuteSqlAsync($$"""
                INSERT INTO aud.PublicationEvent (ChangedAt, EntityType, EntityId, ResultDiffJson, ChangeReason, ChangedByUserId)
                SELECT TOP (500) DATEADD(SECOND, 1, SYSUTCDATETIME()), N'calc.MethodologyVersion', {{stand.VersionId}}, N'{}', N'R4M: many', {{signedIn.UserId}}
                  FROM sys.all_objects
                """).ConfigureAwait(true);
        }

        var full = JsonDocument.Parse(await client.GetStringAsync(
            new Uri($"/api/v1/methodologies/{stand.MethodologyId}/publications", UriKind.Relative)).ConfigureAwait(true)).RootElement;
        Assert.Equal(500, full.GetProperty("items").GetArrayLength());
        Assert.Equal(501, full.GetProperty("part").GetProperty("total").GetInt32());
    }

    // ── Опора ─────────────────────────────────────────────────────────────

    private static string VersionUrl(Stand stand)
        => $"/api/v1/methodologies/{stand.MethodologyId}/versions/{stand.VersionId}";

    private static async Task<JsonElement> PublishExpecting(HttpClient client, Stand stand, HttpStatusCode expected)
    {
        var response = await client.PostAsJsonAsync(
            new Uri($"{VersionUrl(stand)}/publish", UriKind.Relative),
            new { changeReason = "R4 B1", effectiveFrom = "2026-01-01" }).ConfigureAwait(false);

        return await ProblemAsync(response, expected).ConfigureAwait(false);
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}");

        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>Методологія з версією-чернеткою; вміст — повз обробники.</summary>
    /// <remarks>
    /// ✎ 17.12 (integ-ms-formulas-api-retire): <paramref name="script"/> — версія-скрипт (нові версії публікуються лише
    /// скриптом); без нього — наявна формульна чернетка (читання, журнал).
    /// </remarks>
    private async Task<Stand> StandAsync(int authorUserId, bool library = false, bool libraryRules = true, string? script = null)
    {
        await using var db = new EcrDbContext(Options());

        var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);

        var methodology = new Methodology(
            EcrCode.Create($"R4M{Guid.NewGuid():N}"[..20]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "R4 B1" }));
        if (library)
        {
            methodology.SetKind(MethodologyKind.Library);
        }

        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: authorUserId,
            new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc),
            script is null ? MethodologyEngine.Formulas : MethodologyEngine.Script);
        if (script is not null)
        {
            version.SetScript(script, Ecr.Scripting.ScriptCompiler.Hash(script));
        }

        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.MethodologyConstants.Add(version.AddNumericConstant(EcrCode.Create("EF_CO2"), 2.5m, unit));

        if (library && libraryRules)
        {
            db.MethodologyRules.Add(new MethodologyRule(version.Id, EcrCode.Create("R_ALL"), "{}", 100));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Stand(methodology.Id, version.Id);
    }

    private DbContextOptions<EcrDbContext> Options()
        => new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .Options;

    private async Task<(HttpClient Client, int UserId)> SignedInAsync(EcrApiFactory app)
    {
        var name = $"r4m_{Guid.NewGuid():N}"[..20];
        int userId;

        await using (var db = new EcrDbContext(Options()))
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));

            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);
            userId = user.Id;

            var role = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "R4 B1 methodology test" }));

            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            foreach (var permission in Permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();

        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName = name, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return (client, userId);
    }

    private sealed record Stand(int MethodologyId, int VersionId);
}
