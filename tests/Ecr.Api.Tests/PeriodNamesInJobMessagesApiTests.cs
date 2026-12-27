// tests/Ecr.Api.Tests/PeriodNamesInJobMessagesApiTests.cs
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// J17: 202601 is January in a project of months, the first quarter in a project of quarters and the year in a project of years. The message
/// and the error of a job, read by the page of the job and by the list of own jobs, say it in the language of the reader.
/// </summary>
/// <remarks>Real HTTP, SQL and texts of the seed.</remarks>
[Collection("SqlServer")]
public sealed class PeriodNamesInJobMessagesApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Period-Names-2026!";

    /// <param name="kind">Kind of the periods of the project.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="name">What the key 202601 is called.</param>
    /// <param name="listed">How a list of months writes it: a project of months keeps what is stored.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "J17")]
    [InlineData(PeriodKind.Monthly, "en", "January 2026", "2026-01")]
    [InlineData(PeriodKind.Monthly, "ru", "Январь 2026", "2026-01")]
    [InlineData(PeriodKind.Monthly, "kk", "Қаңтар 2026", "2026-01")]
    [InlineData(PeriodKind.Quarterly, "en", "Q1 2026", "Q1 2026")]
    [InlineData(PeriodKind.Quarterly, "ru", "1 кв. 2026", "1 кв. 2026")]
    [InlineData(PeriodKind.Quarterly, "kk", "2026 ж. 1-тоқсан", "2026 ж. 1-тоқсан")]
    [InlineData(PeriodKind.Yearly, "en", "2026", "2026")]
    [InlineData(PeriodKind.Yearly, "ru", "2026", "2026")]
    [InlineData(PeriodKind.Yearly, "kk", "2026", "2026")]
    public async Task A_job_names_its_period_by_the_kind_of_the_project(PeriodKind kind, string language, string name, string listed)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202601).ConfigureAwait(true);
        var (userName, userId) = await UserAsync(document.ProjectId).ConfigureAwait(true);
        var jobId = $"J17#{Guid.NewGuid():N}";
        await using (var db = sql.CreateContext())
        {
            await db.Projects.Where(p => p.Id == document.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, kind)).ConfigureAwait(true);

            var now = DateTime.UtcNow;
            var job = new JobProgress(jobId, "J17", now, userId);
            job.Queue(now, documentId: document.DocumentId);
            job.Begin(now);
            job.Report(
                50,
                JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                    "jobs.recalcMonthsClosed", new Dictionary<string, string> { ["document"] = "D", ["months"] = "2026-01" })),
                now);
            job.Finish(
                "Failed",
                JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                    "jobs.stepFailed.notQueued",
                    new Dictionary<string, string> { ["period"] = "202601", ["periods"] = "202601", ["message"] = "X" })),
                now);
            db.JobProgresses.Add(job);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = app.CreateClient();
            using var login = await client.PostAsJsonAsync(
                new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(true);
            Assert.True(login.IsSuccessStatusCode, $"Sign-in: {login.StatusCode}: {app.ErrorsText}");

            var page = await GetAsync(client, $"/api/v1/jobs/{Uri.EscapeDataString(jobId)}", language).ConfigureAwait(true);
            var error = page.GetProperty("error").GetString()!;
            Assert.Contains($" {name}", error, StringComparison.Ordinal);
            Assert.Contains($"({name})", error, StringComparison.Ordinal);
            Assert.DoesNotContain("202601", error, StringComparison.Ordinal);

            var list = await GetAsync(client, "/api/v1/jobs?mine=true&hideRoutine=false", language).ConfigureAwait(true);
            var items = list.ValueKind == JsonValueKind.Array ? list : list.GetProperty("items");
            var row = items.EnumerateArray().Single(i => i.GetProperty("jobId").GetString() == jobId);
            foreach (var message in new[] { page.GetProperty("message").GetString()!, row.GetProperty("message").GetString()! })
            {
                Assert.Contains($": {listed}.", message, StringComparison.Ordinal);
            }
        }
        finally
        {
            await using var db = sql.CreateContext();
            await db.JobProgresses.Where(j => j.JobId == jobId).ExecuteDeleteAsync().ConfigureAwait(true);
        }
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path, string language)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.AcceptLanguage.ParseAdd(language);
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {response.StatusCode}: {body}");
        using var answer = JsonDocument.Parse(body);
        return answer.RootElement.Clone();
    }

    private async Task<(string UserName, int UserId)> UserAsync(int projectId)
    {
        await using var db = sql.CreateContext();
        var userName = $"pn_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"PN_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Period names" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Manage));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (userName, user.Id);
    }
}
