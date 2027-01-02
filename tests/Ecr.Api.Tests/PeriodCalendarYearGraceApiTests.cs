// tests/Ecr.Api.Tests/PeriodCalendarYearGraceApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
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
/// ✎ policy-calendar (12.12): календар проєкту віддає річне зміщення, яке сервер ЗАСТОСОВУЄ до проєкту
/// (<c>projectYearGraceOffsetDays</c> = <c>Project.YearGraceOffsetDays</c>, знімок на мить створення), поруч зі значенням
/// політики (<c>policy.yearGraceOffsetDays</c>). Розбіжний випадок: політика 60, проєкт 45.
/// </summary>
/// <remarks>
/// ⛔ Без поля діалог «Manage policies» малював вікно року за значенням політики й обіцяв дату, якої сервер не тримає
/// (вікно року, стани періодів і ворота архівації читають значення проєкту). Мутація: у <c>GetPeriodCalendarHandler</c>
/// віддати <c>policy.YearGraceOffsetDays</c> замість <c>project.YearGraceOffsetDays</c> — червоне.
/// ⚠ Політика — власна для тесту: типову використовують проєкти інших тестів.
/// </remarks>
[Collection("SqlServer")]
public sealed class PeriodCalendarYearGraceApiTests(SqlServerFixture sql)
{
    private const string Password = "Year-Grace-Probe-2026!";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-1.8")]
    public async Task Календар_віддає_зміщення_року_проєкту_а_не_політики()
    {
        var chain = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }
            .BuildAsync(ct: CancellationToken.None).ConfigureAwait(true);

        int projectId;
        await using (var db = NewDb())
        {
            var tag = $"{Guid.NewGuid():N}"[..8];
            var policy = new PeriodPolicy(EcrCode.Create($"YG{tag}"), 0, 15, 45, 60);
            db.PeriodPolicies.Add(policy);
            await db.SaveChangesAsync().ConfigureAwait(true);

            var project = new Project(
                EcrCode.Create($"YG{tag}"), Name("Year grace probe"),
                new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
                chain.TemplateVersionId, PeriodKind.Monthly, policy.Id, "Asia/Atyrau", windowOffsetDays: 45);
            db.Projects.Add(project);
            await db.SaveChangesAsync().ConfigureAwait(true);
            projectId = project.Id;
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, projectId).ConfigureAwait(true);

        using var response = await client.GetAsync(
            new Uri($"/api/v1/projects/{projectId}/periods", UriKind.Relative)).ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {app.ErrorsText}");

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(true)).RootElement;
        Assert.Equal(60, body.GetProperty("policy").GetProperty("yearGraceOffsetDays").GetInt32());
        Assert.Equal(45, body.GetProperty("projectYearGraceOffsetDays").GetInt32());
    }

    /// <summary>Користувач з <c>Document.View</c> і грантом на проєкт.</summary>
    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, int projectId)
    {
        var name = $"yg_{Guid.NewGuid():N}"[..20];

        await using (var db = NewDb())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), Name("Year grace probe"));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Manage));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password })
            .ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return client;
    }

    private EcrDbContext NewDb()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
