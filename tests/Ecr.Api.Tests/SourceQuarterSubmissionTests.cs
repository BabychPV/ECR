// tests/Ecr.Api.Tests/SourceQuarterSubmissionTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F231: a project of quarters. A document that reads another one "only when approved" is submitted for its third quarter (209903): the
/// same quarter of the source has to be approved, July-September, and no other. The refusal names that quarter, not its first month (J17).
/// </summary>
/// <remarks>Real HTTP and SQL. A source and its reader are always in one project, so both have quarters.</remarks>
[Collection("SqlServer")]
public sealed class SourceQuarterSubmissionTests(SqlServerFixture sql)
{
    private const string Password = "Source-Quarter-2099!";
    private const int ThirdQuarter = ImpactWorld.March;
    private static readonly DateTime Stamp = new(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc);

    /// <param name="approved">Approved quarters of the source, by number.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="named">What the refusal calls the quarter; <c>null</c> - the submission is not refused because of the source.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F231")]
    [InlineData("", "en", "Q3 2099")]
    [InlineData("1,2,4", "ru", "3 кв. 2099")]
    [InlineData("1", "kk", "2099 ж. 3-тоқсан")]
    [InlineData("3", "en", null)]
    public async Task A_quarter_is_submitted_only_when_the_same_quarter_of_the_source_is_approved(string approved, string language, string? named)
    {
        var world = await ImpactWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly).ConfigureAwait(true);
        await using (var db = sql.CreateContext())
        {
            await db.Projects.Where(p => p.Id == world.Land.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly)).ConfigureAwait(true);
            db.DocumentSheets.Add(new DocumentSheet(world.Land.DocumentId, world.Land.SheetDefId));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        await new TestDocumentBuilder(sql.ConnectionString).OpenPeriodAsync(world.Land).ConfigureAwait(true);
        foreach (var quarter in approved.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = (ThirdQuarter / 100 * 100) + int.Parse(quarter, CultureInfo.InvariantCulture);
            await ImpactWorld.AddStateAsync(sql, world.Source.DocumentId, world.Source.SheetDefId, key, Stamp, Stamp).ConfigureAwait(true);
        }

        var userName = await UserAsync(world.Land.ProjectId).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(true);
        Assert.True(login.IsSuccessStatusCode, $"Sign-in: {login.StatusCode}: {app.ErrorsText}");

        // The page knows it before the click, and so do the issues: the quarter of the source and that it is one.
        var target = await JsonAsync(client, $"/api/v1/documents/{world.Land.DocumentId}/submission-target?sheetDefId={world.Land.SheetDefId}&periodKey={ThirdQuarter}").ConfigureAwait(true);
        var month = target.GetProperty("periods").EnumerateArray().Single(p => p.GetProperty("periodKey").GetInt32() == ThirdQuarter);
        Assert.Equal(
            named is null ? "none" : $"{ThirdQuarter} Quarterly", SourceOf(month, "unapprovedSourcePeriodKey", "unapprovedSourcePeriodKind"));
        var issues = await JsonAsync(client, $"/api/v1/documents/{world.Land.DocumentId}/calculation-issues?periodKey={ThirdQuarter}").ConfigureAwait(true);
        var sources = issues.TryGetProperty("sourceIssues", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        Assert.Equal(named is null, sources.Count == 0);
        Assert.All(sources, s => Assert.Equal($"{ThirdQuarter} Quarterly", SourceOf(s, "sourcePeriodKey", "sourcePeriodKind")));

        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
        using var response = await client.PostAsJsonAsync(
            new Uri(string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{world.Land.DocumentId}/submit"), UriKind.Relative),
            new { sheetDefId = world.Land.SheetDefId, periodKey = ThirdQuarter, acknowledgeWarnings = true }).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        if (named is not null)
        {
            Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
            Assert.Contains(SourceMonthApprovalCheck.MessageKey, body, StringComparison.Ordinal);
            using var problem = JsonDocument.Parse(body);
            Assert.Contains($" {named} ", problem.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
            Assert.Contains($"\"{ThirdQuarter}\"", body, StringComparison.Ordinal);
            Assert.DoesNotContain("209907", body, StringComparison.Ordinal);
        }
        else
        {
            // The refusals above are of the same person and document: what is left to tell is that the source is no reason any more.
            Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.DoesNotContain("sourceMonthNotApproved", body, StringComparison.Ordinal);
        }
    }

    private static string SourceOf(JsonElement row, string key, string kind)
        => row.TryGetProperty(key, out var period) && period.ValueKind == JsonValueKind.Number
            ? $"{period.GetInt32().ToString(CultureInfo.InvariantCulture)} {(row.TryGetProperty(kind, out var name) ? name.GetString() : "no kind")}"
            : "none";

    private static async Task<JsonElement> JsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {response.StatusCode}: {body}");
        using var answer = JsonDocument.Parse(body);
        return answer.RootElement.Clone();
    }

    private async Task<string> UserAsync(int projectId)
    {
        await using var db = sql.CreateContext();
        var userName = $"sq_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"SQ_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Source quarter" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Manage));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return userName;
    }
}
