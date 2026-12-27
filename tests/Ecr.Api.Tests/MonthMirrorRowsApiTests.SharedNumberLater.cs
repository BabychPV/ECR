// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.SharedNumberLater.cs
using System.Net;
using Ecr.Application.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public abstract partial class MonthMirrorTestsBase
{
    private protected const string Kept = "fx-shared-number-of-approved-months";
}

/// <summary>fx-shared-number-of-approved-months: what a kept number does later - to the months approved with it, to the jobs and to the night.</summary>
public sealed partial class MonthMirrorSharedNumberWaysTests
{
    /// <summary>
    /// January is approved with 10, the registry changes, and February is approved with the kept 10. January goes back to work: February's
    /// approval is later than the change, but it was given to the 10.
    /// </summary>
    /// <param name="ofMonths">The number is (January + October) * factor; otherwise a shared value * factor.</param>
    /// <param name="calculated">Somebody calculates before February is approved, so the number has its mark; otherwise nothing says yet that it is old.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Kept)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public Task A_kept_number_stays_for_a_month_that_was_approved_with_it(bool ofMonths, bool calculated)
        => OnSharedNumberAsync(
            OnlyJanuary, total: ofMonths, expected: 10, registry: true,
            async (s, app, client, page) =>
            {
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                if (calculated)
                {
                    await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                }

                await ApproveNowAsync(s, 2).ConfigureAwait(false);
                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 1)).ConfigureAwait(false);
            },
            factor: ofMonths);

    /// <summary>
    /// The registry changes and nobody calculates; then the months are approved with the 10 that is out of date (an approver may confirm that).
    /// October's edit after it brings the changed registry into the approved months as little as one from after the approval.
    /// </summary>
    /// <remarks>
    /// January was submitted before the change: a submission calculates the sheet, so the number is of that moment. Without a submission and
    /// without a calculation of January nobody knows of which moment it is.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Kept)]
    [InlineData(new[] { 1, 2, 3 })]
    [InlineData(new[] { 2 })]
    public Task A_factor_that_changed_before_the_approval_is_not_the_approved_one(int[] approved)
        => OnSharedNumberAsync(
            [], total: true, expected: 10, registry: true,
            async (s, app, client, page) =>
            {
                var submitted = DateTime.UtcNow;
                await Task.Delay(20).ConfigureAwait(false);
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                Assert.Equal(10m, await SharedAsync(client, page).ConfigureAwait(false));
                foreach (var month in approved)
                {
                    await ApproveNowAsync(s, month, submitted).ConfigureAwait(false);
                }

                await TypeAsync(app, client, page, ("M10", "7")).ConfigureAwait(false);
            },
            factor: true, marks: true);

    /// <summary>
    /// The factor becomes 2 by a registry, and the 10 stays with its mark. Then October becomes 0: (5 + 0) * 2 is 10 again, so there is nothing to
    /// say any more.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Kept)]
    public Task A_number_that_would_be_the_same_today_has_no_mark()
        => OnSharedNumberAsync(
            OnlyJanuary, total: true, expected: 10, registry: true,
            async (s, app, client, page) =>
            {
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                Assert.Single(await EntriesAsync(client, s, SharedNumber).ConfigureAwait(false));
                await TypeAsync(app, client, page, ("M10", "0")).ConfigureAwait(false);
            },
            factor: true, marks: false);

    /// <summary>
    /// After the approval the factor becomes 2, and October 0: (5 + 0) * 2 is 10 by chance, and everything is calculated. The factor is still not
    /// the approved one, so October's next edit does not bring it into the approved months.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Kept)]
    public Task A_number_that_agreed_by_chance_does_not_approve_the_new_factor()
        => OnSharedNumberAsync(
            OnlyJanuary, total: true, expected: 10, registry: true,
            async (s, app, client, page) =>
            {
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await TypeAsync(app, client, page, ("M10", "0")).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                await TypeAsync(app, client, page, ("M10", "7")).ConfigureAwait(false);
            },
            factor: true, marks: true);

    /// <summary>
    /// The factor is typed, 2 instead of 1, and the job of its formulas is lost: it failed for good or was cancelled, and the number is still 10.
    /// February is approved with it. October's edit must not bring the 2 into the approved month.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Kept)]
    public Task A_factor_whose_calculation_was_lost_is_not_the_approved_one()
        => OnSharedNumberAsync(
            [], total: true, expected: 10, registry: false,
            async (s, app, client, page) =>
            {
                // What is left of such an edit: the value, its record, and the entry "formulas not calculated" under the first month.
                var row = (await RowAsync(s, Jan, s.RowKey).ConfigureAwait(false)).Id;
                await using (var db = s.Builder.CreateContext())
                {
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE doc.CellValue SET ValueNumeric = 2 WHERE PeriodKey = {Jan} AND TableRowId = {row} AND ColumnDefId = {s.ColumnIds["PLAIN"]};
                        INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                        VALUES (SYSUTCDATETIME(), {Jan}, {s.Doc.DocumentId}, {row}, {s.RowKey}, {s.ColumnIds["PLAIN"]}, N'1', N'2', 1, {CellChangeOrigins.UserEdit});
                        INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
                        VALUES (SYSUTCDATETIME(), {s.Doc.DocumentId}, {Jan}, {page.TableInstanceId}, {s.Doc.TableDefId}, 0, N'', 3, 0, {CellChangeOrigins.FormulasNotWorkedOut});
                        """).ConfigureAwait(false);
                }

                await Task.Delay(20).ConfigureAwait(false);
                await ApproveNowAsync(s, 2).ConfigureAwait(false);
                await TypeAsync(app, client, page, ("M10", "7")).ConfigureAwait(false);
            },
            factor: true, marks: true);

    /// <summary>
    /// A kept number is no failure: no job and no calculation of a month ends as failed. The next calculation finds it as it was and writes
    /// nothing into the journal, so the night has no reason to calculate the document again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Kept)]
    public Task A_kept_number_fails_no_job_and_wakes_no_night()
        => OnSharedNumberAsync(
            [1, 2, 3], total: false, expected: 10, registry: true,
            async (s, app, client, page) =>
            {
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                Assert.Single(await EntriesAsync(client, s, SharedNumber).ConfigureAwait(false));

                await Task.Delay(20).ConfigureAwait(false);     // the journal has whole milliseconds
                var since = DateTime.UtcNow;
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);

                await using var db = s.Builder.CreateContext();
                var id = s.Doc.DocumentId;
                var jobs = await db.Database.SqlQuery<string>($"""
                    SELECT CONCAT(JobCode, ' ', State, ' ', Error) AS [Value] FROM itg.JobProgress
                     WHERE (DocumentId = {id} OR TargetKey LIKE CONCAT('%doc', {id}, '-%')) AND (State = 'Failed' OR Error IS NOT NULL)
                    """).ToListAsync().ConfigureAwait(false);
                Assert.True(jobs.Count == 0, $"{string.Join("\n", jobs)}\n{await StateAsync(s).ConfigureAwait(false)}");
                Assert.DoesNotContain("Failed", await db.CalculationRuns.Where(r => r.DocumentId == id).Select(r => r.Status).ToListAsync().ConfigureAwait(false));

                Assert.Empty(await db.Database.SqlQuery<string>($"""
                    SELECT CONCAT(PeriodKey, ' ', ColumnDefId, ' ', Origin, ' ', OldValue, ' -> ', NewValue) AS [Value]
                      FROM aud.CellChange WHERE DocumentId = {id} AND ChangedAt >= {since}
                    """).ToListAsync().ConfigureAwait(false));
                var reason = Assert.Single(await NightlyPassChanges.FirstChangesAsync(
                    db, [new NightlyInputProbe(s.Doc.ProjectId, id, since, [s.Doc.TemplateVersionId], [])], CancellationToken.None).ConfigureAwait(false));

                // A publication may come from another test of the same database.
                Assert.True(reason is null or NightlyReason.Publication, $"The night would calculate the document again: {reason}.");
            });

    /// <summary>
    /// January to March keep the number 10, though it would be 24 today: no job may write it. October is submitted, returned and submitted again, and
    /// no submission asks for a job that has nothing to do: it would hold the next submission until it is over.
    /// </summary>
    /// <remarks>
    /// The sum of the months times a factor of a registry, so October is one of its inputs and the submission does look at the number. An old number
    /// that no approved month keeps does get its job:
    /// <see cref="MonthMirrorYearNumberTests.The_submission_of_october_asks_for_the_number_of_the_year_only_when_it_is_old"/>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Kept)]
    public Task A_submission_of_october_asks_for_no_job_for_a_number_the_approved_months_keep()
        => OnSharedNumberAsync(
            [1, 2, 3], total: true, expected: 10, registry: true,
            async (s, app, client, page) =>
            {
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                var before = await AskedForFormulasAsync(s).ConfigureAwait(false);
                await TypeAsync(app, client, page, ("M10", "7")).ConfigureAwait(false);
                Assert.True(await AskedForFormulasAsync(s).ConfigureAwait(false) > before, "Set-up: the job of an edit is not counted.");
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                Assert.Equal(10m, await SharedAsync(client, page).ConfigureAwait(false));
                Assert.Single(await EntriesAsync(client, s, SharedNumber).ConfigureAwait(false));

                await SubmitWithoutAJobAsync("first").ConfigureAwait(false);
                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 10)).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await SubmitWithoutAJobAsync("second").ConfigureAwait(false);
                Assert.Equal(10m, await SharedAsync(client, page).ConfigureAwait(false));

                async Task SubmitWithoutAJobAsync(string which)
                {
                    // The marks of a changed registry are the work of a job of the registry: until it ends nobody can submit.
                    var (status, text, asked) = (default(HttpStatusCode), string.Empty, 0);
                    await UntilAsync(async () =>
                    {
                        asked = await AskedForFormulasAsync(s).ConfigureAwait(false);
                        using var answer = await SubmitMonthAsync(client, s, Oct).ConfigureAwait(false);
                        (status, text) = (answer.StatusCode, await answer.Content.ReadAsStringAsync().ConfigureAwait(false));
                        return !text.Contains("ownRecalculationPending", StringComparison.Ordinal);
                    }).ConfigureAwait(false);
                    var jobs = await AskedForFormulasAsync(s).ConfigureAwait(false) - asked;
                    output.WriteLine($"KEPT-JOBS {which} submission of October: {(int)status}, jobs of formulas asked for: {jobs}");
                    Assert.True(
                        status == HttpStatusCode.NoContent,
                        $"The {which} submission of October: {(int)status} {text} {await StateAsync(s).ConfigureAwait(false)}");
                    Assert.True(
                        jobs == 0,
                        $"The {which} submission of October asked for {jobs} jobs of formulas; the number of the year stays 10, because January to March are "
                        + "approved, so such a job has nothing to write.");
                }
            },
            factor: true);

    /// <summary>All jobs of formulas ever asked for the document, the finished ones too: a job of the queue in memory is over before anybody looks.</summary>
    private static async Task<int> AskedForFormulasAsync(Scenario s)
    {
        var (id, type) = (s.Doc.DocumentId, typeof(Ecr.Application.Ports.IFormulaRecalculationJob).FullName);
        await using var db = s.Builder.CreateContext();
        return await db.JobProgresses.CountAsync(j => j.DocumentId == id && j.JobCode == type).ConfigureAwait(false);
    }
}
