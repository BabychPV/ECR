using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F390: "My tasks" shows what a person started (a button, F9, a menu) with its result, whoever queued the job first; what the system queued
/// after their save only while it waits, runs or has failed.
/// </summary>
public sealed partial class JobListMineTests
{
    private const string Drawer = "mine=true&hideRoutine=true&hideChildren=true&limit=21";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F390")]
    public async Task What_a_person_started_is_shown_with_its_result_and_what_a_save_started_only_while_it_matters()
    {
        using var app = new EcrApiFactory(sql);
        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;
        var stranger = await SignedInAsync(app).ConfigureAwait(true);
        using var theirs = stranger.Client;
        var now = DateTime.UtcNow;
        var formula = typeof(IFormulaRecalculationJob).FullName!;
        var whole = typeof(IRecalculationJob).FullName!;

        var permitButton = await AddJobAsync(author.UserId, formula, "Succeeded", now).ConfigureAwait(true);
        var recalculate = await AddJobAsync(author.UserId, whole, "Succeeded", now).ConfigureAwait(true);
        var joined = await AddJobAsync(stranger.UserId, whole, "Succeeded", now).ConfigureAwait(true);
        foreach (var id in new[] { permitButton, recalculate, joined })
        {
            await AskAsync(author.UserId, id).ConfigureAwait(true);
        }

        var afterSave = await AddJobAsync(author.UserId, formula, "Succeeded", now).ConfigureAwait(true);
        var afterHeader = await AddJobAsync(author.UserId, whole, "Succeeded", now).ConfigureAwait(true);
        var stopped = await AddJobAsync(author.UserId, whole, "Cancelled", now).ConfigureAwait(true);
        var failed = await AddJobAsync(author.UserId, whole, "Failed", now).ConfigureAwait(true);
        var running = Assert.Single(await QueueAsync(author.UserId, count: 1).ConfigureAwait(true));
        var foreign = await AddJobAsync(stranger.UserId, whole, "Failed", now).ConfigureAwait(true);

        var shown = await IdsAsync(client, app, Drawer).ConfigureAwait(true);
        Assert.Equal(
            new[] { permitButton, recalculate, joined, failed, running }.Order(StringComparer.Ordinal), shown.Order(StringComparer.Ordinal));

        // The whole list of one's own has everything, but still nothing of others that was not asked for.
        var all = await IdsAsync(client, app, "mine=true").ConfigureAwait(true);
        Assert.Equal(shown.Concat([afterSave, afterHeader, stopped]).Order(StringComparer.Ordinal), all.Order(StringComparer.Ordinal));
        Assert.Equal(8, await TotalAsync(client, app, "mine=true").ConfigureAwait(true));

        // The author of a joined job sees it as before: here a system one, not asked for by them.
        Assert.Equal([foreign], await IdsAsync(theirs, app, Drawer).ConfigureAwait(true));

        // And its state can be followed by who has joined it, not by anybody.
        Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(client, joined).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOfAsync(client, foreign).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOfAsync(theirs, recalculate).ConfigureAwait(true));
    }

    /// <summary>
    /// The queueing without a transaction, and the service dies before the request is recorded: the author sees the job until it has
    /// succeeded; pressed again it is theirs.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F390")]
    public async Task A_job_whose_request_was_lost_is_seen_until_it_succeeds_and_again_after_another_press()
    {
        using var app = new EcrApiFactory(sql);
        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;
        var jobId = Assert.Single(await QueueAsync(author.UserId, count: 1).ConfigureAwait(true));

        Assert.Equal([jobId], await IdsAsync(client, app, Drawer).ConfigureAwait(true));
        await using (var db = Context())
        {
            await new JobProgressStore(db).FinishAsync(jobId, "Succeeded", null, DateTime.UtcNow, CancellationToken.None).ConfigureAwait(true);
        }

        Assert.Empty(await IdsAsync(client, app, Drawer).ConfigureAwait(true));
        await AskAsync(author.UserId, jobId).ConfigureAwait(true);
        Assert.Equal([jobId], await IdsAsync(client, app, Drawer).ConfigureAwait(true));
    }

    /// <summary>Asking for a job gives its state; its words, file and names only while the document may be read.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F390")]
    public async Task Of_a_job_on_a_document_that_may_no_longer_be_read_only_the_state_is_told()
    {
        const string file = "3f1c0b0e9a2d4c6e8b7a5f4d3c2b1a09";
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202604).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var reader = await SignedInAsync(app, "Document.View", "Document.Export").ConfigureAwait(true);
        using var client = reader.Client;
        var export = typeof(IExcelExportJob).FullName!;
        var own = $"{_tag}#{Guid.NewGuid():N}"[..40];
        var joined = $"{_tag}#{Guid.NewGuid():N}"[..40];
        await using (var db = Context())
        {
            var role = await db.RoleAssignments.Where(a => a.UserId == reader.UserId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.ResourceGrants.Add(new ResourceGrant(role, ResourceKind.Project, document.ProjectId, GrantLevel.Read));
            foreach (var (id, author) in new[] { (own, (int?)reader.UserId), (joined, null) })
            {
                var now = DateTime.UtcNow;
                var job = new JobProgress(id, export, now, author);
                job.Queue(now, documentId: document.DocumentId);
                job.Report(100, file, now);
                job.Finish("Succeeded", null, now);
                db.JobProgresses.Add(job);
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        await AskAsync(reader.UserId, own).ConfigureAwait(true);
        await AskAsync(reader.UserId, joined).ConfigureAwait(true);

        var before = await JobsAsync(client).ConfigureAwait(true);
        Assert.All(before, job =>
        {
            Assert.Contains(file, job.GetProperty("resultUrl").GetString(), StringComparison.Ordinal);
            Assert.NotNull(job.GetProperty("documentKey").GetString());
        });

        await using (var db = Context())
        {
            await db.ResourceGrants.Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == document.ProjectId)
                .ExecuteDeleteAsync().ConfigureAwait(true);
        }

        // The rights of a person are remembered for a while; a new process has nothing remembered.
        using var later = new EcrApiFactory(sql);
        using var again = await SignInAgainAsync(later, reader).ConfigureAwait(true);
        var after = await JobsAsync(again).ConfigureAwait(true);

        Assert.Equal(2, after.Count);
        foreach (var job in after)
        {
            Assert.Equal("Succeeded", job.GetProperty("state").GetString());
            foreach (var name in new[] { "message", "resultUrl", "documentKey", "documentNameL10n", "projectCode", "createdByDisplayName" })
            {
                Assert.Equal(JsonValueKind.Null, job.GetProperty(name).ValueKind);
            }

            var id = job.GetProperty("jobId").GetString()!;
            var status = await again.GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/jobs/{Uri.EscapeDataString(id)}", UriKind.Relative)).ConfigureAwait(true);
            Assert.Equal("Succeeded", status.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, status.GetProperty("message").ValueKind);
            Assert.Equal(JsonValueKind.Null, status.GetProperty("resultUrl").ValueKind);
        }

        var download = await again
            .GetAsync(new Uri($"/api/v1/documents/{document.DocumentId}/export/{file}", UriKind.Relative)).ConfigureAwait(true);
        Assert.False(download.IsSuccessStatusCode);
    }

    /// <summary>AC-P: the drawer asks every few seconds; ten thousand jobs of a month cost it the commands of one.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F390")]
    public async Task Ten_thousand_jobs_cost_the_commands_of_one()
    {
        using var app = new EcrApiFactory(sql);
        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;
        var old = DateTime.UtcNow.AddDays(-2);
        await AskAsync(author.UserId, await AddJobAsync(author.UserId, _tag, "Succeeded", old).ConfigureAwait(true)).ConfigureAwait(true);
        await CommandsOfAsync(client, hideRoutine: true).ConfigureAwait(true); // the first request fills the caches
        var (oneShown, one) = await CommandsOfAsync(client, hideRoutine: true).ConfigureAwait(true);

        await using (var db = Context())
        {
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            for (var i = 0; i < 10_000; i++)
            {
                var job = new JobProgress($"{_tag}#{Guid.NewGuid():N}"[..40], _tag, old, author.UserId);
                job.Finish("Succeeded", null, old);
                db.JobProgresses.Add(job);
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO itg.JobRequest (UserId, JobId, RequestedAt)
                SELECT TOP (5000) {author.UserId}, JobId, SYSUTCDATETIME() FROM itg.JobProgress AS p
                 WHERE JobCode = {_tag} AND NOT EXISTS (SELECT 1 FROM itg.JobRequest AS r WHERE r.JobId = p.JobId)
                """).ConfigureAwait(true);
        }

        try
        {
            var (allShown, all) = await CommandsOfAsync(client, hideRoutine: true).ConfigureAwait(true);

            Assert.Single(oneShown);
            Assert.Equal(50, allShown.Count);
            Assert.True(one.Count == all.Count, $"1 job: {one.Count} commands, 10 000 jobs: {all.Count}.\n{string.Join('\n', all.Except(one))}");
            Assert.Equal(5001, await RequestsOfAsync(author.UserId).ConfigureAwait(true));
        }
        finally
        {
            await using var db = Context();
            await db.JobRequests.Where(r => r.UserId == author.UserId).ExecuteDeleteAsync().ConfigureAwait(true);
            await db.JobProgresses.Where(p => p.JobCode == _tag).ExecuteDeleteAsync().ConfigureAwait(true);
        }
    }

    private async Task AskAsync(int userId, string jobId)
    {
        await using var db = Context();
        await new JobProgressStore(db).MarkAskedAsync(jobId, userId, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<int> RequestsOfAsync(int userId)
    {
        await using var db = Context();
        return await db.JobRequests.CountAsync(r => r.UserId == userId).ConfigureAwait(false);
    }

    private static async Task<HttpStatusCode> StatusOfAsync(HttpClient client, string jobId)
    {
        using var answer = await client.GetAsync(new Uri($"/api/v1/jobs/{Uri.EscapeDataString(jobId)}", UriKind.Relative)).ConfigureAwait(false);
        return answer.StatusCode;
    }

    private static async Task<List<JsonElement>> JobsAsync(HttpClient client)
        => [.. (await client.GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/jobs?{Drawer}", UriKind.Relative)).ConfigureAwait(false)).EnumerateArray()];

    private static async Task<HttpClient> SignInAgainAsync(EcrApiFactory app, Session person)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = person.Name, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }
}
