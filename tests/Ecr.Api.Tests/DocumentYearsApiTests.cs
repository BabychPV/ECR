// tests/Ecr.Api.Tests/DocumentYearsApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ b27 documents-years: <c>GET /api/v1/documents/years</c> — роки фільтра «Year» переліку документів одним запитом, лише з
/// проєктів, які читач бачить. Рік, у якому є періоди лише невидимого проєкту, не називається.
/// </summary>
/// <remarks>
/// Мутаційний доказ (локально, не в коміті): у <c>ListDocumentYearsHandler</c> замінити <c>visibleProjects</c> на всі проєкти
/// (напр. передати у сховище всі <c>doc.Project</c>) → червоніє <c>Рік_лише_невидимого_проєкту_не_називається</c>.
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentYearsApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Document-Years-2026!";
    private const string Permission = "Document.View";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-documents-years")]
    public async Task Роки_видимих_проєктів_від_новішого_без_року_невидимого()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);

        // Allow: грант на A (2026) і B (2027) — обидва роки, від новішого; 2031 проєкту C читачеві закритий.
        var two = await NewUserAsync(Permission, s.ProjectA, s.ProjectB).ConfigureAwait(true);
        using var twoClient = await SignedInAsync(app, two).ConfigureAwait(true);
        Assert.Equal([2027, 2026], await YearsAsync(app, twoClient).ConfigureAwait(true));

        // Контроль сценарію: з грантом на C той самий запит бачить 2031.
        var all = await NewUserAsync(Permission, s.ProjectA, s.ProjectB, s.ProjectC).ConfigureAwait(true);
        using var allClient = await SignedInAsync(app, all).ConfigureAwait(true);
        var years = await YearsAsync(app, allClient).ConfigureAwait(true);
        Assert.Contains(2031, years);
        Assert.Equal(years.OrderByDescending(y => y), years);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-documents-years")]
    public async Task Рік_лише_невидимого_проєкту_не_називається()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);

        // Deny: грант лише на A — ні 2027 (B), ні 2031 (C).
        var one = await NewUserAsync(Permission, s.ProjectA).ConfigureAwait(true);
        using var client = await SignedInAsync(app, one).ConfigureAwait(true);

        Assert.Equal([2026], await YearsAsync(app, client).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-documents-years")]
    public async Task Без_права_Document_View_відмова()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);

        var denied = await NewUserAsync("Template.View", s.ProjectA, s.ProjectB, s.ProjectC).ConfigureAwait(true);
        using var client = await SignedInAsync(app, denied).ConfigureAwait(true);

        using var response = await client.GetAsync(new Uri("/api/v1/documents/years", UriKind.Relative)).ConfigureAwait(true);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {text}\n{app.ErrorsText}");
        Assert.DoesNotContain("2031", text, StringComparison.Ordinal);
    }

    private static async Task<List<int>> YearsAsync(EcrApiFactory app, HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/api/v1/documents/years", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return [.. JsonDocument.Parse(body).RootElement.GetProperty("years").EnumerateArray().Select(e => e.GetInt32())];
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Користувач з окремою роллю (одне право) і грантами Read на перелічені проєкти.</summary>
    private async Task<string> NewUserAsync(string permission, params int[] projectIds)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var userName = $"yrs_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);

        var role = new Role(
            EcrCode.Create($"YRS_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Document years test" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, permission));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        foreach (var projectId in projectIds)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Read));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return userName;
    }

    /// <summary>Три проєкти з періодами в РІЗНІ роки: A — 2026, B — 2027, C — 2031 (такі роки інші тести колекції не створюють).</summary>
    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var a = await builder.BuildAsync(periodKey: 202601, columnCount: 1, rowCount: 1).ConfigureAwait(false);
        var b = await builder.BuildAsync(periodKey: 202701, columnCount: 1, rowCount: 1).ConfigureAwait(false);
        var c = await builder.BuildAsync(periodKey: 203101, columnCount: 1, rowCount: 1).ConfigureAwait(false);
        return new Scenario(a.ProjectId, b.ProjectId, c.ProjectId);
    }

    private sealed record Scenario(int ProjectA, int ProjectB, int ProjectC);
}
