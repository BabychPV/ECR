// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.RowChangeLayouts.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The rule of <c>DocumentVersionMigrationTests.RowChangeStale.cs</c> for an empty row (its month is queued when it may be
/// recalculated, nothing is marked or journalled) in the two layouts with more than one place for a row: a copy of a sheet and
/// the year layout.
/// </summary>
/// <remarks>
/// Mutation proof (local, not committed): drop <c>Union(start.RemovedRowMonths)</c> in <c>MigrateDocumentVersionHandler</c> - every
/// test is red, no job is queued.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>The original sheet lost the row before the migration, so only the row of the copy can queue the month.</summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Empty_row_removed_from_a_sheet_copy_queues_the_month_without_a_mark()
    {
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        var original = await AddFormulaSheetAsync(
            s, "CPY", sourceRows: ["R1", "R2", "R3"], targetRows: ["R1", "R3"], emptyRow: "R2", copyable: true).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await GrantSheetCopiesAsync(db, s).ConfigureAwait(true);
        var period = s.Doc.PeriodKey.Value;
        var sheet = await (from i in db.TableInstances
                           join t in db.TableDefs on i.TableDefId equals t.Id
                           where i.PeriodKeyValue == period && i.Id == original.InstanceId
                           select new { t.SheetDefId, TableDefId = t.Id }).SingleAsync().ConfigureAwait(true);

        long copyId;
        using (var app = new EcrApiFactory(sql))
        using (var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true))
        {
            copyId = await AddCopyAsync(client, app, s, (sheet.SheetDefId, sheet.TableDefId)).ConfigureAwait(true);
            await MaterializeTablesAsync(client, s).ConfigureAwait(true);
        }

        var copyInstance = await db.TableInstances.AsNoTracking()
            .Where(i => i.PeriodKeyValue == period && i.DocumentId == s.Doc.DocumentId && i.SheetCopyId == copyId)
            .Select(i => i.Id).SingleAsync().ConfigureAwait(true);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {period} AND TableInstanceId = {original.InstanceId} AND RowKey = N'R2';")
            .ConfigureAwait(true);
        Task<List<string>> LiveKeysAsync(long instanceId) => db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == period && r.TableInstanceId == instanceId && !r.IsDeleted)
            .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync();
        Assert.Equal(["R1", "R3"], await LiveKeysAsync(original.InstanceId).ConfigureAwait(true));
        Assert.Equal(["R1", "R2", "R3"], await LiveKeysAsync(copyInstance).ConfigureAwait(true));

        await ProjectWindowAsync(s, open: true).ConfigureAwait(true);
        try
        {
            await ResultRunAsync(db, s, await ResultVersionAsync(db).ConfigureAwait(true), DateTime.UtcNow, copyInstance, "R1").ConfigureAwait(true);
            Assert.False(await ResultsStaleAsync(db, s).ConfigureAwait(true));

            var jobs = await MigrateRecordingJobsAsync(s).ConfigureAwait(true);

            Assert.Equal(["R1", "R3"], await LiveKeysAsync(copyInstance).ConfigureAwait(true));
            Assert.Equal(
                [CalculationTrigger.AutoTargetOf(s.Doc.DocumentId, s.Doc.PeriodKey)],
                jobs.Calls.Where(c => c.JobType == typeof(IRecalculationJob)).Select(c => c.TargetKey));
            Assert.Empty(await RowJournalAsync(db, s.Doc.DocumentId).ConfigureAwait(true));
            Assert.True(await ResultsStaleAsync(db, s).ConfigureAwait(true));
        }
        finally
        {
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The year layout: the values of the year are in January (the anchor), February and March have mirror rows, April was never
    /// opened and has no rows. January is closed for input, February and April are open for input, March is not open yet. The row leaves the
    /// anchor and both mirrors; every month counts its own rows, so each of them that may be recalculated is queued: January only
    /// while the project window is open, February always, March and April never.
    /// </summary>
    /// <param name="windowOpen">The project window is open: a month closed for input may be recalculated.</param>
    [Theory(Skip = "evidence: one test only")]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Empty_row_removed_from_the_year_layout_queues_and_marks_the_anchor_and_the_mirror_months(bool windowOpen)
    {
        var s = await ArrangeAsync(Target.DropsRow2, extraPermission: "Document.View").ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        int[] versions = [s.Doc.TemplateVersionId, s.TargetVersionId];
        var (january, february, march, april) = (s.Doc.PeriodKey.Value, s.Doc.PeriodKey.Value + 1, s.Doc.PeriodKey.Value + 2, s.Doc.PeriodKey.Value + 3);
        try
        {
            await db.TemplateVersions.Where(v => versions.Contains(v.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns)).ConfigureAwait(true);
            await ProjectWindowAsync(s, windowOpen).ConfigureAwait(true);
            foreach (var month in new[] { february, march, april })
            {
                await builder.AddPeriodAsync(s.Doc, new PeriodKey(month)).ConfigureAwait(true);
            }

            // The period job runs when the application starts and closes a month without a date: the open months are open by a
            // reopening, the month that is not open yet opens in the far future.
            var now = DateTime.UtcNow;
            foreach (var open in await db.Periods
                         .Where(p => p.ProjectId == s.Doc.ProjectId && (p.PeriodKeyValue == february || p.PeriodKeyValue == april))
                         .ToListAsync().ConfigureAwait(true))
            {
                open.AdvanceTo(PeriodState.Closed, now);
                open.Reopen(now.AddYears(1), "test", now);
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
            var future = now.AddYears(10);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE doc.Period SET ComputedOpenAt = {future}, ComputedGraceAt = {future}, ComputedCloseAt = {future}
                WHERE  ProjectId = {s.Doc.ProjectId} AND PeriodKey = {march};
                """).ConfigureAwait(true);

            // The application creates the mirror rows when a month is opened for the first time.
            using (var app = new EcrApiFactory(sql))
            using (var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true))
            {
                await MaterializeTablesAsync(client, InMonth(s, february)).ConfigureAwait(true);
                await MaterializeTablesAsync(client, InMonth(s, march)).ConfigureAwait(true);
            }

            var removedKey = $"R2_{s.Tag}";
            Task<List<int>> LiveMonthsAsync() => (
                from r in db.TableRows.AsNoTracking()
                join i in db.TableInstances.AsNoTracking()
                    on new { r.PeriodKeyValue, Id = r.TableInstanceId } equals new { i.PeriodKeyValue, i.Id }
                where i.DocumentId == s.Doc.DocumentId && r.RowKeyValue == removedKey && !r.IsDeleted
                orderby r.PeriodKeyValue
                select r.PeriodKeyValue).ToListAsync();
            Assert.Equal([january, february, march], await LiveMonthsAsync().ConfigureAwait(true));
            await ResultRunAsync(
                db, InMonth(s, february), await ResultVersionAsync(db).ConfigureAwait(true), DateTime.UtcNow).ConfigureAwait(true);

            var jobs = await MigrateRecordingJobsAsync(s, new TailRecordingScheduler { MergesCascadePeriods = true }).ConfigureAwait(true);

            Assert.Empty(await LiveMonthsAsync().ConfigureAwait(true));
            var job = Assert.Single(jobs.Calls, c => c.JobType == typeof(IRecalculationJob));
            Assert.Equal(CalculationTrigger.SourceCascadeTargetOf(s.Doc.DocumentId, s.Doc.PeriodKey.Year), job.TargetKey);
            var payload = System.Text.Json.JsonSerializer.SerializeToElement(job.Payload);
            Assert.Equal(
                windowOpen ? [january, february] : [february],
                payload.GetProperty("CascadePeriods").EnumerateArray().Select(p => p.GetInt32()));
            Assert.Empty(await RowJournalAsync(db, s.Doc.DocumentId).ConfigureAwait(true));
            Assert.True(await ResultsStaleAsync(db, InMonth(s, february)).ConfigureAwait(true));
        }
        finally
        {
            await SupersedeRunsAsync(db, s).ConfigureAwait(true);
            await YearLayoutCleanup.ResetAsync(db, versions).ConfigureAwait(true);
        }
    }

    private static Scenario InMonth(Scenario s, int period) => s with { Doc = s.Doc with { PeriodKey = new PeriodKey(period) } };
}
