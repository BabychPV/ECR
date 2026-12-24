// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.MonthsMark.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A result is calculated from today's rows and formulas, or it is marked as out of date. The recalculation after a migration is
/// queued work that may be lost or fail for good, so the mark is written in the transaction that opens or migrates the month,
/// whatever the migration changed.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// The month opens and its recalculation never runs: the month and the opened sheet are out of date until the next calculation.
    /// </summary>
    /// <param name="way">How the month opens.</param>
    /// <param name="change">What the migration changed in a sheet: a formula only, or an empty row removed.</param>
    [Theory(Skip = "evidence: one test only")]
    [InlineData("window", "formula")]
    [InlineData("window", "empty row")]
    [InlineData("activation", "formula")]
    [InlineData("activation", "empty row")]
    [InlineData("archive", "formula")]
    [InlineData("archive", "empty row")]
    [InlineData("sheet", "formula")]
    [InlineData("sheet", "empty row")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Opened_month_is_out_of_date_until_it_is_calculated(string way, string change)
    {
        var sheet = way == "sheet";
        var s = way == "activation"
            ? await ArrangeDraftAsync().ConfigureAwait(true)
            : await ArrangeLockedMonthAsync(sheet).ConfigureAwait(true);
        await AddChangedSheetAsync(s, change, included: !sheet).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var version = await ResultVersionAsync(db).ConfigureAwait(true);
        try
        {
            await ResultRunAsync(db, s, version, DateTime.UtcNow.AddHours(-1)).ConfigureAwait(true);
            await MigrateRecordingJobsAsync(s).ConfigureAwait(true);
            Assert.False(await ResultsStaleAsync(db, s).ConfigureAwait(true));

            // The scheduler only records: the recalculation never runs.
            switch (way)
            {
                case "activation":
                    await ActivateRecordingJobsAsync(s).ConfigureAwait(true);
                    break;
                case "archive":
                    await ArchiveProjectAsync(db, s).ConfigureAwait(true);
                    await UnarchiveRecordingJobsAsync(s).ConfigureAwait(true);
                    break;
                default:
                    await OpenRecordingJobsAsync(s, sheet).ConfigureAwait(true);
                    break;
            }

            Assert.True(await ResultsStaleAsync(db, s).ConfigureAwait(true));
            Assert.True(await SheetStaleAsync(db, s).ConfigureAwait(true));

            await ResultRunAsync(db, s, version, DateTime.UtcNow.AddHours(1)).ConfigureAwait(true);
            Assert.False(await ResultsStaleAsync(db, s).ConfigureAwait(true));
        }
        finally
        {
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The migration changes a month that is open: the month is marked in the transaction of the migration, not only queued after it.
    /// </summary>
    /// <param name="change">What the migration changed in a sheet.</param>
    [Theory(Skip = "evidence: one test only")]
    [InlineData("formula")]
    [InlineData("empty row")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Open_month_is_out_of_date_from_the_migration_until_it_is_calculated(string change)
    {
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        await ProjectWindowAsync(s, open: true).ConfigureAwait(true);
        await AddChangedSheetAsync(s, change, included: true).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var version = await ResultVersionAsync(db).ConfigureAwait(true);
        try
        {
            await ResultRunAsync(db, s, version, DateTime.UtcNow.AddHours(-1)).ConfigureAwait(true);

            var jobs = await MigrateRecordingJobsAsync(s).ConfigureAwait(true);

            Assert.Equal(
                [change == "formula" ? MigrationRecalculation.TargetOf(s.Doc.ProjectId) : AutoTarget(s)],
                jobs.Calls.Where(c => c.JobType == typeof(IRecalculationJob)).Select(c => c.TargetKey));
            Assert.True(await ResultsStaleAsync(db, s).ConfigureAwait(true));
            Assert.True(await SheetStaleAsync(db, s).ConfigureAwait(true));

            await ResultRunAsync(db, s, version, DateTime.UtcNow.AddHours(1)).ConfigureAwait(true);
            Assert.False(await ResultsStaleAsync(db, s).ConfigureAwait(true));
        }
        finally
        {
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>A migration that changes neither a formula nor a row queues nothing, so it marks nothing either.</summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Open_month_stays_up_to_date_after_a_migration_that_changes_only_labels()
    {
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        await ProjectWindowAsync(s, open: true).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            await ResultRunAsync(db, s, await ResultVersionAsync(db).ConfigureAwait(true), DateTime.UtcNow.AddHours(-1)).ConfigureAwait(true);

            var jobs = await MigrateRecordingJobsAsync(s).ConfigureAwait(true);

            Assert.DoesNotContain(jobs.Calls, c => c.JobType == typeof(IRecalculationJob));
            Assert.False(await ResultsStaleAsync(db, s).ConfigureAwait(true));
        }
        finally
        {
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The job of the project is failed for good: nothing holds the month any more, but it is out of date. Started again, the job
    /// queues the document, and the real recalculation removes the mark.
    /// </summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Failed_job_of_the_project_leaves_the_month_out_of_date_until_the_real_recalculation()
    {
        var s = await ArrangeLockedMonthAsync(approved: false).ConfigureAwait(true);
        await AddChangedSheetAsync(s, "empty row", included: true).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await ResultRunAsync(db, s, await ResultVersionAsync(db).ConfigureAwait(true), DateTime.UtcNow.AddHours(-1)).ConfigureAwait(true);
        await MigrateRecordingJobsAsync(s).ConfigureAwait(true);

        // After the migration: a host that saw the project in the middle of it refuses for a while (409).
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        try
        {
            await OpenAsync(client, s, sheet: false).ConfigureAwait(true);
            var job = Assert.Single(await MonthsJobsAsync(s, live: true).ConfigureAwait(true));
            await SetMonthsJobStateAsync(s, s.Doc.DocumentId, "Failed").ConfigureAwait(true);

            Assert.Equal(
                [CascadePendingReason.None], await PendingAsync(app, s.Doc.DocumentId, [s.Doc.PeriodKey.Value]).ConfigureAwait(true));
            Assert.True(await ResultsStaleAsync(db, s).ConfigureAwait(true));

            await RunMonthsJobAsync(app, job.Payload!).ConfigureAwait(true);
            var own = Assert.Single(await DocumentJobsAsync([s.Doc.DocumentId]).ConfigureAwait(true));
            Assert.True(await ResultsStaleAsync(db, s).ConfigureAwait(true));
            await using (var scope = app.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<IRecalculationJob>()
                    .ExecuteAsync(own.Payload!, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(true);
            }

            Assert.False(await ResultsStaleAsync(db, s).ConfigureAwait(true));
        }
        finally
        {
            await EndMonthsJobsAsync(s).ConfigureAwait(true);
            await EndDocumentJobsAsync([s.Doc.DocumentId]).ConfigureAwait(true);
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The recalculation of the whole project after a migration names no documents: until it has queued their jobs, submit and approve
    /// are refused for each of them, and for no document of another project.
    /// </summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Document_cannot_be_submitted_or_approved_while_the_recalculation_after_a_migration_waits()
    {
        var s = await ArrangeFormulaOnlyMigrationAsync().ConfigureAwait(true);
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await OpenAsync(client, s, sheet: true).ConfigureAwait(true);
        await SetRecalculationStateAsync(s, "Succeeded").ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var other = s.Doc.ProjectId * 10;
        try
        {
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var queue = scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>();
                foreach (var project in new[] { other, s.Doc.ProjectId })
                {
                    Assert.NotNull(await MigrationRecalculation.EnqueueAsync(
                        queue, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, DateTime.UtcNow, project, 1, CancellationToken.None)
                        .ConfigureAwait(true));
                }
            }

            foreach (var action in new[] { "submit", "approve" })
            {
                foreach (var state in new[] { "Queued", "Running" })
                {
                    await SetMigratedProjectStateAsync(db, s.Doc.ProjectId, state).ConfigureAwait(true);
                    await AssertPendingAsync(client, s, action, Ecr.Application.Workflow.SourceCascadePendingCheck.ProjectPendingMessageKey).ConfigureAwait(true);
                }

                await SetMigratedProjectStateAsync(db, s.Doc.ProjectId, "Succeeded").ConfigureAwait(true);
                await AssertPassesAsync(client, s, action, app).ConfigureAwait(true);
            }
        }
        finally
        {
            await SetMigratedProjectStateAsync(db, s.Doc.ProjectId, "Succeeded").ConfigureAwait(true);
            await SetMigratedProjectStateAsync(db, other, "Succeeded").ConfigureAwait(true);
        }
    }

    private static Task<int> SetMigratedProjectStateAsync(EcrDbContext db, int projectId, string state)
    {
        var target = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>(MigrationRecalculation.TargetOf(projectId));
        return db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE itg.JobProgress SET [State] = {state}, UpdatedAt = SYSUTCDATETIME(), HeartbeatAt = SYSUTCDATETIME() WHERE TargetKey = {target};");
    }

    /// <summary>A sheet both versions have; the target version changes only its formula, or has no longer its empty row R2.</summary>
    private async Task AddChangedSheetAsync(Scenario s, string change, bool included)
        => _ = change == "formula"
            ? await AddFormulaSheetAsync(s, "FRM", targetExpression: "2 * 22", included: included).ConfigureAwait(false)
            : await AddFormulaSheetAsync(
                s, "CNT", sourceRows: ["R1", "R2", "R3"], targetRows: ["R1", "R3"], emptyRow: "R2", included: included).ConfigureAwait(false);

    /// <summary>What the submit gate asks: the tables of the main sheet of the scenario only.</summary>
    private static async Task<bool> SheetStaleAsync(EcrDbContext db, Scenario s)
        => (await new MethodologyStore(db)
            .GetCalculationFreshnessAsync(s.Doc.DocumentId, s.Doc.PeriodKey.Value, [s.TargetTableDefId], CancellationToken.None)
            .ConfigureAwait(false)).IsStale;

    private static async Task ArchiveProjectAsync(EcrDbContext db, Scenario s)
    {
        var roleId = await db.RoleAssignments.Where(a => a.UserId == s.UserId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.AddRange(new RolePermission(roleId, "Project.Unarchive"), new RolePermission(roleId, "Document.View"));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived}, ClosedAt = SYSUTCDATETIME() WHERE Id = {s.Doc.ProjectId};")
            .ConfigureAwait(false);
    }
}
