using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What people see: the held column with its month, the calculation after the reopening, the marks of the changed months.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>The list of issues names the column and the approved month, and only while the number is held.</summary>
    [Fact]
    public async Task A_held_result_is_named_with_its_column_and_the_approved_month()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        Assert.Empty(await HeldAsync(writer, w));

        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        var held = Assert.Single(await HeldAsync(writer, w));
        Assert.Equal(
            ("ZRES", "001000000000", 1),
            (Assert.Single(held.GetProperty("columns").EnumerateArray()).GetProperty("code").GetString(),
             held.GetProperty("errorCode").GetString(), held.GetProperty("affectedCount").GetInt32()));

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);
        Assert.Empty(await HeldAsync(writer, w));
    }

    /// <summary>The reopened month gets the number of today without a press of the button: it is worked out in the first month.</summary>
    [Theory]
    [InlineData(SharedColumn.BesideMonthColumns)]
    [InlineData(SharedColumn.InYearTable)]
    public async Task Reopening_calculates_the_result_of_the_year(SharedColumn place)
    {
        var w = await ArrangeAsync(place);
        using var app = Boot(keepRuns: true);
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        var before = await RunsOfFirstMonthAsync(w);
        await ReopenMarchAsync(app, approver, w);

        Assert.Equal(60m, await ShownAsync(writer, w, 3));
        Assert.Equal(1, await RunsOfFirstMonthAsync(w) - before);
    }

    /// <summary>
    /// Two people reopen the two months that hold the number, at the same moment, five times: the last number is right, and the first month
    /// is calculated at most once for each of them.
    /// </summary>
    [Fact]
    public async Task Two_months_reopened_at_once_give_the_number_of_today()
    {
        var w = await ArrangeAsync(SharedColumn.InYearTable);
        using var app = Boot(keepRuns: true);
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        using var second = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 1m);
        await RunYearAsync(app, w);

        for (var round = 1; round <= 5; round++)
        {
            for (var month = 3; month <= 4; month++)
            {
                await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(month), acknowledgeWarnings = true });
                await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(month), approved = true });
            }

            await PatchMayAsync(app, writer, w, 1m + round);
            await RunYearAsync(app, w);
            Assert.Equal(2m * round, await ShownAsync(writer, w, 3));
            var before = await RunsOfFirstMonthAsync(w);

            var reopened = await Task.WhenAll(ReopenAsync(approver, 3), ReopenAsync(second, 4));
            Assert.All(reopened, r => Assert.True(r.IsSuccessStatusCode, $"round {round}: {r.StatusCode}"));
            await DrainAsync(app, w);

            Assert.Equal(2m * (1 + round), await ShownAsync(writer, w, 3));
            Assert.InRange(await RunsOfFirstMonthAsync(w) - before, 1, 2);
        }

        Task<HttpResponseMessage> ReopenAsync(HttpClient client, int month)
            => client.PostAsJsonAsync(Uri(w, "reopen"), new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(month), reason = "correction" });
    }

    /// <summary>What reads the released number follows by itself, also in an open month that the reopening does not name.</summary>
    [Fact]
    public async Task Reopening_also_calculates_the_months_that_read_the_result()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns, withReader: true);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(21m, await ResultAsync(writer, w, 5, "Y_M05"));

        await ReopenMarchAsync(app, approver, w);

        Assert.Equal(
            (60m, 61m, 61m),
            (await ShownAsync(writer, w, 3), await ResultAsync(writer, w, 1, "Y_M01"), await ResultAsync(writer, w, 5, "Y_M05")));
    }

    /// <summary>
    /// The first month is closed, so nothing calculates the number after the reopening: the entry stays, but no longer says that March is
    /// approved.
    /// </summary>
    [Fact]
    public async Task A_reopened_month_is_no_longer_named_when_the_first_month_is_closed()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        await using (var db = w.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Periods
                .Where(p => p.ProjectId == w.Doc.ProjectId && p.PeriodKeyValue == Period(1))
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.State, PeriodState.Closed)));
        }

        await ReopenMarchAsync(app, approver, w);

        Assert.Equal(20m, await ShownAsync(writer, w, 3));
        Assert.Equal("000000000000", Assert.Single(await HeldAsync(writer, w)).GetProperty("errorCode").GetString());
    }

    /// <summary>
    /// The approved month is closed as well. The run of the year still counts its approval: the approvals it reads at the start must be those
    /// of closed months too.
    /// </summary>
    [Fact]
    public async Task A_closed_approved_month_keeps_the_number_in_a_run_of_the_year()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RunYearAsync(app, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await using (var db = w.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Periods
                .Where(p => p.ProjectId == w.Doc.ProjectId && p.PeriodKeyValue == Period(3))
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.State, PeriodState.Closed)));
        }

        await PatchMayAsync(app, writer, w, 30m);
        await RunYearAsync(app, w);

        Assert.Equal((20m, 20m, 90m), (await ShownAsync(writer, w, 3), await ShownAsync(writer, w, 5), await MonthResultAsync(writer, w)));
    }

    /// <summary>
    /// Complete runs only. An attempt that was put off keeps its failed row on purpose: it may have written cells already, and by the row the next
    /// press knows that the month has to be calculated again.
    /// </summary>
    private static async Task<int> RunsOfFirstMonthAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        return await db.CalculationRuns.CountAsync(r => r.DocumentId == w.Doc.DocumentId && r.PeriodKey == Period(1) && r.Status != "Failed");
    }

    /// <summary>A submitted month shows another number of the year than the one it was submitted with: its approver is told.</summary>
    [Fact]
    public async Task A_submitted_month_is_marked_when_the_result_of_the_year_changes()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(0, await JournalOfMarchAsync(w, RecalculationSkips.AuditRecalculatedAfterSubmission));

        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        // One entry: January changes the number March shows. What March's own run changes is its stored copy, which nobody sees.
        Assert.Equal(60m, await ShownAsync(writer, w, 3));
        Assert.Equal(1, await JournalOfMarchAsync(w, RecalculationSkips.AuditRecalculatedAfterSubmission));
    }

    /// <summary>The same when only the first month is calculated: then no run of the submitted month itself brings the mark.</summary>
    [Fact]
    public async Task A_submitted_month_is_marked_when_only_the_first_month_is_calculated()
    {
        var w = await ArrangeAsync(SharedColumn.InYearTable);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);

        await using (var db = w.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE c SET ValueNumeric = 30 FROM doc.CellValue AS c
                  JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                 WHERE r.PeriodKey = {Period(5)} AND r.TableInstanceId = {w.Inputs[5]} AND c.ValueNumeric = 10
                """));
        }

        await using (var scope = app.Services.CreateAsyncScope())
        {
            _ = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IRecalculationJob>(
                $"~doc{w.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}-{Period(1).ToString(CultureInfo.InvariantCulture)}",
                new { w.Doc.DocumentId, PeriodKey = Period(1), SheetDefId = (int?)null, RecalculateSubmitted = true },
                CancellationToken.None);
        }

        await DrainAsync(app, w);

        Assert.Equal(60m, await ShownAsync(writer, w, 3));
        Assert.Equal(1, await JournalOfMarchAsync(w, RecalculationSkips.AuditRecalculatedAfterSubmission));
        await using var after = w.Builder.CreateContext();
        Assert.Equal(1, await after.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM wf.ApprovalEvent WHERE DocumentId = {w.Doc.DocumentId} AND PeriodKey = {Period(3)} AND Action = 7")
            .SingleAsync());
    }

    private static async Task<List<JsonElement>> HeldAsync(HttpClient client, World w)
    {
        var issues = await client.GetFromJsonAsync<JsonElement>(Uri(w, $"calculation-issues?periodKey={Period(5)}&year=true"));
        return [.. issues.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("kind").GetString() is "YearResultHeld" or "YearResultMissing" or "YearResultOutdated")];
    }

    private static Task<int> JournalOfMarchAsync(World w, string operation) => JournalAsync(w, 3, operation);

    private static async Task<int> JournalAsync(World w, int month, string operation)
    {
        var sheetAndMonth = RecalculationSkips.AuditCorrelation(w.Doc.DocumentId, w.Doc.SheetDefId, Period(month));
        await using var db = w.Builder.CreateContext();
        return await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM aud.StructureChange WHERE CorrelationId = {sheetAndMonth} AND Operation = {operation}")
            .SingleAsync();
    }
}
