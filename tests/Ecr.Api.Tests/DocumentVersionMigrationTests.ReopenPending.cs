// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.ReopenPending.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-reopen-after-version-migration, condition of the coordinator (#1449, 08:07Z): a migration that changed only formulas marks
/// nothing when the month opens, so submit and approve must be refused while the queued recalculation is waiting or running.
/// </summary>
/// <remarks>
/// Mutation proof (not committed): drop <c>SourceCascadePendingCheck</c> in <c>SubmitSheetHandler</c> or <c>ApproveSheetHandler</c> -
/// the gate test is red; queue after the commit when the queue is in the database - the transaction test is red.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>The real queue of the host holds the job; both modes of the queue.</summary>
    /// <param name="database">The queue in the database; otherwise Quartz in memory.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Returned_sheet_cannot_be_submitted_or_approved_until_the_queued_recalculation_ends(bool database)
    {
        var s = await ArrangeFormulaOnlyMigrationAsync().ConfigureAwait(true);
        var left = await LeaveSilentRecalculationAsync().ConfigureAwait(true);
        using var app = QueueHost(database);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var quartz = database
            ? null
            : await app.Services.GetRequiredService<Quartz.ISchedulerFactory>().GetScheduler().ConfigureAwait(true);
        if (quartz is not null)
        {
            // The job stays queued, as before a free worker takes it.
            await quartz.Standby().ConfigureAwait(true);
        }

        try
        {
            await OpenAsync(client, s, sheet: true).ConfigureAwait(true);

            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Empty(await RowJournalAsync(db, s.Doc.DocumentId).ConfigureAwait(true));
            var job = Assert.Single(await db.JobProgresses.AsNoTracking()
                .Where(j => j.DocumentId == s.Doc.DocumentId && j.JobCode.EndsWith(nameof(IRecalculationJob))
                            && (j.State == "Queued" || j.State == "Running"))
                .ToListAsync().ConfigureAwait(true));
            var target = $"{nameof(IRecalculationJob)}~{CalculationTrigger.AutoTargetOf(s.Doc.DocumentId, s.Doc.PeriodKey)}";
            Assert.Equal(database ? target : null, job.TargetKey);
            Assert.True(database || job.JobId.StartsWith(target + "~", StringComparison.Ordinal), job.JobId);

            await AssertPendingAsync(client, s, "submit").ConfigureAwait(true);
            await SetRecalculationStateAsync(s, "Running").ConfigureAwait(true);
            await AssertPendingAsync(client, s, "submit").ConfigureAwait(true);
            await SetRecalculationStateAsync(s, "Succeeded").ConfigureAwait(true);
            await AssertPassesAsync(client, s, "submit", app).ConfigureAwait(true);

            await SetRecalculationStateAsync(s, "Queued").ConfigureAwait(true);
            await AssertPendingAsync(client, s, "approve").ConfigureAwait(true);
            await SetRecalculationStateAsync(s, "Running").ConfigureAwait(true);
            await AssertPendingAsync(client, s, "approve").ConfigureAwait(true);
            await SetRecalculationStateAsync(s, "Succeeded").ConfigureAwait(true);
            await AssertPassesAsync(client, s, "approve", app).ConfigureAwait(true);

            if (quartz is not null)
            {
                await using var scope = app.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>()
                    .CancelAsync(job.JobId, CancellationToken.None).ConfigureAwait(true);
            }
        }
        finally
        {
            await SetRecalculationStateAsync(s, "Succeeded").ConfigureAwait(true);
            if (quartz is not null)
            {
                await quartz.Start().ConfigureAwait(true);
            }

            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.JobProgresses.Where(j => j.JobId == left).ExecuteDeleteAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A recalculation that an earlier test left queued and that has just become stale. The start of a host with the queue in memory then opens every
    /// intent closed since it was queued, so also the one of the migration above: submit was refused with «failed attempts: 1».
    /// </summary>
    private async Task<string> LeaveSilentRecalculationAsync()
    {
        var jobId = $"silent-{Guid.NewGuid():N}";
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await new JobProgressStore(db)
            .QueueAsync(
                jobId, typeof(IRecalculationJob).FullName!, DateTime.UtcNow - IJobProgressStore.StaleAfter - TimeSpan.FromMinutes(1), CancellationToken.None)
            .ConfigureAwait(false);
        return jobId;
    }

    /// <summary>
    /// The queue in the database gets the job in the transaction of the opening: nobody sees the open month without its job. The
    /// in-memory queue gets it after the commit, otherwise the job could start on the month that is still closed.
    /// </summary>
    /// <param name="way">The sheet returned from approved, or a longer project window.</param>
    /// <param name="enlists">The queue takes part in the transaction of the caller.</param>
    [Theory]
    [InlineData("sheet", true)]
    [InlineData("sheet", false)]
    [InlineData("window", true)]
    [InlineData("window", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Month_and_its_recalculation_appear_together_when_the_queue_is_in_the_database(string way, bool enlists)
    {
        var sheet = way == "sheet";
        var s = sheet ? await ArrangeFormulaOnlyMigrationAsync().ConfigureAwait(true) : await ArrangeLockedMonthAsync(false).ConfigureAwait(true);
        if (!sheet)
        {
            await MigrateRecordingJobsAsync(s).ConfigureAwait(true);
        }

        // One document - its own job. A window may open many documents: in the transaction only the job of the project.
        var target = !sheet && enlists
            ? ProjectMonthsRecalculationTarget.Of(Assert.Single(ProjectMonthsRecalculationRequest.Of(
                s.Doc.ProjectId, [new CalculationTarget(s.Doc.DocumentId, s.Doc.PeriodKey)])))
            : CalculationTrigger.AutoTargetOf(s.Doc.DocumentId, s.Doc.PeriodKey);
        var committed = new List<bool>();
        var jobs = new TailRecordingScheduler
        {
            EnlistsInCallerTransaction = enlists,
            OnEnqueue = key =>
            {
                if (key == target)
                {
                    committed.Add(OpeningCommitted(s, sheet));
                }
            },
        };

        await OpenRecordingJobsAsync(s, sheet, jobs).ConfigureAwait(true);

        Assert.Equal([!enlists], committed);
    }

    /// <summary>In-memory queue: a failure of the next step after the commit does not lose the recalculation.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Recalculation_is_queued_even_when_the_step_after_the_opening_fails()
    {
        var s = await ArrangeFormulaOnlyMigrationAsync().ConfigureAwait(true);
        var jobs = new TailRecordingScheduler();
        var materialization = Substitute.For<IMaterializationScheduler>();
        materialization.EnlistsInCallerTransaction.Returns(false);
        materialization.EnqueueAfterSheetReturnAsync(default, default, default, default)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("synthetic failure")));
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            Install(services, jobs, probe: null);
            services.AddScoped(_ => materialization);
        }));
        using var client = await SignedInAsync(app, s.UserName, baseApp).ConfigureAwait(true);

        using var response = await SendOpenAsync(client, s, sheet: true).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Single(jobs.Calls, c => c.TargetKey == CalculationTrigger.AutoTargetOf(s.Doc.DocumentId, s.Doc.PeriodKey));
    }

    /// <summary>An approved month migrated to a version where only a formula differs: no row is added, removed or restored.</summary>
    private async Task<Scenario> ArrangeFormulaOnlyMigrationAsync()
    {
        var s = await ArrangeLockedMonthAsync(approved: true).ConfigureAwait(false);
        _ = await AddFormulaSheetAsync(s, "FRM", included: false, targetExpression: "2 * 22").ConfigureAwait(false);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var roleId = await db.RoleAssignments.Where(a => a.UserId == s.UserId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
            db.RolePermissions.Add(new RolePermission(roleId, "Document.View"));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await MigrateRecordingJobsAsync(s).ConfigureAwait(false);
        return s;
    }

    /// <summary>
    /// A host with the real queue. In the database mode its worker is off: the job stays as the test sets it. In the other mode it does not store
    /// the jobs of an ended process: that opens closed intents of all tests (<see cref="RecordedQueue"/>).
    /// </summary>
    internal EcrApiFactory QueueHost(bool database)
        => database
            ? new EcrApiFactory(sql)
            {
                Settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" },
                ExtraServices = services => services.Remove(services.Single(
                    d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(JobWorker))),
            }
            : new EcrApiFactory(sql) { ExtraServices = services => services.RemoveAll<LostRecalculations>() };

    /// <summary>Whether another connection already sees the opening (a row the transaction still holds is skipped). The changed column
    /// is read on purpose: an index without it holds no lock of the opening and would show the row.</summary>
    private bool OpeningCommitted(Scenario s, bool sheet)
    {
        using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return (sheet
            ? db.Database.SqlQuery<int>(
                $"SELECT COUNT(*) AS Value FROM wf.ApprovalState WITH (READCOMMITTEDLOCK, READPAST) WHERE DocumentId = {s.Doc.DocumentId} AND [Status] = {(byte)DocumentStatus.Draft}")
            : db.Database.SqlQuery<int>(
                $"SELECT COUNT(*) AS Value FROM doc.Project WITH (READCOMMITTEDLOCK, READPAST) WHERE Id = {s.Doc.ProjectId} AND WindowOffsetDays > 0"))
            .AsEnumerable().Single() == 1;
    }

    private async Task SetRecalculationStateAsync(Scenario s, string state)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE itg.JobProgress
               SET [State] = {state}, UpdatedAt = SYSUTCDATETIME(), HeartbeatAt = SYSUTCDATETIME()
             WHERE DocumentId = {s.Doc.DocumentId} AND JobCode LIKE N'%IRecalculationJob';
            """).ConfigureAwait(false);
    }

    private static async Task AssertPendingAsync(
        HttpClient client, Scenario s, string action, string messageKey = SourceCascadePendingCheck.OwnRecalculationMessageKey)
    {
        using var response = await SheetActionAsync(client, s, action).ConfigureAwait(false);
        await AssertProblemAsync(
            response, HttpStatusCode.UnprocessableEntity, "ECR-SUB-4221", messageKey)
            .ConfigureAwait(false);
    }

    private async Task AssertPassesAsync(HttpClient client, Scenario s, string action, EcrApiFactory app)
    {
        using var response = await SheetActionAsync(client, s, action).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NoContent)
        {
            Assert.Fail($"{action}: {response.StatusCode}: {body}\n{app.ErrorsText}\n{await OpenIntentsAsync().ConfigureAwait(false)}");
        }
    }

    /// <summary>The newest open intents of the database, of other tests too: the refusal names the id of the one that holds the sheet.</summary>
    private async Task<string> OpenIntentsAsync()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var intents = await db.Set<RecalcOutboxItem>().AsNoTracking()
            .Where(i => i.DispatchedAt == null).OrderByDescending(i => i.Id).Take(20).ToListAsync().ConfigureAwait(false);
        return $"Open intents at {DateTime.UtcNow:O}:\n" + string.Join('\n', intents.Select(i =>
            $"{i.Id} {i.Kind} {i.DedupKey}, attempts {i.Attempts}, created {i.CreatedAt:O}, next {i.AvailableAt:O}, error: {i.LastError ?? "none"}"));
    }

    /// <summary>Submits or approves the sheet of the target version.</summary>
    private static Task<HttpResponseMessage> SheetActionAsync(HttpClient client, Scenario s, string action)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/{action}", UriKind.Relative),
            new
            {
                sheetDefId = s.TargetSheetDefId,
                periodKey = s.Doc.PeriodKey.Value,
                acknowledgeWarnings = true,
                approved = true,
                reason = (string?)null,
            });
}
