using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The submit gate "the source month is not approved" lasts until a person acts (often weeks), so it counts in the stored
/// validation counts: the list row, the summary and Issues agree while it holds. When the source sheet is approved or reopened,
/// the existing chain moves the stored count of the consumer: <c>SourceApprovalChangeTrigger</c> → impact job →
/// <c>RecalculationJob</c> → <c>RecalculationRevalidation</c> → <c>IRevalidateDocumentJob</c>.
/// </summary>
/// <remarks>
/// Real HTTP, SQL and background jobs. The source, the consumer, the ApprovedOnly link and the user are created in the test
/// (<see cref="ImpactWorld"/>, period 209903).
/// </remarks>
[Collection("SqlServer")]
public sealed class ValidationStoredCountSourceMonthTests(SqlServerFixture sql)
{
    private const string Password = "Stored-Count-Source-2026!";
    private const int Period = ImpactWorld.March;
    private static readonly DateTime Submitted = new(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Незатверджений_місяць_джерела_однаково_рахується_в_переліку_смузі_й_Issues()
    {
        var (world, userName) = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, userName).ConfigureAwait(true);

        await ValidateAsync(app, client, world.Land.DocumentId).ConfigureAwait(true);

        await AssertParityAsync(app, client, world, gateShown: true).ConfigureAwait(true);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Затвердження_і_повернення_джерела_оновлюють_збережену_кількість_споживача()
    {
        var (world, userName) = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, userName).ConfigureAwait(true);
        await ValidateAsync(app, client, world.Land.DocumentId).ConfigureAwait(true);
        Assert.True(await StoredGateAsync(world).ConfigureAwait(true));

        // Nobody runs "Check" again: only the background chain may write a new stored result. The recalculation may add findings
        // of its own (formula errors), so the test follows the gate in the stored result, and then compares the counts.
        await ActAsync(app, client, world, "approve", new { sheetDefId = world.Source.SheetDefId, periodKey = Period, approved = true })
            .ConfigureAwait(true);
        await AwaitStoredGateAsync(app, world, expected: false, "after the source month is approved").ConfigureAwait(true);
        await AssertParityAsync(app, client, world, gateShown: false).ConfigureAwait(true);

        await ActAsync(app, client, world, "reopen", new { sheetDefId = world.Source.SheetDefId, periodKey = Period, reason = "fix" })
            .ConfigureAwait(true);
        await AwaitStoredGateAsync(app, world, expected: true, "after the source month is reopened").ConfigureAwait(true);
        await AssertParityAsync(app, client, world, gateShown: true).ConfigureAwait(true);
    }

    /// <summary>
    /// F96: a check made while a recalculation is awaited says "at least" in the list. Once nothing is awaited, the exact number comes without
    /// anybody checking again, also when that recalculation was of another month.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F96")]
    public async Task A_check_made_during_a_recalculation_is_made_again_after_it()
    {
        var (world, userName) = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, userName).ConfigureAwait(true);
        var job = $"f96-{Guid.NewGuid():N}";
        var (document, later) = (world.Land.DocumentId, DateTime.UtcNow.AddHours(1));
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO itg.JobProgress (JobId, JobCode, TargetKey, Lane, [Percent], [State], StartedAt, UpdatedAt, CreatedAt, AvailableAt, DocumentId, Payload)
            VALUES ({job}, {typeof(IRecalculationJob).FullName}, {$"doc{document}-p{ImpactWorld.March + 1}-auto"}, N'default', 0, N'Queued',
                    SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), {later}, {document}, N'null')
            """).ConfigureAwait(true);

        await ValidateAsync(app, client, document).ConfigureAwait(true);
        Assert.Equal(CheckSourceNote.Awaited, await StoredRunAsync(world).ConfigureAwait(true));

        await db.JobProgresses.Where(j => j.JobId == job).ExecuteDeleteAsync().ConfigureAwait(true);
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(1);
        while (await StoredRunAsync(world).ConfigureAwait(true) == CheckSourceNote.Awaited)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The check was not made again.\n{app.ErrorsText}");
            await Task.Delay(250).ConfigureAwait(true);
        }
    }

    /// <summary>The run the newest stored check was counted on.</summary>
    private async Task<long> StoredRunAsync(ImpactWorld.World world)
    {
        await using var db = sql.CreateContext();
        var json = await db.ValidationResults.AsNoTracking()
            .Where(r => r.DocumentId == world.Land.DocumentId && r.PeriodKey == Period)
            .OrderByDescending(r => r.Id).Select(r => r.MessagesJson).FirstAsync().ConfigureAwait(false);
        using var saved = JsonDocument.Parse(json);
        return saved.RootElement[0].GetProperty("IssueCounts").GetProperty("src").GetProperty("run").GetInt64();
    }

    private static async Task AssertParityAsync(EcrApiFactory app, HttpClient client, ImpactWorld.World world, bool gateShown)
    {
        var issues = (await GetAsync(app, client, $"documents/{Num(world.Land.DocumentId)}/validation?periodKey={Num(Period)}").ConfigureAwait(false))
            .GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(gateShown, issues.Exists(m => Text(m, "messageKey") == SourceMonthApprovalCheck.MessageKey));

        var issueErrors = issues.Count(m => Text(m, "severity") == "Error"
                                            && Text(m, "messageKey") is not (SourceCascadePendingCheck.MessageKey
                                                or SourceCascadePendingCheck.OwnRecalculationMessageKey));
        var rowErrors = await RowErrorsAsync(app, client, world).ConfigureAwait(false);
        Assert.True(rowErrors == issueErrors, $"row errorCount {rowErrors}, Issues errors {issueErrors}");

        var withIssues = (await GetAsync(
                app, client, $"documents/summary?periodKey={Num(Period)}&projectId={Num(world.Land.ProjectId)}").ConfigureAwait(false))
            .GetProperty("withIssues").GetInt32();
        Assert.Equal(issueErrors > 0 ? 1 : 0, withIssues);
    }

    private static async Task<int> RowErrorsAsync(EcrApiFactory app, HttpClient client, ImpactWorld.World world)
        => (await GetAsync(app, client, $"documents?limit=200&periodKey={Num(Period)}&projectId={Num(world.Land.ProjectId)}").ConfigureAwait(false))
            .GetProperty("items").EnumerateArray()
            .Single(d => d.GetProperty("id").GetInt64() == world.Land.DocumentId)
            .GetProperty("errorCount").GetInt32();

    /// <summary>Whether the latest stored check of the consumer carries the source month gate.</summary>
    private async Task<bool> StoredGateAsync(ImpactWorld.World world)
    {
        await using var db = sql.CreateContext();
        var json = await db.ValidationResults.AsNoTracking()
            .Where(r => r.DocumentId == world.Land.DocumentId && r.PeriodKey == Period)
            .OrderByDescending(r => r.Id).Select(r => r.MessagesJson).FirstAsync().ConfigureAwait(false);
        return json.Contains(SourceMonthApprovalCheck.MessageKey, StringComparison.Ordinal);
    }

    /// <summary>Waits for the condition (the stored result), not for a fixed time.</summary>
    private async Task AwaitStoredGateAsync(EcrApiFactory app, ImpactWorld.World world, bool expected, string when)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(3);
        bool actual;
        while ((actual = await StoredGateAsync(world).ConfigureAwait(false)) != expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }

        Assert.True(actual == expected, $"{when}: the gate in the stored result is {actual}, expected {expected}\n{app.ErrorsText}");
    }

    private static async Task ValidateAsync(EcrApiFactory app, HttpClient client, long documentId)
        => await JsonAsync(app, await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(documentId)}/validate", UriKind.Relative), new { periodKey = Period }).ConfigureAwait(false))
            .ConfigureAwait(false);

    private static async Task ActAsync(EcrApiFactory app, HttpClient client, ImpactWorld.World world, string route, object body)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(world.Source.DocumentId)}/{route}", UriKind.Relative), body).ConfigureAwait(false);
        Assert.True(
            response.IsSuccessStatusCode,
            $"{route}: {response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    private static async Task<JsonElement> GetAsync(EcrApiFactory app, HttpClient client, string path)
        => await JsonAsync(app, await client.GetAsync(new Uri($"/api/v1/{path}", UriKind.Relative)).ConfigureAwait(false)).ConfigureAwait(false);

    private static async Task<JsonElement> JsonAsync(EcrApiFactory app, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static string? Text(JsonElement message, string name)
        => message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Sign-in {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>The source sheet is submitted, not approved; the consumer is a draft; the user manages their project.</summary>
    private async Task<(ImpactWorld.World World, string UserName)> ArrangeAsync()
    {
        var world = await ImpactWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly).ConfigureAwait(false);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await builder.OpenPeriodAsync(world.Source).ConfigureAwait(false);
        await ImpactWorld.AddStateAsync(sql, world.Source.DocumentId, world.Source.SheetDefId, Period, Submitted).ConfigureAwait(false);

        await using var db = builder.CreateContext();
        var userName = $"scsrc_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"SCSRC_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Stored count source" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.Reopen"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, world.Source.ProjectId, GrantLevel.Manage));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (world, userName);
    }
}
