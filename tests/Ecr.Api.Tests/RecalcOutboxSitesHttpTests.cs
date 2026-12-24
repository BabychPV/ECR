using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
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
/// integ-recalc-self-heal AC-1 (A2, A4) through HTTP and SQL Server: the recalculation enqueue fails right after the change
/// committed. With the outbox it is enqueued again within the bound; with the old after-commit path (<c>false</c>) nothing is
/// queued afterwards — the behaviour the outbox repairs. A1 — <c>DocumentVersionMigrationTests.SelfHeal</c>, A3 —
/// <c>MethodologyScriptEndToEndTests.SelfHeal</c>.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "integ-recalc-self-heal")]
[Trait("AC", "AC-1")]
public sealed class RecalcOutboxSitesHttpTests(SqlServerFixture sql)
{
    private const string Password = "Self-Heal-Probe-2026!";

    private readonly TestDocumentBuilder _builder = new(sql.ConnectionString);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A2_month_opened_by_the_policy(bool outbox)
    {
        // The current site month: scheduled under an offset longer than any month, open under offset 0.
        var today = DateTime.UtcNow.AddHours(5);
        var doc = await _builder.BuildAsync((today.Year * 100) + today.Month).ConfigureAwait(true);
        int policyId;
        await using (var db = _builder.CreateContext())
        {
            var policy = new PeriodPolicy(EcrCode.Create($"SH{Guid.NewGuid():N}"[..12]), 40, 60, 90, 90);
            db.PeriodPolicies.Add(policy);
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            await db.SaveChangesAsync().ConfigureAwait(true);
            policyId = policy.Id;
            await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE doc.Project SET PeriodPolicyId = {policyId}, PeriodStart = {new DateOnly(today.Year, 1, 1)},
                       PeriodEnd = {new DateOnly(today.Year, 12, 31)} WHERE Id = {doc.ProjectId}
                """).ConfigureAwait(true);
            var project = await db.Projects.Include(p => p.Periods).SingleAsync(p => p.Id == doc.ProjectId).ConfigureAwait(true);
            project.Activate(DateTime.UtcNow);
            project.Periods.Single().RecomputeBoundaries(policy, SiteTimeZone.Create(project.TimeZoneId).ToTimeZoneInfo());
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var plan = new FailFirstEnqueue.Plan(typeof(IRecalculationJob), documentId: doc.DocumentId);
        using var app = new EcrApiFactory(sql) { ExtraServices = services => FailFirstEnqueue.Register(services, plan, outbox) };
        using var manager = await SignedInAsync(app, doc.ProjectId, GrantLevel.Manage, "Project.Manage").ConfigureAwait(true);
        using var changed = await manager.PutAsJsonAsync(
            new Uri($"/api/v1/projects/period-policies/{policyId}", UriKind.Relative),
            new { openOffsetDays = 0, graceOffsetDays = 60, hardCloseOffsetDays = 90, yearGraceOffsetDays = 90 }).ConfigureAwait(true);
        Assert.True(changed.StatusCode == HttpStatusCode.OK, $"{changed.StatusCode}: {app.ErrorsText}");

        await FailFirstEnqueue.AssertHealedAsync(plan, outbox).ConfigureAwait(true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A4_source_sheet_approved(bool outbox)
    {
        var doc = await _builder.BuildAsync(monthColumns: 1).ConfigureAwait(true);
        await _builder.OpenPeriodAsync(doc).ConfigureAwait(true);
        await using (var db = _builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            await db.SaveChangesAsync().ConfigureAwait(true);
            await db.Templates.Where(t => t.Id == doc.TemplateId).ExecuteUpdateAsync(t => t
                .SetProperty(x => x.SingleDocumentPerProject, true)
                .SetProperty(x => x.SourceState, DocumentSourceState.ApprovedOnly)
                .SetProperty(x => x.SourceRecalculateDependents, true)).ConfigureAwait(true);
        }

        var plan = new FailFirstEnqueue.Plan(typeof(IRegistryImpactRecalculationJob));
        using var app = new EcrApiFactory(sql) { ExtraServices = services => FailFirstEnqueue.Register(services, plan, outbox) };
        using var submitter = await SignedInAsync(app, doc.ProjectId, GrantLevel.Submit, "Document.View").ConfigureAwait(true);
        using var approver = await SignedInAsync(app, doc.ProjectId, GrantLevel.Approve, "Document.View").ConfigureAwait(true);
        using var submitted = await submitter.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/submit", UriKind.Relative),
            new { sheetDefId = doc.SheetDefId, periodKey = doc.PeriodKey.Value }).ConfigureAwait(true);
        Assert.True(submitted.StatusCode == HttpStatusCode.NoContent, $"{submitted.StatusCode}: {app.ErrorsText}");
        Assert.Equal(0, plan.Failures);
        using var approved = await approver.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/approve", UriKind.Relative),
            new { sheetDefId = doc.SheetDefId, periodKey = doc.PeriodKey.Value, approved = true, reason = (string?)null }).ConfigureAwait(true);
        Assert.True(approved.StatusCode == HttpStatusCode.NoContent, $"{approved.StatusCode}: {app.ErrorsText}");

        await FailFirstEnqueue.AssertHealedAsync(plan, outbox).ConfigureAwait(true);
    }

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, int projectId, GrantLevel level, string permission)
    {
        var name = $"heal_{Guid.NewGuid():N}"[..20];
        await using (var db = _builder.CreateContext())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            var role = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Self-heal" }));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, level));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }
}
