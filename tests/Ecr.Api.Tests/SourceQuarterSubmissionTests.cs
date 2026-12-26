// tests/Ecr.Api.Tests/SourceQuarterSubmissionTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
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
/// same quarter of the source has to be approved, July-September, and no other.
/// </summary>
/// <remarks>Real HTTP and SQL. A source and its reader are always in one project, so both have quarters.</remarks>
[Collection("SqlServer")]
public sealed class SourceQuarterSubmissionTests(SqlServerFixture sql)
{
    private const string Password = "Source-Quarter-2099!";
    private const int ThirdQuarter = ImpactWorld.March;
    private const string July = "209907";
    private static readonly DateTime Stamp = new(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc);

    /// <param name="approved">Approved quarters of the source, by number.</param>
    /// <param name="refused">Whether the submission is refused because of the source.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F231")]
    [InlineData("", true)]
    [InlineData("1,2,4", true)]
    [InlineData("3", false)]
    public async Task A_quarter_is_submitted_only_when_the_same_quarter_of_the_source_is_approved(string approved, bool refused)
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

        using var response = await client.PostAsJsonAsync(
            new Uri(string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{world.Land.DocumentId}/submit"), UriKind.Relative),
            new { sheetDefId = world.Land.SheetDefId, periodKey = ThirdQuarter, acknowledgeWarnings = true }).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        if (refused)
        {
            Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
            Assert.Contains(SourceMonthApprovalCheck.MessageKey, body, StringComparison.Ordinal);
            Assert.Contains(July, body, StringComparison.Ordinal);
        }
        else
        {
            // The refusals above are of the same person and document: what is left to tell is that the source is no reason any more.
            Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.DoesNotContain("sourceMonthNotApproved", body, StringComparison.Ordinal);
        }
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
