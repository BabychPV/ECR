// tests/Ecr.Api.Tests/MethodologyAuthoringValidationTests.cs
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
/// Зрозумілі відмови замість <c>500</c> у симуляції методології — V-17(c) третього раунду UX (2026-09-24).
/// </summary>
/// <remarks>
/// ⛔ Відтворено на живому стенді <c>EcrUx</c>: <c>POST …/simulate</c> із <c>periodKey: 0</c> — <c>500</c>
/// (<c>new DateOnly(0, …)</c>), а <c>202613</c> мовчки ставав груднем.
/// ✎ 17.12 (integ-ms-formulas-api-retire): випадки V-17(b) і V-18 (константа, правила, публікація формульної
/// чернетки через API) прибрано разом із формульним авторингом; перевірки правил і публікації формул лишаються
/// в модульних тестах (<c>MethodologyRuleChecks</c>, <c>*PublishTests</c>).
/// </remarks>
[Collection("SqlServer")]
public sealed class MethodologyAuthoringValidationTests(SqlServerFixture sql)
{
    private const string Password = "Api-Methodology-Valid-2026!";

    private static readonly string[] Permissions =
    [
        "Calculation.View",
    ];

    // ── V-17(c) ───────────────────────────────────────────────────────────

    /// <remarks>
    /// Мутація: повернути <c>Math.Clamp</c> без перевірки в
    /// <c>SimulateMethodologyHandler.RequireValidPeriodKey</c> — <c>0</c> дає <c>500</c>,
    /// <c>202613</c> — <c>200</c>; обидва рядки червоні.
    /// </remarks>
    [Theory]
    [InlineData(0)]
    [InlineData(202613)]
    [InlineData(202600)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Симуляція_з_ключем_що_не_є_місяцем_дає_422(int periodKey)
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app).ConfigureAwait(true);
        var stand = await StandAsync().ConfigureAwait(true);

        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/methodologies/{stand.MethodologyId}/simulate", UriKind.Relative),
            new { methodologyVersionId = stand.VersionId, periodKey }).ConfigureAwait(true);

        var problem = await ProblemAsync(response, HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);

        Assert.Equal("err.ECR-CALC-0422.simulatePeriodInvalid", problem.GetProperty("messageKey").GetString());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.5")]
    public async Task Симуляція_з_місяцем_проходить()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app).ConfigureAwait(true);
        var stand = await StandAsync().ConfigureAwait(true);

        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/methodologies/{stand.MethodologyId}/simulate", UriKind.Relative),
            new { methodologyVersionId = stand.VersionId, periodKey = 202612 }).ConfigureAwait(true);

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)}");
    }

    // ── Опора ─────────────────────────────────────────────────────────────

    private static string VersionUrl(Stand stand)
        => $"/api/v1/methodologies/{stand.MethodologyId}/versions/{stand.VersionId}";

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}");

        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>Методологія з версією-чернеткою (наявна формульна, повз обробники).</summary>
    private async Task<Stand> StandAsync()
    {
        await using var db = new EcrDbContext(Options());

        var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);

        var methodology = new Methodology(
            EcrCode.Create($"MV{Guid.NewGuid():N}"[..20]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "V-17/V-18" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1,
            new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc));
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.MethodologyConstants.Add(version.AddNumericConstant(EcrCode.Create("EF_CO2"), 2.5m, unit));

        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Stand(methodology.Id, version.Id, unit);
    }

    private DbContextOptions<EcrDbContext> Options()
        => new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .Options;

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app)
    {
        var name = $"methval_{Guid.NewGuid():N}"[..20];

        await using (var db = new EcrDbContext(Options()))
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));

            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);

            var role = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Methodology validation test" }));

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

        return client;
    }

    private sealed record Stand(int MethodologyId, int VersionId, int UnitId);
}
