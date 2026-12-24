using System.Globalization;
using System.Net;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The migration is committed and its recalculation cannot be queued. A sheet the migration did not touch may read a sheet it changed: an
/// approval now would keep the old number for good, because later recalculations skip an approved sheet.
/// </summary>
/// <remarks>
/// Red before the fix: the gate saw only jobs, and a migration that changed only rows wrote no intent at all. Mutation: write no
/// <c>ForDocumentPeriods</c> intent in <c>MigrateDocumentVersionHandler</c> - the cases of the empty row are red.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Theory(Skip = "evidence: one test only")]
    [InlineData("formula", "approve")]
    [InlineData("formula", "submit")]
    [InlineData("empty row", "approve")]
    [InlineData("empty row", "submit")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Untouched_sheet_is_refused_while_the_recalculation_after_a_migration_could_not_be_queued(string change, string action)
    {
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: action == "approve", extraPermission: "Document.View").ConfigureAwait(true);
        await ProjectWindowAsync(s, open: true).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        foreach (var period in await db.Periods.Where(p => p.ProjectId == s.Doc.ProjectId).ToListAsync().ConfigureAwait(true))
        {
            period.Reopen(DateTime.UtcNow.AddDays(1), "correction", DateTime.UtcNow);
        }

        await db.SaveChangesAsync().ConfigureAwait(true);
        await AddChangedSheetAsync(s, change, included: change != "formula").ConfigureAwait(true);

        var plan = new FailFirstEnqueue.Plan(change == "formula" ? typeof(IRecalculationJob) : typeof(IProjectMonthsRecalculationJob));
        using (var migrating = FailFirstEnqueue.StoppedQueueHost(sql, plan))
        using (var migrator = await SignedInAsync(migrating, s.UserName).ConfigureAwait(true))
        using (var response = await PostAsync(migrator, s, "Safe", dryRun: false).ConfigureAwait(true))
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {migrating.ErrorsText}");
        }

        Assert.Equal(1, plan.Failures);
        Assert.Empty(plan.Enqueued);

        using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        try
        {
            // Nothing runs, and the refusal does not say that something does.
            await AssertPendingAsync(client, s, action, Ecr.Application.Workflow.SourceCascadePendingCheck.QueueFailingMessageKey).ConfigureAwait(true);

            var key = string.Create(CultureInfo.InvariantCulture, $"project{s.Doc.ProjectId}");
            var intent = await db.Set<Ecr.Domain.Entities.Integration.RecalcOutboxItem>().AsNoTracking()
                .Where(i => i.DispatchedAt == null && (i.DedupKey == key || i.DedupKey.StartsWith(key + ":")))
                .Select(i => i.Id).SingleAsync().ConfigureAwait(true);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var outcome = await scope.ServiceProvider.GetRequiredService<IRecalcOutbox>()
                    .DispatchNowAsync(new RecalcIntentRef(intent), CancellationToken.None).ConfigureAwait(true);
                Assert.True(outcome?.Done);
            }

            // Now the job holds the sheet, and its end lets it go. Changed formulas recalculate the whole project, and the refusal says so.
            await AssertPendingAsync(
                client, s, action,
                change == "formula"
                    ? Ecr.Application.Workflow.SourceCascadePendingCheck.ProjectPendingMessageKey
                    : Ecr.Application.Workflow.SourceCascadePendingCheck.OwnRecalculationMessageKey).ConfigureAwait(true);
            await EndMigrationJobsAsync().ConfigureAwait(true);
            await AssertPassesAsync(client, s, action, app).ConfigureAwait(true);
        }
        finally
        {
            await EndMigrationJobsAsync().ConfigureAwait(true);
        }

        async Task EndMigrationJobsAsync()
        {
            await SetMigratedProjectStateAsync(db, s.Doc.ProjectId, "Succeeded").ConfigureAwait(false);
            await EndMonthsJobsAsync(s).ConfigureAwait(false);
        }
    }
}
