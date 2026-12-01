// tests/Ecr.Api.Tests/Security/PeriodsForeignProjectApiTests.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests.Security;

/// <summary>
/// ✎ b27 (картка pm-foreign-periods, AC-0): менеджер проєкту (<c>Project.Manage</c>, без <c>Document.ViewAll</c>) НЕ читає
/// календар періодів ЧУЖОГО проєкту — тієї самої відмови 404 (S17), що й решта дій над проєктом, у обох режимах доступу.
/// </summary>
/// <remarks>
/// <para>
/// РІШЕННЯ (docs/tz: D-214 «роль, звужена аркушами/періодами, відкриває документи лише за грантом на проєкт», D-443,
/// S17 «невидимий проєкт — 404, як неіснуючий»; D-576: перелік шаблонів проєкту — <c>Document.View</c>, невидимий —
/// 404): читати періоди проєкту, у якому немає жодного гранта, НЕ задумано — право <c>Project.Manage</c> глобальне й
/// «проєкт» не відкриває (P-1201-LIMITS: менеджер звужений до своїх проєктів). Документована поведінка: чужий проєкт —
/// 404; проєкт із грантом ролі (навіть у режимі власника, де календар — читання без чужих документів) — 200.
/// </para>
/// <para>
/// ⛔ МУТАЦІЇ: у <c>GetPeriodCalendarHandler</c> прибрати <c>RequireKnownAsync</c> → «Чужий_проєкт…» червоні (200);
/// у <c>ProjectVisibility.IsKnownByRole</c> замінити <c>MayOwnDocumentsIn</c> на <c>true</c> → червоний
/// «Чужий_проєкт_у_режимі_власника…».
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class PeriodsForeignProjectApiTests(SqlServerFixture sql)
{
    private const string Password = "Foreign-Periods-2026!";

    private static readonly string[] Permissions = ["Project.Manage", "Period.Configure", "Document.View"];

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-pm-foreign-periods")]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Чужий_проєкт_менеджер_без_ViewAll_календаря_не_читає_404_в_обох_режимах(int accessMode)
    {
        var own = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None).ConfigureAwait(true);
        var foreign = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None).ConfigureAwait(true);
        await using (var db = NewDb())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Project SET DocumentAccessMode = {accessMode} WHERE Id IN ({own.ProjectId}, {foreign.ProjectId})")
                .ConfigureAwait(false);
        }

        using var app = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(app, own.ProjectId, GrantLevel.Manage).ConfigureAwait(true);

        using var mine = await manager.GetAsync(new Uri($"/api/v1/projects/{own.ProjectId}/periods", UriKind.Relative)).ConfigureAwait(true);
        using var other = await manager.GetAsync(new Uri($"/api/v1/projects/{foreign.ProjectId}/periods", UriKind.Relative)).ConfigureAwait(true);

        Assert.True(mine.StatusCode == HttpStatusCode.OK, $"власний: {mine.StatusCode}: {app.ErrorsText}");
        Assert.True(other.StatusCode == HttpStatusCode.NotFound, $"чужий: {other.StatusCode}: {app.ErrorsText}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-pm-foreign-periods")]
    public async Task Проєкт_із_грантом_ролі_у_режимі_власника_календар_читається_контроль()
    {
        var project = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None).ConfigureAwait(true);
        await using (var db = NewDb())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Project SET DocumentAccessMode = 1 WHERE Id = {project.ProjectId}").ConfigureAwait(false);
        }

        using var app = new EcrApiFactory(sql);
        using var reader = await SignedInAsync(app, project.ProjectId, GrantLevel.Read).ConfigureAwait(true);

        using var response = await reader.GetAsync(new Uri($"/api/v1/projects/{project.ProjectId}/periods", UriKind.Relative)).ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {app.ErrorsText}");
    }

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, int grantOn, GrantLevel level)
    {
        var name = $"pf_{Guid.NewGuid():N}"[..20];

        await using (var db = NewDb())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            var role = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "foreign periods probe" }));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            foreach (var permission in Permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, grantOn, level));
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
}
