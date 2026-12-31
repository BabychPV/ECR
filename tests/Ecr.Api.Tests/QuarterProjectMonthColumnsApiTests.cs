// tests/Ecr.Api.Tests/QuarterProjectMonthColumnsApiTests.cs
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
/// F250: a project of quarters or of its own periods can no longer be made with a template that has columns for single months. Nobody can say
/// which of the three months of a quarter such a column takes. Every door asks the same rule; the projects of that kind that exist stay open, and
/// their next year is made with what they have. The move of a document to another version is in
/// <c>DocumentVersionMigrationTests.QuarterMonths.cs</c>, the next year by the nightly job in <c>ProjectRolloverJobTests</c>.
/// </summary>
/// <remarks>
/// Mutations: <c>MonthColumnFit.Holds</c> answers true - every refusal red; it answers false for months - the second half of the first test red;
/// one door no longer asks <c>MonthColumnGuard</c> - the test of that door red.
/// </remarks>
[Collection("SqlServer")]
public sealed class QuarterProjectMonthColumnsApiTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Password = "Api-F250-Quarters-2026!";

    private const string Refusal = "err.ECR-TMPL-0422.monthColumnsNeedMonths";

    private static readonly string[] Permissions = ["Project.Manage", "Document.View", "Template.Publish"];

    private int maxProjectIdBefore;

    public async Task InitializeAsync() => maxProjectIdBefore = await OwnerModeTestCleanup.CaptureAsync(sql.ConnectionString);

    public async Task DisposeAsync() => await OwnerModeTestCleanup.ResetSinceAsync(sql.ConnectionString, maxProjectIdBefore);

    [Theory]
    [InlineData("Quarterly", null)]
    [InlineData("Custom", 4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F250")]
    public async Task A_new_project_without_months_does_not_take_a_template_with_month_columns(string periodKind, int? count)
    {
        var s = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var code = NewCode();
        var refused = await AssertRefusedAsync(await CreateAsync(client, code, periodKind, count, s.WithMonths.TemplateVersionId));
        Assert.Equal(s.WithMonthsCode, refused.GetProperty("templateCode").GetString());
        Assert.Equal(s.WithMonthsVersion, refused.GetProperty("version").GetString());
        Assert.Equal(0, await CountByCodeAsync(code));

        // Neither half alone is refused.
        await AssertCreatedAsync(app, await CreateAsync(client, NewCode(), periodKind, count, s.Plain.TemplateVersionId));
        await AssertCreatedAsync(app, await CreateAsync(client, NewCode(), "Monthly", null, s.WithMonths.TemplateVersionId));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F250")]
    public async Task A_new_project_of_quarters_does_not_take_it_as_a_second_template_either()
    {
        var s = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var code = NewCode();
        var refused = await AssertRefusedAsync(
            await CreateAsync(client, code, "Quarterly", null, s.Plain.TemplateVersionId, s.WithMonths.TemplateVersionId));
        Assert.Equal(s.WithMonthsCode, refused.GetProperty("templateCode").GetString());
        Assert.Equal(0, await CountByCodeAsync(code));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F250")]
    public async Task A_template_with_month_columns_is_not_added_to_a_project_of_quarters()
    {
        var s = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        await SetPeriodKindAsync(s.Plain.ProjectId, PeriodKind.Quarterly);
        await AssertRefusedAsync(await AttachAsync(client, s.Plain.ProjectId, s.WithMonths.TemplateVersionId));
        await using (var db = Context())
        {
            Assert.Equal(1, await db.ProjectTemplates.CountAsync(t => t.ProjectId == s.Plain.ProjectId));
        }

        await SetPeriodKindAsync(s.Plain.ProjectId, PeriodKind.Monthly);
        await AssertCreatedAsync(app, await AttachAsync(client, s.Plain.ProjectId, s.WithMonths.TemplateVersionId));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F250")]
    public async Task A_copy_of_a_project_of_quarters_with_month_columns_is_not_made()
    {
        var s = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        await SetPeriodKindAsync(s.WithMonths.ProjectId, PeriodKind.Quarterly);
        await SetPeriodKindAsync(s.Plain.ProjectId, PeriodKind.Quarterly);

        var code = NewCode();
        await AssertRefusedAsync(await CloneAsync(client, s.WithMonths.ProjectId, code));
        Assert.Equal(0, await CountByCodeAsync(code));

        await AssertCreatedAsync(app, await CloneAsync(client, s.Plain.ProjectId, code));
    }

    /// <summary>A project of before the list of templates has only its main version, and the copy takes it.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F250")]
    public async Task A_copy_is_not_made_either_when_only_the_main_version_of_the_project_is_known()
    {
        var s = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        await SetPeriodKindAsync(s.WithMonths.ProjectId, PeriodKind.Quarterly);
        await using (var db = Context())
        {
            Assert.Equal(1, await db.ProjectTemplates.Where(t => t.ProjectId == s.WithMonths.ProjectId).ExecuteDeleteAsync());
        }

        var code = NewCode();
        await AssertRefusedAsync(await CloneAsync(client, s.WithMonths.ProjectId, code));
        Assert.Equal(0, await CountByCodeAsync(code));
    }

    /// <summary>The next year brings nothing the project did not have, so it is made, and the project itself opens as before.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F250")]
    public async Task The_next_year_of_a_project_of_quarters_that_has_month_columns_is_made_and_the_project_stays_open()
    {
        var s = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var projectId = s.WithMonths.ProjectId;
        await SetPeriodKindAsync(projectId, PeriodKind.Quarterly);

        var document = await client.GetAsync(Url($"/api/v1/documents/{s.WithMonths.DocumentId}?periodKey={s.WithMonths.PeriodKey.Value}"));
        Assert.True(document.StatusCode == HttpStatusCode.OK, $"{document.StatusCode}: {await document.Content.ReadAsStringAsync()}\n{app.ErrorsText}");

        var made = await client.PostAsJsonAsync(Url($"/api/v1/projects/{projectId}/rollover"), new { });
        Assert.True(made.IsSuccessStatusCode, $"{made.StatusCode}: {await made.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        await using var db = Context();
        var next = await db.Projects.AsNoTracking().SingleAsync(p => p.PredecessorProjectId == projectId);
        Assert.Equal(PeriodKind.Quarterly, next.PeriodKind);
        Assert.Equal(ProjectStatus.Draft, next.Status);
        var template = await db.ProjectTemplates.AsNoTracking().SingleAsync(t => t.ProjectId == next.Id);
        Assert.Equal(s.WithMonths.TemplateVersionId, template.CurrentTemplateVersionId);
    }

    /// <summary>
    /// A project of quarters that was made with a draft: the draft gets a month column and is published. The publication is refused and names the project;
    /// to a person who may not see the project it says only that there is one. With a project of months nothing is said.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F250")]
    [InlineData(PeriodKind.Quarterly, true)]
    [InlineData(PeriodKind.Quarterly, false)]
    [InlineData(PeriodKind.Monthly, true)]
    public async Task A_draft_with_month_columns_is_not_published_under_a_project_of_quarters(PeriodKind kind, bool mayPersonSeeProject)
    {
        var s = await ArrangeAsync();
        var projectId = s.WithMonths.ProjectId;
        await SetPeriodKindAsync(projectId, kind);
        await using var db = Context();
        var code = await db.Database.SqlQuery<string>($"SELECT Code AS Value FROM doc.Project WHERE Id = {projectId}").SingleAsync();
        if (!mayPersonSeeProject)
        {
            await db.ResourceGrants.Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == projectId).ExecuteDeleteAsync();
        }

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);
        var response = await client.PostAsJsonAsync(Url($"/api/v1/template-versions/{s.WithMonths.TemplateVersionId}/publish"), new { reason = "months" });
        var body = await response.Content.ReadAsStringAsync();

        if (kind == PeriodKind.Monthly)
        {
            Assert.DoesNotContain("projectWithoutMonths", body, StringComparison.Ordinal);
            return;
        }

        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Contains(
            mayPersonSeeProject ? "err.ECR-TMPL-0422.projectWithoutMonths\"" : "err.ECR-TMPL-0422.projectWithoutMonthsUnnamed\"", body, StringComparison.Ordinal);
        Assert.Equal(mayPersonSeeProject, body.Contains(code, StringComparison.Ordinal));
        Assert.Equal(TemplateVersionStatus.Draft, await db.TemplateVersions.Where(v => v.Id == s.WithMonths.TemplateVersionId).Select(v => v.Status).SingleAsync());
    }

    private static Uri Url(string path) => new(path, UriKind.Relative);

    private static string NewCode() => $"F250{Guid.NewGuid():N}"[..16].ToUpperInvariant();

    private static Task<HttpResponseMessage> AttachAsync(HttpClient client, int projectId, int versionId)
        => client.PostAsJsonAsync(Url($"/api/v1/projects/{projectId}/templates"), new { templateVersionId = versionId });

    private static Task<HttpResponseMessage> CloneAsync(HttpClient client, int projectId, string code)
        => client.PostAsJsonAsync(Url($"/api/v1/projects/{projectId}/clone"), new { code });

    private async Task<HttpResponseMessage> CreateAsync(
        HttpClient client, string code, string periodKind, int? customPeriodCount, params int[] templateVersionIds)
    {
        int periodPolicyId;
        await using (var db = Context())
        {
            periodPolicyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        }

        return await client.PostAsJsonAsync(Url("/api/v1/projects"), new
        {
            code,
            nameL10n = new Dictionary<string, string> { ["en"] = "2026 site" },
            timeZoneId = "Asia/Atyrau",
            periodKind,
            year = 2026,
            periodPolicyId,
            customPeriodCount,
            templateVersionIds,
        });
    }

    private static async Task<JsonElement> AssertRefusedAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}");
        var root = JsonDocument.Parse(body).RootElement.Clone();
        Assert.Equal("ECR-TMPL-0422", root.GetProperty("errorCode").GetString());
        Assert.Equal(Refusal, root.GetProperty("messageKey").GetString());
        return root;
    }

    private static async Task AssertCreatedAsync(EcrApiFactory app, HttpResponseMessage response)
        => Assert.True(
            response.StatusCode == HttpStatusCode.Created,
            $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}\n{app.ErrorsText}");

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(Url("/api/v1/login/local"), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private async Task<int> CountByCodeAsync(string code)
    {
        await using var db = Context();
        return await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM doc.Project WHERE Code = {code}").SingleAsync();
    }

    /// <summary>As a project made before the rule: no door of the application makes this pair any more.</summary>
    private async Task SetPeriodKindAsync(int projectId, PeriodKind kind)
    {
        await using var db = Context();
        await db.Projects.Where(p => p.Id == projectId).ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, kind));
    }

    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) };
        var withMonths = await builder.BuildAsync(monthColumns: 3);
        var plain = await builder.BuildAsync();

        await using var db = Context();
        foreach (var made in new[] { withMonths, plain })
        {
            db.ProjectTemplates.Add(new ProjectTemplate(made.ProjectId, made.TemplateId, made.TemplateVersionId));
        }

        var userName = $"f250_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"F250_{Guid.NewGuid():N}"[..24]), new LocalizedText(new Dictionary<string, string> { ["en"] = "F250 manager" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in Permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, withMonths.ProjectId, GrantLevel.Manage));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, plain.ProjectId, GrantLevel.Manage));
        await db.SaveChangesAsync();

        var name = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.Id == withMonths.TemplateVersionId)
            .Join(db.Templates, v => v.TemplateId, t => t.Id, (v, t) => new { t.Code, v.Version })
            .SingleAsync();
        return new Scenario(withMonths, plain, userName, name.Code, name.Version);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private sealed record Scenario(
        TestDocument WithMonths, TestDocument Plain, string UserName, string WithMonthsCode, string WithMonthsVersion);
}
