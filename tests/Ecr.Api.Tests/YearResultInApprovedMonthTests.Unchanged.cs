using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>H20 in the first month: its results are compared with the present ones unless an approved month holds a number of the year.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// March is submitted and shows a number of the year. The first month is calculated again and gives the same: its present run stays, and the
    /// approver of March is told nothing.
    /// </summary>
    /// <remarks>
    /// Mutations: the first month is not compared - another run; the numbers of the year are looked for in the new run, which has none - an entry.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "H20")]
    public async Task The_first_month_calculated_without_a_change_tells_a_submitted_month_nothing()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await RunFirstMonthAsync(app, w);
        var before = await PresentRunOfFirstMonthAsync(w);

        await RunFirstMonthAsync(app, w);

        var after = await PresentRunOfFirstMonthAsync(w);
        Assert.True(after.StartedAt > before.StartedAt, "The first month was not calculated again");
        Assert.Equal(
            (before.Id, 0, (decimal?)20m),
            (after.Id, await JournalOfMarchAsync(w, RecalculationSkips.AuditRecalculatedAfterSubmission), await ShownAsync(writer, w, 3)));
    }

    /// <summary>
    /// The number March was approved with stays through calculations with and without a change of what it is made of, however often; the
    /// reopened month gets the number of today, so nothing was compared away.
    /// </summary>
    [Fact]
    [Trait("Requirement", "H20")]
    public async Task A_number_held_by_an_approved_month_is_neither_written_over_nor_compared_away()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await RunFirstMonthAsync(app, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);

        await RunFirstMonthAsync(app, w);
        Assert.Equal(20m, await ShownAsync(writer, w, 3));

        await PatchMayAsync(app, writer, w, 30m);
        await RunFirstMonthAsync(app, w);
        await RunFirstMonthAsync(app, w);
        Assert.Equal((20m, 20m), (await ShownAsync(writer, w, 3), await ShownAsync(writer, w, 5)));
        Assert.NotEmpty(await HeldAsync(writer, w));

        await ReopenMarchAsync(app, approver, w);
        await RunFirstMonthAsync(app, w);
        Assert.Equal((60m, 60m), (await ShownAsync(writer, w, 3), await ShownAsync(writer, w, 5)));
    }

    private static async Task RunFirstMonthAsync(EcrApiFactory app, World w)
    {
        await using (var scope = app.Services.CreateAsyncScope())
        {
            _ = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IRecalculationJob>(
                $"~doc{w.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}-{Period(1).ToString(CultureInfo.InvariantCulture)}",
                new { w.Doc.DocumentId, PeriodKey = Period(1), SheetDefId = (int?)null, RecalculateSubmitted = true },
                CancellationToken.None);
        }

        await DrainAsync(app, w);
    }

    private static async Task<(long Id, DateTime StartedAt)> PresentRunOfFirstMonthAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var run = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == w.Doc.DocumentId && r.PeriodKey == Period(1) && r.Status == "Current")
            .Select(r => new { r.Id, r.StartedAt })
            .SingleAsync();
        return (run.Id, run.StartedAt);
    }
}
