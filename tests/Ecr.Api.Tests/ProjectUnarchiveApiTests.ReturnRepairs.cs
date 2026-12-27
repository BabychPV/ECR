// tests/Ecr.Api.Tests/ProjectUnarchiveApiTests.ReturnRepairs.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>H14, second look: who may stop a return, whose right was taken away, and what two servers do with two returns of one project.</summary>
public sealed partial class ProjectUnarchiveApiTests
{
    /// <summary>
    /// Two servers with their jobs in memory: the second return failed ("the project is busy") while the first still works. The page shows the first.
    /// Its author may stop it there; another manager sees it without that, and gets a refusal if he tries. Stopped, it is told as stopped.
    /// </summary>
    /// <remarks>Mutations: show the newest return; tell every manager that he may stop it.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [Trait("Finding", "H14")]
    public async Task The_page_shows_the_return_that_runs_and_only_its_author_may_stop_it()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await UnfinishedReturnAsync(builder);
        var authorName = await ArrangeUserAsync([doc.ProjectId], "Project.Unarchive", "Project.Manage", "Document.View");
        var managerName = await ArrangeUserAsync([doc.ProjectId], "Project.Unarchive", "Project.Manage", "Document.View");
        using var baseApp = new EcrApiFactory(sql);
        using var app = HotYearApp(baseApp, new MarkingSteps());
        using var author = await SignInAsync(app, baseApp, authorName);
        using var manager = await SignInAsync(app, baseApp, managerName);
        try
        {
            var now = DateTime.UtcNow;
            var running = await ReturnRowAsync(doc.ProjectId, authorName, "Running", now, now);
            _ = await ReturnRowAsync(doc.ProjectId, managerName, "Failed", now, now.AddMilliseconds(5));

            var seen = await ReturnAsync(baseApp, author, doc.ProjectId, _ => true);
            Assert.Equal((running, "Running"), (seen.GetProperty("jobId").GetString(), seen.GetProperty("state").GetString()));
            Assert.True(MayStop(seen));

            Assert.False(MayStop(await ReturnAsync(baseApp, manager, doc.ProjectId, _ => true)));
            var stop = new Uri($"/api/v1/jobs/{Uri.EscapeDataString(running)}/cancel", UriKind.Relative);
            await AssertProblemAsync(baseApp, manager.PostAsync(stop, content: null), HttpStatusCode.Forbidden, "err.ECR-AUTH-0403.jobNotYours");

            using var stopped = await author.PostAsync(stop, content: null);
            Assert.Equal(HttpStatusCode.Accepted, stopped.StatusCode);
            var after = await ReturnAsync(baseApp, author, doc.ProjectId, r => r.GetProperty("state").GetString() == "Cancelled");
            Assert.False(MayStop(after));
        }
        finally
        {
            await ForgetReturnAsync(doc.ProjectId);
        }
    }

    /// <summary>
    /// A return was queued behind another one, and that one was stopped afterwards. Whoever stopped it wants the project to stay in the archive: the
    /// second does nothing and says why, and only a new press opens the project.
    /// </summary>
    /// <remarks>Mutation: let the second open the project.</remarks>
    [Theory]
    [InlineData("Quartz")]
    [InlineData("Database")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [Trait("Finding", "H14")]
    public async Task A_return_that_waited_behind_a_stopped_one_leaves_the_project_in_the_archive(string queue)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await UnfinishedReturnAsync(builder);
        var userName = await ArrangeUserAsync([doc.ProjectId], "Project.Unarchive", "Project.Manage", "Document.View");
        using var baseApp = new EcrApiFactory(sql);
        using var app = HotYearApp(baseApp, new MarkingSteps(), queue);
        using var client = await SignInAsync(app, baseApp, userName);
        try
        {
            // Queued before this press, and stopped after it.
            var now = DateTime.UtcNow;
            var first = await ReturnRowAsync(doc.ProjectId, userName, "Cancelled", now.AddMinutes(-1), now.AddMinutes(10));
            var second = await PressAsync(baseApp, client, doc.ProjectId);

            Assert.Equal(("Failed", "ECR-JOB-0409"), await EndOfAsync(second));
            Assert.Equal("Archived", (await ProjectAsync(doc.ProjectId)).Status);
            Assert.Equal(0, await MarksAsync(builder, doc));

            await using (var db = builder.CreateContext())
            {
                await db.Database.ExecuteSqlAsync($"UPDATE itg.JobProgress SET UpdatedAt = {now.AddMinutes(-1)} WHERE JobId = {first}");
            }

            _ = await PressAsync(baseApp, client, doc.ProjectId);
            await WaitActiveAsync(baseApp, doc.ProjectId);
        }
        finally
        {
            await ForgetReturnAsync(doc.ProjectId);
        }
    }

    /// <summary>
    /// The right was taken away between the press and the run. Another manager reads why: it is about the person who started the return, not about the
    /// reader, and no name is told.
    /// </summary>
    /// <remarks>Mutation: give the refusal of the rights as it is.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [Trait("Finding", "H14")]
    public async Task A_right_taken_away_before_the_run_is_told_about_the_person_who_started_the_return()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await UnfinishedReturnAsync(builder);
        var starterName = await ArrangeUserAsync([doc.ProjectId], "Project.Manage", "Document.View");
        var managerName = await ArrangeUserAsync([doc.ProjectId], "Project.Manage", "Document.View");
        var starter = await UserIdAsync(starterName);
        using var baseApp = new EcrApiFactory(sql);
        using var app = HotYearApp(baseApp, new MarkingSteps());
        using var manager = await SignInAsync(app, baseApp, managerName);
        try
        {
            await using (var scope = app.Services.CreateAsyncScope())
            {
                _ = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IUnarchiveProjectJob>(
                    UnarchiveProjectTarget.Of(doc.ProjectId),
                    new UnarchiveProjectTask(doc.ProjectId, "again", LongOffset, new JobActor(starter, starterName, "en", [], "h14")),
                    CancellationToken.None,
                    starter);
            }

            var seen = await ReturnAsync(baseApp, manager, doc.ProjectId, r => r.GetProperty("state").GetString() == "Failed");
            var error = seen.GetProperty("error").GetString();
            Assert.Contains("person who started the return", error, StringComparison.Ordinal);
            Assert.DoesNotContain(starterName, error, StringComparison.Ordinal);
            Assert.Equal("Archived", (await ProjectAsync(doc.ProjectId)).Status);
        }
        finally
        {
            await ForgetReturnAsync(doc.ProjectId);
        }
    }

    /// <summary>
    /// "Repeat" in the list of one's own jobs, for every kind of job there is: it is offered exactly where the server does not refuse it. The return of a
    /// project is repeated on its own page, so its author is not offered it here.
    /// </summary>
    /// <remarks>
    /// Every user may recalculate approved months: a job made here has no payload, and the server then asks for that right.
    /// Mutations: offer every failed job of one's own; forget a kind that asks for the right of its action.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H14")]
    public async Task Repeat_is_offered_for_every_kind_of_job_exactly_where_it_is_allowed()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var kinds = typeof(IBackgroundJob).Assembly.GetTypes()
            .Where(t => t.IsInterface && t != typeof(IBackgroundJob) && typeof(IBackgroundJob).IsAssignableFrom(t))
            .Select(t => t.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Contains(nameof(IUnarchiveProjectJob), kinds);
        Assert.InRange(kinds.Length, 10, 50);
        string[] all = ["Document.View", "Calculation.RecalculateApprovedDependents"];
        string[][] rights = [all, [.. all, "System.ViewHealth"], [.. all, "System.ViewHealth", "Integration.Manage", "System.RunJob"]];
        using var baseApp = new EcrApiFactory(sql);
        List<string> wrong = [];
        List<string> offeredToAuthor = [];
        foreach (var granted in rights)
        {
            var userName = await ArrangeUserAsync([doc.ProjectId], granted);
            using var client = await SignInAsync(baseApp, baseApp, userName);
            foreach (var kind in kinds)
            {
                await JobRowAsync($"{kind}-{Guid.NewGuid():N}", kind, userName, "Failed", DateTime.UtcNow, DateTime.UtcNow, doc.DocumentId);
            }

            using var response = await client.GetAsync(new Uri("/api/v1/jobs?mine=true&state=Failed", UriKind.Relative));
            var list = await JsonAsync(baseApp, response);
            Assert.Equal(kinds.Length, list.GetArrayLength());
            foreach (var job in list.EnumerateArray())
            {
                var id = job.GetProperty("jobId").GetString()!;
                var offered = job.TryGetProperty("canRepeat", out var can) && can.ValueKind == JsonValueKind.True;
                using var repeat = await client.PostAsync(new Uri($"/api/v1/jobs/{id}/restart", UriKind.Relative), content: null);
                if (offered != (repeat.StatusCode != HttpStatusCode.Forbidden))
                {
                    wrong.Add($"{id[..id.IndexOf('-', StringComparison.Ordinal)]}, {granted.Length} rights: offered {offered}, the server says {(int)repeat.StatusCode}");
                }

                if (offered && granted.Length == all.Length)
                {
                    offeredToAuthor.Add(id[..id.IndexOf('-', StringComparison.Ordinal)]);
                }
            }
        }

        await ExecuteAsync($"DELETE FROM itg.JobProgress WHERE DocumentId = {doc.DocumentId}");
        Assert.Empty(wrong);
        Assert.Equal(
            "IExcelExportJob, IExcelImportJob, IFormulaRecalculationJob, IRecalculationJob", string.Join(", ", offeredToAuthor.Order(StringComparer.Ordinal)));
    }

    private static bool MayStop(JsonElement seen) => seen.TryGetProperty("mayStop", out var may) && may.ValueKind == JsonValueKind.True;

    private async Task<int> UserIdAsync(string userName)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.Users.Where(u => u.UserName == userName).Select(u => u.Id).SingleAsync();
    }

    /// <summary>A return of another server, as the list of jobs keeps it.</summary>
    private async Task<string> ReturnRowAsync(int projectId, string userName, string state, DateTime queued, DateTime updated)
    {
        var jobId = $"{nameof(IUnarchiveProjectJob)}~{UnarchiveProjectTarget.Of(projectId)}~{Guid.NewGuid():N}";
        await JobRowAsync(jobId, typeof(IUnarchiveProjectJob).FullName!, userName, state, queued, updated, documentId: null);
        return jobId;
    }

    private async Task JobRowAsync(string jobId, string code, string userName, string state, DateTime queued, DateTime updated, long? documentId)
    {
        var author = await UserIdAsync(userName);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, CreatedByUserId, DocumentId)
            VALUES ({jobId}, {code}, {state}, 40, {queued}, {updated}, SYSUTCDATETIME(), {queued}, {author}, {documentId});
            """);
    }

    /// <summary>State and code of the failure of a job that is over.</summary>
    private async Task<(string State, string? ErrorCode)> EndOfAsync(string jobId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var job = await db.JobProgresses.AsNoTracking().Where(p => p.JobId == jobId).Select(p => new { p.State, p.ErrorCode }).SingleAsync();
            if (job.State is not ("Queued" or "Running"))
            {
                return (job.State, job.ErrorCode);
            }

            Assert.True(DateTime.UtcNow < deadline, $"{jobId} did not end: {job.State}");
            await Task.Delay(100);
        }
    }
}
