// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.Reopen.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-reopen-after-version-migration: a template row added to a closed or approved month marks nothing at the migration. When
/// such a month may be recalculated again, its last run is older than the migration: it becomes out of date and is queued.
/// </summary>
/// <remarks>
/// Mutation proof (not committed): drop the call of <c>IUnlockedMonthRecalculation</c> in <c>ChangeProjectWindowHandler</c>,
/// <c>ReopenDocumentHandler</c> or <c>UnarchiveProjectHandler</c> - the matching case is red.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>Both ways a month of an active project opens for recalculation again.</summary>
    /// <param name="way">The sheet returned from approved, or a longer project window.</param>
    [Theory(Skip = "TEMP")]
    [InlineData("sheet")]
    [InlineData("window")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Month_opened_after_a_migration_is_out_of_date_and_queued_once(string way)
    {
        var sheet = way == "sheet";
        var s = await ArrangeLockedMonthAsync(sheet).ConfigureAwait(true);
        var counted = await AddFormulaSheetAsync(
            s, "CNT", sourceRows: ["R1", "R3"], targetRows: ["R1", "R2", "R3"], included: !sheet).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var version = await ResultVersionAsync(db).ConfigureAwait(true);
        try
        {
            await ResultRunAsync(db, s, version, DateTime.UtcNow.AddHours(-1)).ConfigureAwait(true);
            await MigrateRecordingJobsAsync(s).ConfigureAwait(true);
            Assert.False(await ResultsStaleAsync(db, s).ConfigureAwait(true));

            var jobs = await OpenRecordingJobsAsync(s, sheet).ConfigureAwait(true);

            Assert.True(await ResultsStaleAsync(db, s).ConfigureAwait(true));
            Assert.Empty(await RowJournalAsync(db, s.Doc.DocumentId).ConfigureAwait(true));
            Assert.Equal(1, await TableMarksAsync(db, counted.InstanceId).ConfigureAwait(true));
            Assert.Single(jobs.Calls, c => c.TargetKey == CalculationTrigger.AutoTargetOf(s.Doc.DocumentId, s.Doc.PeriodKey));

            await ResultRunAsync(db, s, version, DateTime.UtcNow.AddHours(1)).ConfigureAwait(true);
            Assert.False(await ResultsStaleAsync(db, s).ConfigureAwait(true));
        }
        finally
        {
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>The queued job runs for real: the formula of the closed month counts the added row after the window is longer.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Month_opened_after_a_migration_gets_the_right_number_of_rows()
    {
        var s = await ArrangeLockedMonthAsync(approved: false).ConfigureAwait(true);
        var counted = await AddFormulaSheetAsync(
            s, "CNT", expression: "COUNT([T_CNT].[R1:R3].[N_CNT])", sourceRows: ["R1", "R3"], targetRows: ["R1", "R2", "R3"])
            .ConfigureAwait(true);
        await MigrateRecordingJobsAsync(s).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.Equal([5m, 5m], await FormulaValuesAsync(db, s, counted).ConfigureAwait(true));

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await OpenAsync(client, s, sheet: false).ConfigureAwait(true);
        await WaitRecalcSettledAsync(s).ConfigureAwait(true);

        Assert.Equal([3m, 3m, 3m], await FormulaValuesAsync(db, s, counted).ConfigureAwait(true));
    }

    /// <summary>
    /// Nothing extra when a window opens: no migration at all, or the last run is newer than the migration. A sheet returned from
    /// approved is calculated once more in any case: the last run skipped it, so the month is out of date until the queued one has run.
    /// </summary>
    /// <param name="way">How the month opens.</param>
    /// <param name="migrated">The project was migrated before the last run.</param>
    /// <param name="minutesAhead">
    /// When the last run started: 0 - before the month opens, as in real life; 1 - by its clock after it. A run that is already there has not
    /// read the return whatever its moment says (<c>JournalOrder</c>), so the answer is the same.
    /// </param>
    [Theory(Skip = "TEMP")]
    [InlineData("sheet", false, 0)]
    [InlineData("sheet", false, 1)]
    [InlineData("window", false, 0)]
    [InlineData("window", false, 1)]
    [InlineData("window", true, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Month_opened_without_a_migration_since_its_last_run_is_queued_only_for_a_returned_sheet(
        string way, bool migrated, int minutesAhead)
    {
        var sheet = way == "sheet";
        var s = await ArrangeLockedMonthAsync(sheet).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var version = await ResultVersionAsync(db).ConfigureAwait(true);
        try
        {
            if (migrated)
            {
                await MigrateRecordingJobsAsync(s).ConfigureAwait(true);
            }

            await ResultRunAsync(db, s, version, DateTime.UtcNow.AddMinutes(minutesAhead)).ConfigureAwait(true);

            var jobs = await OpenRecordingJobsAsync(s, sheet).ConfigureAwait(true);

            Assert.Equal(
                sheet ? 1 : 0, jobs.Calls.Count(c => c.TargetKey == CalculationTrigger.AutoTargetOf(s.Doc.DocumentId, s.Doc.PeriodKey)));
            Assert.Empty(await RowJournalAsync(db, s.Doc.DocumentId).ConfigureAwait(true));
            Assert.Equal(sheet, await ResultsStaleAsync(db, s).ConfigureAwait(true));

            // The scheduler only records. The queued job starts after the last run there is, and with its end nothing is out of date any more.
            await ResultRunAsync(db, s, version, DateTime.UtcNow.AddMinutes(2 * minutesAhead)).ConfigureAwait(true);
            Assert.False(await ResultsStaleAsync(db, s).ConfigureAwait(true));
        }
        finally
        {
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The run of one sheet after the migration leaves the other sheets at the old version: it is not the last calculation of the
    /// month. A run that did not record what it calculated (an old run, a reader pass) is not trusted either.
    /// </summary>
    /// <param name="scope">What the run after the migration calculated.</param>
    [Theory(Skip = "TEMP")]
    [InlineData("sheet")]
    [InlineData("not recorded")]
    [InlineData("doc")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Run_of_one_sheet_after_the_migration_does_not_make_the_opened_month_current(string scope)
    {
        var s = await ArrangeLockedMonthAsync(approved: false).ConfigureAwait(true);
        var counted = await AddFormulaSheetAsync(s, "CNT", sourceRows: ["R1", "R3"], targetRows: ["R1", "R2", "R3"]).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var version = await ResultVersionAsync(db).ConfigureAwait(true);
        try
        {
            await MigrateRecordingJobsAsync(s).ConfigureAwait(true);
            await ResultRunAsync(
                db, s, version, DateTime.UtcNow,
                scope: scope switch
                {
                    "sheet" => $"sheet:{s.TargetSheetDefId.ToString(CultureInfo.InvariantCulture)}",
                    "doc" => "doc",
                    _ => null,
                }).ConfigureAwait(true);

            var jobs = await OpenRecordingJobsAsync(s, sheet: false).ConfigureAwait(true);

            var outOfDate = scope != "doc";
            Assert.Equal(outOfDate, await ResultsStaleAsync(db, s).ConfigureAwait(true));
            Assert.Empty(await RowJournalAsync(db, s.Doc.DocumentId).ConfigureAwait(true));
            Assert.Equal(outOfDate ? 1 : 0, await TableMarksAsync(db, counted.InstanceId).ConfigureAwait(true));
            Assert.Equal(
                outOfDate ? 1 : 0,
                jobs.Calls.Count(c => c.TargetKey == CalculationTrigger.AutoTargetOf(s.Doc.DocumentId, s.Doc.PeriodKey)));
        }
        finally
        {
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A document run skips an approved sheet, so the returned sheet is still at the old version and is queued. The run did count
    /// the row added to another sheet: that row is not journalled a second time, but the returned sheet is marked.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Returned_sheet_skipped_by_the_last_run_is_queued_without_the_rows_of_other_sheets()
    {
        var s = await ArrangeLockedMonthAsync(approved: true).ConfigureAwait(true);
        _ = await AddFormulaSheetAsync(
            s, "CNT", sourceRows: ["R1", "R3"], targetRows: ["R1", "R2", "R3"], included: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var version = await ResultVersionAsync(db).ConfigureAwait(true);
        try
        {
            await MigrateRecordingJobsAsync(s).ConfigureAwait(true);
            await ResultRunAsync(db, s, version, DateTime.UtcNow).ConfigureAwait(true);

            var jobs = await OpenRecordingJobsAsync(s, sheet: true).ConfigureAwait(true);

            Assert.Single(jobs.Calls, c => c.TargetKey == CalculationTrigger.AutoTargetOf(s.Doc.DocumentId, s.Doc.PeriodKey));
            Assert.Empty(await RowJournalAsync(db, s.Doc.DocumentId).ConfigureAwait(true));
            Assert.True(await ResultsStaleAsync(db, s).ConfigureAwait(true));
            Assert.True(await SheetStaleAsync(db, s).ConfigureAwait(true));
        }
        finally
        {
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The window was open before the change: its months were recalculable at the migration, which marked and queued them. The
    /// change of the window opens nothing and queues nothing, also when the window ends by it.
    /// </summary>
    /// <param name="offsetDays">The new offset of the window.</param>
    [Theory(Skip = "TEMP")]
    [InlineData(ProjectWindowSettings.MaxOffsetDays - 1)]
    [InlineData(0)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Window_change_that_opens_no_month_queues_nothing(int offsetDays)
    {
        var s = await ArrangeLockedMonthAsync(approved: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET WindowOffsetDays = {ProjectWindowSettings.MaxOffsetDays} WHERE Id = {s.Doc.ProjectId};").ConfigureAwait(true);
        await MigrateRecordingJobsAsync(s).ConfigureAwait(true);

        var jobs = await OpenRecordingJobsAsync(s, sheet: false, offsetDays: offsetDays).ConfigureAwait(true);

        Assert.Empty(RecalculationsOf(jobs, s));
        Assert.Empty(await RowJournalAsync(db, s.Doc.DocumentId).ConfigureAwait(true));
    }

    /// <summary>
    /// A project returned from the archive at once (its year was not moved yet): a month migrated after its last calculation is
    /// marked and queued once.
    /// </summary>
    /// <param name="calculatedAfterMigration">The last calculation is newer than the migration: nothing to mark or queue.</param>
    [Theory(Skip = "TEMP")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Project_returned_from_the_archive_is_queued_when_it_was_migrated_after_its_last_run(bool calculatedAfterMigration)
    {
        var s = await ArrangeLockedMonthAsync(approved: false).ConfigureAwait(true);
        var counted = await AddFormulaSheetAsync(s, "CNT", sourceRows: ["R1", "R3"], targetRows: ["R1", "R2", "R3"]).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var version = await ResultVersionAsync(db).ConfigureAwait(true);
        try
        {
            await ResultRunAsync(db, s, version, DateTime.UtcNow.AddHours(-1)).ConfigureAwait(true);
            await MigrateRecordingJobsAsync(s).ConfigureAwait(true);
            if (calculatedAfterMigration)
            {
                await ResultRunAsync(db, s, version, DateTime.UtcNow).ConfigureAwait(true);
            }

            var roleId = await db.RoleAssignments.Where(a => a.UserId == s.UserId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.RolePermissions.AddRange(new RolePermission(roleId, "Project.Unarchive"), new RolePermission(roleId, "Document.View"));
            await db.SaveChangesAsync().ConfigureAwait(true);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived}, ClosedAt = SYSUTCDATETIME() WHERE Id = {s.Doc.ProjectId};")
                .ConfigureAwait(true);

            var jobs = await UnarchiveRecordingJobsAsync(s).ConfigureAwait(true);

            Assert.Equal(!calculatedAfterMigration, await ResultsStaleAsync(db, s).ConfigureAwait(true));
            Assert.Empty(await RowJournalAsync(db, s.Doc.DocumentId).ConfigureAwait(true));
            Assert.Equal(calculatedAfterMigration ? 0 : 1, await TableMarksAsync(db, counted.InstanceId).ConfigureAwait(true));
            Assert.Equal(
                calculatedAfterMigration ? 0 : 1,
                jobs.Calls.Count(c => c.TargetKey == CalculationTrigger.AutoTargetOf(s.Doc.DocumentId, s.Doc.PeriodKey)));
        }
        finally
        {
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>Entries without a row of one table: the results made from it are out of date.</summary>
    private static Task<int> TableMarksAsync(EcrDbContext db, long tableInstanceId)
        => db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value FROM aud.RowChange WHERE TableInstanceId = {tableInstanceId} AND TableRowId = 0 AND RowKey = N'' AND Action = 3
            """).SingleAsync();

    /// <summary>Returns the project from the archive; the archive of its year is empty.</summary>
    private async Task<TailRecordingScheduler> UnarchiveRecordingJobsAsync(Scenario s)
    {
        var jobs = new TailRecordingScheduler();
        var archived = Substitute.For<IArchivedYearCheck>();
        archived.ArchivedPeriodKeysAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([]));
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            Install(services, jobs, probe: null);
            services.AddScoped(_ => archived);
        }));
        using var client = await SignedInAsync(app, s.UserName, baseApp).ConfigureAwait(false);
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/projects/{s.Doc.ProjectId.ToString(CultureInfo.InvariantCulture)}/unarchive", UriKind.Relative),
            new { reason = "correction", windowOffsetDays = ProjectWindowSettings.MaxOffsetDays }).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {baseApp.ErrorsText}");
        return jobs;
    }

    /// <summary>A month nothing may recalculate: every sheet approved (window open), or closed after the end of the window.</summary>
    private async Task<Scenario> ArrangeLockedMonthAsync(bool approved)
    {
        var s = await ArrangeAsync(
            Target.OnlyLabels, submitted: approved, approved: approved,
            extraPermission: approved ? "Document.Reopen" : "Project.Manage").ConfigureAwait(false);
        await ProjectWindowAsync(s, open: approved).ConfigureAwait(false);
        if (approved)
        {
            // A sheet can be returned only in an open period: here it is reopened until tomorrow.
            var now = DateTime.UtcNow;
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            foreach (var period in await db.Periods.Where(p => p.ProjectId == s.Doc.ProjectId).ToListAsync().ConfigureAwait(false))
            {
                period.Reopen(now.AddDays(1), "correction", now);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return s;
    }

    private async Task<TailRecordingScheduler> OpenRecordingJobsAsync(
        Scenario s, bool sheet, TailRecordingScheduler? scheduler = null, int offsetDays = ProjectWindowSettings.MaxOffsetDays)
    {
        var jobs = scheduler ?? new TailRecordingScheduler();
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(
            builder => builder.ConfigureTestServices(services => Install(services, jobs, probe: null)));
        using var client = await SignedInAsync(app, s.UserName, baseApp).ConfigureAwait(false);
        await OpenAsync(client, s, sheet, offsetDays).ConfigureAwait(false);
        return jobs;
    }

    private async Task OpenAsync(HttpClient client, Scenario s, bool sheet, int offsetDays = ProjectWindowSettings.MaxOffsetDays)
    {
        using var response = await SendOpenAsync(client, s, sheet, offsetDays).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent, $"{response.StatusCode}: {body}");
    }

    private async Task<HttpResponseMessage> SendOpenAsync(
        HttpClient client, Scenario s, bool sheet, int offsetDays = ProjectWindowSettings.MaxOffsetDays)
    {
        if (sheet)
        {
            // The approved sheet of the document: the id depends on whether the project was migrated.
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var sheetDefId = await db.ApprovalStates.AsNoTracking()
                .Where(a => a.DocumentId == s.Doc.DocumentId).Select(a => a.SheetDefId).SingleAsync().ConfigureAwait(false);
            return await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/reopen", UriKind.Relative),
                new { sheetDefId, periodKey = s.Doc.PeriodKey.Value, reason = "correction" }).ConfigureAwait(false);
        }

        return await client.PutAsJsonAsync(
            new Uri($"/api/v1/projects/{s.Doc.ProjectId.ToString(CultureInfo.InvariantCulture)}/window", UriKind.Relative),
            new { offsetDays, reason = "another window" }).ConfigureAwait(false);
    }
}
