// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.YearNumberLostJob.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The number of the year is January + October and is kept in January. The job that works it out after an edit of October is lost: October shows and
/// submits the total of before the edit.
/// </summary>
public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>October is refused with the old total, and after one recalculation it goes through with the new one.</summary>
    /// <param name="januaryApproved">
    /// January is approved. The total follows the open months all the same (owner, 22.12), so a recalculation makes it new.
    /// </param>
    /// <remarks>
    /// Mutations: in <c>OldNumbersRead.Add</c> the total of an approved first month is left out again - the approved case is submitted (204).
    /// </remarks>
    [Theory(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-year-layout")]
    [InlineData(false)]
    [InlineData(true)]
    public Task October_is_not_submitted_with_a_total_of_the_year_whose_job_was_lost(bool januaryApproved)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await TypeAsync(app, client, page, ("M1", "5"), ("M10", "5")).ConfigureAwait(true);
                await AfterTheMoveAsync(client, page).ConfigureAwait(true);
                await CalculateAllAsync(app, client, page).ConfigureAwait(true);
                Assert.Equal(10m, await SharedAsync(client, page).ConfigureAwait(true));
                if (januaryApproved)
                {
                    await ApproveNowAsync(s, 1).ConfigureAwait(true);
                }

                await LoseAnEditOfOctoberAsync(app, s, to: 7m).ConfigureAwait(true);
                await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(true);
                Assert.Equal(10m, await SharedAsync(client, page).ConfigureAwait(true));

                var (status, text) = await TriedToSubmitOctoberAsync(client, s).ConfigureAwait(true);
                Assert.True(
                    status == HttpStatusCode.UnprocessableEntity && text.Contains(SubmitBlockChecks.StaleMonthsMessageKey, StringComparison.Ordinal),
                    $"October is submitted with the total 10, January + October is 12: {(int)status} {text} {await StateAsync(s).ConfigureAwait(true)}");
                Assert.Contains("2026-01", text, StringComparison.Ordinal);

                await CalculateAllAsync(app, client, page).ConfigureAwait(true);
                Assert.Equal(12m, await SharedAsync(client, page).ConfigureAwait(true));
                (status, text) = await TriedToSubmitOctoberAsync(client, s).ConfigureAwait(true);
                Assert.True(status == HttpStatusCode.NoContent, $"{(int)status}: {text} {await StateAsync(s).ConfigureAwait(true)}");
            },
            beforeStart: async s =>
            {
                await AddTotalAsync(s, SharedNumber).ConfigureAwait(false);
                await MayCalculateAsync(s).ConfigureAwait(false);
            });

    /// <summary>The value of October is saved, and the job of its formulas ends without a result.</summary>
    private static async Task LoseAnEditOfOctoberAsync(EcrApiFactory app, Scenario s, decimal to)
    {
        var row = (await RowAsync(s, Oct, s.RowKey).ConfigureAwait(false)).Id;
        var column = s.ColumnIds["M10"];
        await using var db = s.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = {to} WHERE PeriodKey = {Oct} AND TableRowId = {row} AND ColumnDefId = {column}").ConfigureAwait(false));

        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FailedFormulaJobMarks>()
            .OnNotDoneAsync(
                "lost",
                JsonSerializer.Serialize(new FormulaRecalculationRequest(InstanceOf(s, Oct), Oct, [new DirtyCell(row, column)])),
                CancellationToken.None)
            .ConfigureAwait(false);
        var marks = (await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM aud.RowChange
             WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {Jan} AND Origin = {CellChangeOrigins.FormulasNotWorkedOut}
            """).ToListAsync().ConfigureAwait(false)).Single();
        Assert.True(marks > 0, "precondition: January, which keeps the total, has the mark of the lost job");
    }

    private static async Task<(HttpStatusCode Status, string Text)> TriedToSubmitOctoberAsync(HttpClient client, Scenario s)
    {
        var (status, text) = (default(HttpStatusCode), string.Empty);
        await UntilAsync(async () =>
        {
            using var answer = await WorkflowStepAsync(
                client, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = Oct, acknowledgeWarnings = true }).ConfigureAwait(false);
            (status, text) = (answer.StatusCode, await answer.Content.ReadAsStringAsync().ConfigureAwait(false));
            return !text.Contains("ownRecalculationPending", StringComparison.Ordinal);
        }).ConfigureAwait(false);
        return (status, text);
    }
}
