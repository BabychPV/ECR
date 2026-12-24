// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.MonthsJob.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The opening writes one job of the project; that job queues the documents after the commit. An opened month is never seen without
/// its recalculation: the job of the project counts as pending for the documents it names, until their own jobs are there.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    private const string MonthsJobCode = "Ecr.Application.Ports.IProjectMonthsRecalculationJob";

    /// <summary>
    /// Submit and approve are refused while only the job of the project exists, waiting or running. Another such job of the same
    /// project, which names another document, waits all the time and refuses nothing.
    /// </summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Named_document_cannot_be_submitted_or_approved_while_the_job_of_the_project_lives()
    {
        var s = await ArrangeFormulaOnlyMigrationAsync().ConfigureAwait(true);
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await OpenAsync(client, s, sheet: true).ConfigureAwait(true);
        await SetRecalculationStateAsync(s, "Succeeded").ConfigureAwait(true);
        try
        {
            await EnqueueMonthsAsync(app, s, s.Doc.DocumentId + 1_000_000).ConfigureAwait(true);
            await EnqueueMonthsAsync(app, s, s.Doc.DocumentId).ConfigureAwait(true);

            foreach (var action in new[] { "submit", "approve" })
            {
                foreach (var state in new[] { "Queued", "Running" })
                {
                    await SetMonthsJobStateAsync(s, s.Doc.DocumentId, state).ConfigureAwait(true);
                    await AssertPendingAsync(client, s, action).ConfigureAwait(true);
                }

                await SetMonthsJobStateAsync(s, s.Doc.DocumentId, "Succeeded").ConfigureAwait(true);
                await AssertPassesAsync(client, s, action, app).ConfigureAwait(true);
            }

            Assert.Equal("Queued", Assert.Single(await MonthsJobsAsync(s, live: true).ConfigureAwait(true)).State);
        }
        finally
        {
            await EndMonthsJobsAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The opening of a project with three documents: one job, every document pending. Then one job per document with exactly its
    /// two months, merged with one that already waits, and the documents stay pending after the job of the project ended.
    /// </summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Job_of_the_project_queues_one_job_per_document_with_its_months()
    {
        var (s, documents) = await ArrangeMigratedDocumentsAsync("window", documents: 3).ConfigureAwait(true);
        int[] months = [s.Doc.PeriodKey.Value, s.Doc.PeriodKey.Value + 1];
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        try
        {
            await OpenAsync(client, s, sheet: false).ConfigureAwait(true);

            var job = Assert.Single(await MonthsJobsAsync(s, live: true).ConfigureAwait(true));
            Assert.Null(job.DocumentId);
            Assert.Empty(await DocumentJobsAsync(documents).ConfigureAwait(true));
            foreach (var document in documents)
            {
                Assert.All(await PendingAsync(app, document, months).ConfigureAwait(true), r => Assert.Equal(CascadePendingReason.OwnRecalculation, r));
                var active = Assert.Single(await ActiveAsync(app, document).ConfigureAwait(true));
                Assert.Equal(job.JobId, active.JobId);
            }

            // One document already waits with one of the months.
            await using (var scope = app.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<ICalculationTrigger>()
                    .RequestSourceCascadeAsync(documents[1], months[0] / 100, [months[0]], 1, CascadeOrigins.System, CancellationToken.None).ConfigureAwait(true);
            }

            await SetMonthsJobStateAsync(s, documents[0], "Running").ConfigureAwait(true);
            await RunMonthsJobAsync(app, job.Payload!).ConfigureAwait(true);
            await EndMonthsJobsAsync(s).ConfigureAwait(true);

            var queued = await DocumentJobsAsync(documents).ConfigureAwait(true);
            Assert.Equal(documents, queued.Select(q => q.DocumentId!.Value));
            Assert.All(queued, q => Assert.Equal(months, CascadePeriods(q.Payload!)));
            foreach (var document in documents)
            {
                Assert.All(await PendingAsync(app, document, months).ConfigureAwait(true), r => Assert.NotEqual(CascadePendingReason.None, r));
            }
        }
        finally
        {
            await EndMonthsJobsAsync(s).ConfigureAwait(true);
            await EndDocumentJobsAsync(documents).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Twenty openings in a row leave one waiting job and one mark of a sheet that has a result. A second opening while the job runs
    /// gets a job behind it, and both together leave one job per document with every month.
    /// </summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Repeated_openings_lose_nothing_and_do_not_pile_up()
    {
        var (s, documents) = await ArrangeMigratedDocumentsAsync("window", documents: 2).ConfigureAwait(true);
        int[] months = [s.Doc.PeriodKey.Value, s.Doc.PeriodKey.Value + 1];
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            // Older than the migration, which the arrangement puts one day after the creation of the tables.
            await ResultRunAsync(
                db, s, await ResultVersionAsync(db).ConfigureAwait(true), new DateTime(2026, 1, 15, 11, 0, 0, DateTimeKind.Utc)).ConfigureAwait(true);
            for (var i = 0; i < 20; i++)
            {
                await OpenAsync(client, s, sheet: false).ConfigureAwait(true);
                Assert.Equal(1, await SheetMarksAsync(db, documents).ConfigureAwait(true));
                await OpenAsync(client, s, sheet: false, offsetDays: 0).ConfigureAwait(true);
            }

            await OpenAsync(client, s, sheet: false).ConfigureAwait(true);
            var waiting = await MonthsJobsAsync(s, live: true).ConfigureAwait(true);
            Assert.True(waiting.Count == 1, string.Join(Environment.NewLine, waiting.Select(j => $"{j.State} {j.TargetKey} {j.Payload}")));
            var first = waiting[0];

            await SetMonthsJobStateAsync(s, documents[0], "Running").ConfigureAwait(true);
            await OpenAsync(client, s, sheet: false, offsetDays: 0).ConfigureAwait(true);
            await OpenAsync(client, s, sheet: false).ConfigureAwait(true);
            var live = await MonthsJobsAsync(s, live: true).ConfigureAwait(true);
            Assert.Equal(["Queued", "Running"], live.Select(j => j.State).Order(StringComparer.Ordinal));
            Assert.Equal(first.JobId, live.Single(j => j.State == "Running").JobId);
            Assert.Equal(1, await SheetMarksAsync(db, documents).ConfigureAwait(true));

            foreach (var job in live)
            {
                await RunMonthsJobAsync(app, job.Payload!).ConfigureAwait(true);
            }

            var queued = await DocumentJobsAsync(documents).ConfigureAwait(true);
            Assert.Equal(documents, queued.Select(q => q.DocumentId!.Value));
            Assert.All(queued, q => Assert.Equal(months, CascadePeriods(q.Payload!)));
        }
        finally
        {
            await EndMonthsJobsAsync(s).ConfigureAwait(true);
            await EndDocumentJobsAsync(documents).ConfigureAwait(true);
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>Entries of the row journal that mark a whole sheet: they name no row.</summary>
    private static Task<int> SheetMarksAsync(EcrDbContext db, IReadOnlyList<long> documents)
    {
        var ids = JsonSerializer.Serialize(documents);
        return db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value FROM aud.RowChange
             WHERE TableRowId = 0 AND RowKey = N'' AND DocumentId IN (SELECT CAST(d.[value] AS bigint) FROM OPENJSON({ids}) AS d)
            """).SingleAsync();
    }

    /// <summary>
    /// After its last retry the job is failed: the gate lets the document go, as it does after a failed job of the document itself.
    /// Started again, the job holds it again through the job of the document.
    /// </summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Failed_job_of_the_project_releases_the_document_like_its_own_failed_job()
    {
        var (s, documents) = await ArrangeMigratedDocumentsAsync("window", documents: 1).ConfigureAwait(true);
        int[] months = [s.Doc.PeriodKey.Value, s.Doc.PeriodKey.Value + 1];
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        try
        {
            await OpenAsync(client, s, sheet: false).ConfigureAwait(true);
            var job = Assert.Single(await MonthsJobsAsync(s, live: true).ConfigureAwait(true));
            await SetMonthsJobStateAsync(s, documents[0], "Failed").ConfigureAwait(true);

            Assert.All(await PendingAsync(app, documents[0], months).ConfigureAwait(true), r => Assert.Equal(CascadePendingReason.None, r));
            await RunMonthsJobAsync(app, job.Payload!).ConfigureAwait(true);
            Assert.All(await PendingAsync(app, documents[0], months).ConfigureAwait(true), r => Assert.NotEqual(CascadePendingReason.None, r));
            await SetRecalculationStateAsync(s, "Failed").ConfigureAwait(true);
            Assert.All(await PendingAsync(app, documents[0], months).ConfigureAwait(true), r => Assert.Equal(CascadePendingReason.None, r));
        }
        finally
        {
            await EndMonthsJobsAsync(s).ConfigureAwait(true);
            await EndDocumentJobsAsync(documents).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The project is archived, or its document is deleted, while the job waits: the readiness of the archive counts the job, and
    /// the job ends without an error and queues nothing.
    /// </summary>
    /// <param name="deleted">The document does not exist any more; otherwise the project is archived.</param>
    [Theory(Skip = "evidence: one test only")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Job_of_an_archived_project_or_a_deleted_document_ends_cleanly(bool deleted)
    {
        var (s, documents) = await ArrangeMigratedDocumentsAsync("window", documents: 2).ConfigureAwait(true);
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            await OpenAsync(client, s, sheet: false).ConfigureAwait(true);
            var job = Assert.Single(await MonthsJobsAsync(s, live: true).ConfigureAwait(true));
            var readiness = await new ArchiveReadinessStore(db)
                .ReadAsync(s.Doc.ProjectId, DateTime.UtcNow, CancellationToken.None).ConfigureAwait(true);
            Assert.Equal(1, readiness.RecalculationsActive);

            var payload = job.Payload!;
            if (deleted)
            {
                // Two months go through the request of one document, one month through the common one.
                payload = JsonSerializer.Serialize(
                    new ProjectMonthsRecalculationRequest(
                        s.Doc.ProjectId,
                        [
                            new DocumentMonths(documents[1] + 1_000_000, [s.Doc.PeriodKey.Value, s.Doc.PeriodKey.Value + 1]),
                            new DocumentMonths(documents[1] + 1_000_001, [s.Doc.PeriodKey.Value]),
                        ]),
                    JsonSerializerOptions.Web);
            }
            else
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived}, ClosedAt = SYSUTCDATETIME() WHERE Id = {s.Doc.ProjectId};")
                    .ConfigureAwait(true);
            }

            await RunMonthsJobAsync(app, payload).ConfigureAwait(true);

            Assert.Empty(await DocumentJobsAsync(documents).ConfigureAwait(true));
            Assert.Single(await MonthsJobsAsync(s, live: true).ConfigureAwait(true));
        }
        finally
        {
            await EndMonthsJobsAsync(s).ConfigureAwait(true);
        }
    }

    private static async Task EnqueueMonthsAsync(EcrApiFactory app, Scenario s, long documentId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await MigrationRecalculation.EnqueueProjectMonthsAsync(
                scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>(), s.Doc.ProjectId,
                [new CalculationTarget(documentId, s.Doc.PeriodKey)], CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>Executes the job as the worker does: in its own scope, with the payload of the queue.</summary>
    private static async Task RunMonthsJobAsync(EcrApiFactory app, string payload)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IProjectMonthsRecalculationJob>()
            .ExecuteAsync(payload, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<CascadePendingReason>> PendingAsync(EcrApiFactory app, long documentId, int[] months)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var gate = scope.ServiceProvider.GetRequiredService<ISourceCascadePendingGate>();
        var reasons = new List<CascadePendingReason>();
        foreach (var month in months)
        {
            reasons.Add(await gate.GetPendingReasonAsync(documentId, month, CancellationToken.None).ConfigureAwait(false));
        }

        return reasons;
    }

    private static async Task<IReadOnlyList<ActiveRecalculationFact>> ActiveAsync(EcrApiFactory app, long documentId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDocumentCalcStatusStore>()
            .ActiveAsync(documentId, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<JobProgress>> MonthsJobsAsync(Scenario s, bool live)
    {
        var prefix = MonthsTargetPrefix(s);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.JobProgresses.AsNoTracking()
            .Where(j => j.JobCode == MonthsJobCode && j.TargetKey!.StartsWith(prefix) && (!live || j.State == "Queued" || j.State == "Running"))
            .OrderBy(j => j.CreatedAt).ToListAsync().ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<JobProgress>> DocumentJobsAsync(IReadOnlyList<long> documents)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.JobProgresses.AsNoTracking()
            .Where(j => j.JobCode == JobListKinds.RecalculationJobCode && j.DocumentId != null && documents.Contains(j.DocumentId.Value)
                        && (j.State == "Queued" || j.State == "Running"))
            .OrderBy(j => j.DocumentId).ToListAsync().ConfigureAwait(false);
    }

    /// <summary>Sets the state of the last job of the project that names the document.</summary>
    private async Task SetMonthsJobStateAsync(Scenario s, long documentId, string state)
    {
        var job = (await MonthsJobsAsync(s, live: false).ConfigureAwait(false))
            .Last(j => ProjectMonthsRecalculationRequest.Parse(j.Payload).Documents.Any(d => d.Document == documentId));
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.JobProgresses.Where(j => j.JobId == job.JobId)
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.State, state).SetProperty(j => j.UpdatedAt, DateTime.UtcNow)).ConfigureAwait(false);
    }

    private async Task EndMonthsJobsAsync(Scenario s)
    {
        var prefix = MonthsTargetPrefix(s);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.JobProgresses.Where(j => j.JobCode == MonthsJobCode && j.TargetKey!.StartsWith(prefix))
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.State, "Succeeded")).ConfigureAwait(false);
    }

    private async Task EndDocumentJobsAsync(IReadOnlyList<long> documents)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.JobProgresses.Where(j => j.DocumentId != null && documents.Contains(j.DocumentId.Value))
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.State, "Succeeded")).ConfigureAwait(false);
    }

    private static string MonthsTargetPrefix(Scenario s)
        => $"{nameof(IProjectMonthsRecalculationJob)}~{ProjectMonthsRecalculationTarget.PrefixOf(s.Doc.ProjectId)}";

    private static int[] CascadePeriods(string payload)
    {
        using var json = JsonDocument.Parse(payload);
        return [.. json.RootElement.GetProperty("cascadePeriods").EnumerateArray().Select(p => p.GetInt32()).Order()];
    }
}
