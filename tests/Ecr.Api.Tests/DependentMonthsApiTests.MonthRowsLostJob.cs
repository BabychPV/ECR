// tests/Ecr.Api.Tests/DependentMonthsApiTests.MonthRowsLostJob.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class DependentMonthsApiTests
{
    /// <summary>
    /// G19: the months are rows and the table is kept in January. The job that calculates the row of October is lost: the page of October says that its
    /// numbers are out of date and may be calculated, October is not submitted with the old number, and one calculation makes it new.
    /// </summary>
    /// <param name="januaryApproved">All of January is approved; the row of October still follows (fx-month-rows-two-numbers).</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G19")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_month_of_a_row_whose_job_was_lost_is_out_of_date(bool januaryApproved)
    {
        var s = await ArrangeAsync(rows: 2).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [1, 10]).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.ColumnDef SET IsMonthColumn = 0, MonthNumber = NULL WHERE TableDefId = {s.Doc.TableDefId}").ConfigureAwait(true);
        }

        await AddCellFormulaAsync(s, row: 1, $"[{s.RowKeys[1]}].[{s.ColumnCodes[Fuel]}] * 2", readsRow: 1, Fuel).ConfigureAwait(true);
        await AllowAsync(s, "Calculation.Recalculate").ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 1, (Fuel, 5m))).ConfigureAwait(true);
        await CalculateYearAsync(app, client, s).ConfigureAwait(true);
        Assert.Equal([null, 10m], await FreeOfRowsAsync(client, s).ConfigureAwait(true));
        if (januaryApproved)
        {
            await SetStatusAsync(s, 1, DocumentStatus.Approved, at: DateTime.UtcNow).ConfigureAwait(true);
        }

        await LoseTheJobOfOctoberAsync(app, s, to: 7m).ConfigureAwait(true);
        var said = await StatusTextAsync(app, client, s).ConfigureAwait(true);
        var submitted = await ExpectAsync(app, HttpStatusCode.UnprocessableEntity, SubmitOctoberAsync(client, s)).ConfigureAwait(true);
        Assert.Contains(SubmitBlockChecks.StaleMonthsMessageKey, submitted, StringComparison.Ordinal);
        Assert.True(JsonDocument.Parse(said).RootElement.GetProperty("resultsStale").GetBoolean(), $"October shows 10 for 14 and looks current: {said}");

        await CalculateYearAsync(app, client, s).ConfigureAwait(true);
        Assert.Equal([null, 14m], await FreeOfRowsAsync(client, s).ConfigureAwait(true));
        Assert.False(await ResultsStaleAsync(app, client, s).ConfigureAwait(true));
        await ExpectAsync(app, HttpStatusCode.NoContent, SubmitOctoberAsync(client, s)).ConfigureAwait(true);
    }

    private static Task<HttpResponseMessage> SubmitOctoberAsync(HttpClient client, Scenario s)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/submit", UriKind.Relative),
            new { sheetDefId = s.Doc.SheetDefId, periodKey = View, acknowledgeWarnings = true });

    private static async Task CalculateYearAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        await SettledAsync(app, s).ConfigureAwait(false);
        using var answer = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/recalculate", UriKind.Relative), new { periodKey = View, full = true }).ConfigureAwait(false);
        Assert.True(answer.IsSuccessStatusCode, $"{answer.StatusCode}: {await answer.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
        await SettledAsync(app, s).ConfigureAwait(false);
    }

    private static Task<string> StatusTextAsync(EcrApiFactory app, HttpClient client, Scenario s)
        => ExpectAsync(app, HttpStatusCode.OK, client.GetAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/calc-status?periodKey={View}", UriKind.Relative)));

    private static async Task<bool> ResultsStaleAsync(EcrApiFactory app, HttpClient client, Scenario s)
        => JsonDocument.Parse(await StatusTextAsync(app, client, s).ConfigureAwait(false)).RootElement.GetProperty("resultsStale").GetBoolean();

    /// <summary>The input of October is saved in January, where the table is kept, and the job of its formula ends without a result.</summary>
    private static async Task LoseTheJobOfOctoberAsync(EcrApiFactory app, Scenario s, decimal to)
    {
        await using var db = s.Builder.CreateContext();
        var (key, column) = (s.RowKeys[1], s.ColumnIds[Fuel]);
        var kept = await (
                from instance in db.TableInstances.AsNoTracking()
                where instance.DocumentId == s.Doc.DocumentId && instance.TableDefId == s.Doc.TableDefId && instance.PeriodKeyValue == Anchor
                join row in db.TableRows.AsNoTracking() on new { Period = instance.PeriodKeyValue, Instance = instance.Id }
                    equals new { Period = row.PeriodKeyValue, Instance = row.TableInstanceId }
                where row.RowKeyValue == key
                select new { row.Id, InstanceId = instance.Id })
            .SingleAsync().ConfigureAwait(false);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = {to} WHERE PeriodKey = {Anchor} AND TableRowId = {kept.Id} AND ColumnDefId = {column}").ConfigureAwait(false));

        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FailedFormulaJobMarks>()
            .OnNotDoneAsync(
                "lost",
                JsonSerializer.Serialize(new FormulaRecalculationRequest(kept.InstanceId, Anchor, [new DirtyCell(kept.Id, column)])),
                CancellationToken.None)
            .ConfigureAwait(false);
        Assert.True(await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM aud.RowChange
             WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {Anchor} AND Origin = {CellChangeOrigins.FormulasNotWorkedOut}
            """).SingleAsync().ConfigureAwait(false) > 0, "precondition: the lost job has left its mark");
    }
}
