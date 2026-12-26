// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.WaitingIntents.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// integ-recalc-self-heal, second part: a migration that changes only rows keeps its recalculation in the outbox, submit and approve
/// wait for a stored intent as they do for a job, and a failed job of the project is a failure of the documents it names.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>The queue fails right after the commit: the recalculation of the changed rows is queued again by itself.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-1")]
    public async Task Recalculation_of_changed_rows_failing_after_commit_is_enqueued_again_within_the_bound()
    {
        var s = await ArrangeRemovedRowAsync().ConfigureAwait(true);
        var plan = new FailFirstEnqueue.Plan(typeof(IRecalculationJob), documentId: s.Doc.DocumentId);
        using var app = new EcrApiFactory(sql) { ExtraServices = services => FailFirstEnqueue.Register(services, plan, outbox: true) };
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        await MigrateAsync(client, s, app).ConfigureAwait(true);

        await FailFirstEnqueue.AssertHealedAsync(plan, outbox: true).ConfigureAwait(true);
    }

    /// <summary>
    /// The same after the collection "from a month": that test asks for no recalculation, so its two months wait in the outbox for any
    /// dispatcher, and they are dispatched while this one waits. They are jobs of another document, one for each month.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-1")]
    public async Task Months_that_another_test_left_waiting_are_not_the_jobs_of_the_changed_rows()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var before = await db.RecalcOutbox.MaxAsync(i => (long?)i.Id).ConfigureAwait(true) ?? 0;
        var documentBefore = await db.Documents.MaxAsync(d => (long?)d.Id).ConfigureAwait(true) ?? 0;
        await З_місяця_подія_джерела_до_X_лягає_в_таблицю_старої_версії_а_від_X_нової_без_дублів().ConfigureAwait(true);
        var waiting = await db.RecalcOutbox.AsNoTracking().Where(i => i.Id > before && i.DispatchedAt == null)
            .Select(i => new { i.Id, i.PayloadJson, i.CreatedAt, i.AvailableAt, i.Attempts, i.LastError }).ToListAsync().ConfigureAwait(true);

        // F176: two of its own document, one for each month. A third for both months together is no writer of the move: with the queue in memory
        // a host that stops while the formulas of the document are calculated stores that work for the next start (LostRecalculations).
        var documents = await db.Documents.Where(d => d.Id > documentBefore).Select(d => d.Id).ToListAsync().ConfigureAwait(true);
        var left = waiting.FindAll(i => documents.Exists(d => i.PayloadJson.Contains($"\"documentId\":{d},", StringComparison.Ordinal))
            && (i.PayloadJson.Contains("\"periodKeys\":[209909]", StringComparison.Ordinal) || i.PayloadJson.Contains("\"periodKeys\":[209910]", StringComparison.Ordinal)));
        var jobs = await db.JobProgresses.AsNoTracking().Where(j => j.DocumentId != null && documents.Contains(j.DocumentId.Value))
            .OrderBy(j => j.CreatedAt).Select(j => new { j.JobId, j.State, j.CreatedAt, j.StartedAt, j.UpdatedAt, j.ErrorCode }).ToListAsync().ConfigureAwait(true);
        Assert.True(
            left.Count == 2,
            $"Documents {string.Join(", ", documents)}: {left.Count} waiting intents instead of 2; all that wait: {string.Join(" ", waiting)}; jobs of the documents: {string.Join(" ", jobs)}");

        var s = await ArrangeRemovedRowAsync().ConfigureAwait(true);
        var plan = new FailFirstEnqueue.Plan(typeof(IRecalculationJob), documentId: s.Doc.DocumentId);
        using var app = new EcrApiFactory(sql) { ExtraServices = services => FailFirstEnqueue.Register(services, plan, outbox: true) };
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await MigrateAsync(client, s, app).ConfigureAwait(true);

        // Their minute is over now, as it is in the order that turned the test above red.
        var ids = left.Select(i => i.Id).ToList();
        await db.RecalcOutbox.Where(i => ids.Contains(i.Id))
            .ExecuteUpdateAsync(i => i.SetProperty(x => x.AvailableAt, DateTime.UtcNow.AddMinutes(-1))).ConfigureAwait(true);
        var deadline = DateTime.UtcNow.AddMinutes(1);
        while (await db.RecalcOutbox.AnyAsync(i => ids.Contains(i.Id) && i.DispatchedAt == null).ConfigureAwait(true))
        {
            Assert.True(DateTime.UtcNow < deadline, "The months of the other test were not dispatched.");
            await Task.Delay(250).ConfigureAwait(true);
        }

        await FailFirstEnqueue.AssertHealedAsync(plan, outbox: true).ConfigureAwait(true);
        Assert.True(
            plan.Enqueued.All(key => key.StartsWith($"doc{s.Doc.DocumentId}-", StringComparison.Ordinal)),
            $"Own document {s.Doc.DocumentId}, enqueued {string.Join(", ", plan.Enqueued)}; left waiting {string.Join(", ", left.Select(i => i.PayloadJson))}");
    }

    /// <summary>
    /// With the queue in the database the changed rows are stored as an intent in the transaction of the migration and become ONE job
    /// of the project that names the document and its month.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-1")]
    public async Task Changed_rows_are_stored_as_an_intent_and_become_one_job_of_the_project()
    {
        var s = await ArrangeRemovedRowAsync().ConfigureAwait(true);
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        try
        {
            await MigrateAsync(client, s, app).ConfigureAwait(true);

            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var payload = $"\"projectId\":{s.Doc.ProjectId},";
            var intent = await db.RecalcOutbox.AsNoTracking()
                .SingleAsync(i => i.Kind == RecalcIntents.DocumentPeriods && i.PayloadJson.Contains(payload)).ConfigureAwait(true);
            Assert.NotNull(intent.DispatchedAt);

            var job = Assert.Single(await MonthsJobsAsync(s, live: true).ConfigureAwait(true));
            var named = Assert.Single(ProjectMonthsRecalculationRequest.Parse(job.Payload).Documents);
            Assert.Equal(s.Doc.DocumentId, named.Document);
            Assert.Equal([s.Doc.PeriodKey.Value], named.Months);
            Assert.Empty(await DocumentJobsAsync([s.Doc.DocumentId]).ConfigureAwait(true));
        }
        finally
        {
            await EndMonthsJobsAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A month opened after a migration, and the queue (not in the database) fails right after the commit: queued again by itself.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-1")]
    public async Task Recalculation_of_an_opened_month_failing_after_commit_is_enqueued_again_within_the_bound()
    {
        var s = await ArrangeFormulaOnlyMigrationAsync().ConfigureAwait(true);
        var plan = new FailFirstEnqueue.Plan(typeof(IRecalculationJob), documentId: s.Doc.DocumentId);
        using var app = new EcrApiFactory(sql) { ExtraServices = services => FailFirstEnqueue.Register(services, plan, outbox: true) };
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        await OpenAsync(client, s, sheet: true).ConfigureAwait(true);

        await FailFirstEnqueue.AssertHealedAsync(plan, outbox: true).ConfigureAwait(true);
    }

    /// <summary>
    /// There is no job yet, only the stored intent (the queue failed): submit and approve are refused as for a job, however old it is.
    /// Dispatched, it holds nothing. One that cannot be read holds only up to the limit; after that "Validate" warns.
    /// </summary>
    /// <param name="kind">Kind of the intent.</param>
    [Theory]
    [InlineData(RecalcIntents.MigrationRecalc)]
    [InlineData(RecalcIntents.DocumentPeriods)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Submit_and_approve_wait_for_a_stored_intent(string kind)
    {
        var s = await ArrangeFormulaOnlyMigrationAsync().ConfigureAwait(true);
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await OpenAsync(client, s, sheet: true).ConfigureAwait(true);
        await SetRecalculationStateAsync(s, "Succeeded").ConfigureAwait(true);
        var month = s.Doc.PeriodKey.Value;
        var intent = IntentOf(kind, s.Doc.ProjectId, s.Doc.DocumentId, month);
        try
        {
            foreach (var action in new[] { "submit", "approve" })
            {
                await StoreIntentAsync(intent, DateTime.UtcNow.AddDays(-1)).ConfigureAwait(true);
                Assert.True(await HeldAsync(app, s.Doc.DocumentId, month).ConfigureAwait(true));
                using (var refused = await SheetActionAsync(client, s, action).ConfigureAwait(true))
                {
                    Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
                }

                await EndIntentsAsync(intent).ConfigureAwait(true);
                await AssertPassesAsync(client, s, action, app).ConfigureAwait(true);
            }

            intent = IntentOf(RecalcIntents.DocumentPeriods, s.Doc.ProjectId, s.Doc.DocumentId, month) with { PayloadJson = "not json" };
            await StoreIntentAsync(intent, DateTime.UtcNow).ConfigureAwait(true);
            Assert.True(await HeldAsync(app, s.Doc.DocumentId, month).ConfigureAwait(true));
            await EndIntentsAsync(intent).ConfigureAwait(true);

            await StoreIntentAsync(intent, DateTime.UtcNow.AddHours(-1)).ConfigureAwait(true);
            Assert.False(await HeldAsync(app, s.Doc.DocumentId, month).ConfigureAwait(true));
            using var validated = await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/validate", UriKind.Relative),
                new { periodKey = month }).ConfigureAwait(true);
            Assert.Contains(
                SourceCascadePendingCheck.OverdueMessageKey, await validated.Content.ReadAsStringAsync().ConfigureAwait(true),
                StringComparison.Ordinal);
        }
        finally
        {
            await EndIntentsAsync(intent).ConfigureAwait(true);
        }
    }

    /// <summary>An intent for another document, year or project holds nothing here.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Stored_intent_holds_only_its_own_documents_and_years()
    {
        var s = await ArrangeLockedMonthAsync(approved: false).ConfigureAwait(true);
        var (project, document, month) = (s.Doc.ProjectId, s.Doc.DocumentId, s.Doc.PeriodKey.Value);

        // The number of this project is the start of the other number: a search by a prefix would mix them up.
        var otherProject = (project * 10) + 2;
        var own = IntentOf(RecalcIntents.DocumentPeriods, project, document, month);
        RecalcIntent[] foreign =
        [
            IntentOf(RecalcIntents.DocumentPeriods, project, document + 1_000_000, month),
            IntentOf(RecalcIntents.DocumentPeriods, project, document, month + 100),
            IntentOf(RecalcIntents.MigrationRecalc, otherProject, document, month),
        ];
        using var app = QueueHost(database: true);
        try
        {
            foreach (var intent in foreign)
            {
                await StoreIntentAsync(intent, DateTime.UtcNow).ConfigureAwait(true);
            }

            Assert.False(await HeldAsync(app, document, month).ConfigureAwait(true));

            // An intent of this document among them does hold it, so the check above proves something.
            await StoreIntentAsync(own, DateTime.UtcNow).ConfigureAwait(true);
            Assert.True(await HeldAsync(app, document, month).ConfigureAwait(true));
        }
        finally
        {
            await EndIntentsAsync([.. foreign, own]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The job of the project failed for good: it is the last failure of the document it names, with the month, and not of another
    /// document. Started again, it is no failure any more.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Failed_job_of_the_project_is_the_last_failure_of_the_document_it_names()
    {
        var s = await ArrangeLockedMonthAsync(approved: false).ConfigureAwait(true);
        var other = (await new TestDocumentBuilder(sql.ConnectionString).BuildAsync().ConfigureAwait(true)).DocumentId;
        using var app = QueueHost(database: true);
        try
        {
            await EnqueueMonthsAsync(app, s, s.Doc.DocumentId).ConfigureAwait(true);
            await SetMonthsJobStateAsync(s, s.Doc.DocumentId, "Failed").ConfigureAwait(true);
            var job = Assert.Single(await MonthsJobsAsync(s, live: false).ConfigureAwait(true));

            Assert.Null(await LastFailureAsync(app, other).ConfigureAwait(true));
            var failure = await LastFailureAsync(app, s.Doc.DocumentId).ConfigureAwait(true);
            Assert.Equal((job.JobId, (int?)s.Doc.PeriodKey.Value), (failure?.JobId, failure?.PeriodKey));

            await SetMonthsJobStateAsync(s, s.Doc.DocumentId, "Queued").ConfigureAwait(true);
            Assert.Null(await LastFailureAsync(app, s.Doc.DocumentId).ConfigureAwait(true));
        }
        finally
        {
            await EndMonthsJobsAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>A migration that only removes a row with a result, in an open project window.</summary>
    private async Task<Scenario> ArrangeRemovedRowAsync()
    {
        var s = await ArrangeAsync(Target.DropsRow2).ConfigureAwait(false);
        await ProjectWindowAsync(s, open: true).ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await ResultRunAsync(
            db, s, await ResultVersionAsync(db).ConfigureAwait(false), DateTime.UtcNow.AddHours(-1), s.Doc.TableInstanceId, $"R2_{s.Tag}")
            .ConfigureAwait(false);
        return s;
    }

    private static async Task MigrateAsync(HttpClient client, Scenario s, EcrApiFactory app)
    {
        using var response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");
    }

    private static RecalcIntent IntentOf(string kind, int projectId, long documentId, int periodKey)
        => kind switch
        {
            RecalcIntents.MigrationRecalc => RecalcIntents.ForMigration(projectId, 1, DateTime.UtcNow),
            _ => RecalcIntents.ForDocumentPeriods(projectId, [new CalculationTarget(documentId, new PeriodKey(periodKey))])!,
        };

    /// <summary>A stored intent that waits: due only far in the future, so no dispatcher of a test host takes it.</summary>
    private async Task StoreIntentAsync(RecalcIntent intent, DateTime createdAt)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, LastError)
            VALUES ({intent.Kind}, {intent.DedupKey}, {intent.PayloadJson}, {createdAt}, '2099-01-01', 1, N'injected: the queue is unavailable')
            """).ConfigureAwait(false);
    }

    private async Task EndIntentsAsync(params RecalcIntent[] intents)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        foreach (var intent in intents)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE itg.RecalcOutbox SET DispatchedAt = SYSUTCDATETIME()
                 WHERE Kind = {intent.Kind} AND DedupKey = {intent.DedupKey} AND DispatchedAt IS NULL
                """).ConfigureAwait(false);
        }
    }

    private static async Task<bool> HeldAsync(EcrApiFactory app, long documentId, int periodKey)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISourceCascadePendingGate>()
            .IsPendingAsync(documentId, periodKey, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<RecalculationFailureFact?> LastFailureAsync(EcrApiFactory app, long documentId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var failures = await scope.ServiceProvider.GetRequiredService<IDocumentCalcStatusStore>()
            .LastFailuresAsync(documentId, DateTime.UtcNow.AddHours(-1), CancellationToken.None).ConfigureAwait(false);
        return failures.Count > 0 ? failures[0] : null;
    }
}
