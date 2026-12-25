using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ integ-recalc-self-heal: the project window closes WHILE a run is calculating. The guard before the run saw it open, so the write
/// itself has to look again: the month keeps its numbers, the run is <c>Failed</c> with the cause, and the refusal is the same as
/// before a run. Data is synthetic.
/// </summary>
public sealed partial class CalcSubjectClosedWindowSqlTests
{
    /// <summary>The window of 5 days is still open; a window of 0 days ended on 01.03.</summary>
    private static readonly DateTime LastDays = new(2097, 3, 3, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Each way a window closes: an administrator shortens it, its end simply comes, the project is archived as well.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-recalc-self-heal")]
    [InlineData("shortened", CalcSubjectWindowGuard.RunKey)]
    [InlineData("elapsed", CalcSubjectWindowGuard.RunKey)]
    [InlineData("archived", CalcSubjectWindowGuard.RunArchivedKey)]
    public async Task Window_closed_during_a_run_keeps_the_numbers_of_the_month(string how, string key)
    {
        var f = await CalculatedAsync(enforced: true);
        await using var provider = Provider(f, Substitute.For<IBackgroundJobScheduler>(), LastDays);
        f.Source.WhileReading = async () =>
        {
            if (how == "elapsed")
            {
                ((TestClock)provider.GetRequiredService<IClock>()).Set(Closed);
                return;
            }

            await ShortenWindowAsync(f);
            if (how == "archived")
            {
                await using var db = f.Builder.CreateContext();
                await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {f.ProjectId}");
            }
        };

        await using var scope = provider.CreateAsyncScope();
        var refused = await Record.ExceptionAsync(() => scope.ServiceProvider.GetRequiredService<RunCalcSubjectHandler>()
            .RunAsync(f.SubjectId, 209702, 7, CancellationToken.None));

        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209702));
        var details = Assert.IsType<BusinessRuleException>(refused).Details!;
        Assert.Equal((key, f.ProjectCode), (details["messageKey"], details["projectCode"]));
        var (_, status, summary, message) = await LastRunAsync(f);
        Assert.Equal(("Failed", "windowClosed"), (status, CalcSubjectRunFailure.Read(summary).Failure));
        Assert.Contains(f.ProjectCode, message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An automatic run does not fail: the job log says that the results of this run were not written. The refused attempt does not
    /// count as «already failed on this composition», so after the window is extended the sweep queues the month again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-recalc-self-heal")]
    public async Task Automatic_run_reports_a_window_closed_during_it_and_the_month_is_calculated_after_the_extension()
    {
        var f = await CalculatedAsync(enforced: true);
        f.Source.WhileReading = () => ShortenWindowAsync(f);

        var message = await JobAsync(f, 209702, LastDays, userId: null);

        var (run, _, _, _) = await LastRunAsync(f);
        Assert.Equal(
            Skipped(CalcSubjectRunJob.SkippedWindowClosedKey, f, new JobProgressMessageEnvelope(
                CalcSubjectRunJob.NotWrittenKey, new Dictionary<string, string> { ["run"] = $"{run}" })),
            message);
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209702));

        f.Source.WhileReading = () => Task.CompletedTask;
        await ExtendWindowAsync(f);
        var (queued, _) = await SweepAsync(f, LastDays);
        Assert.Equal(209702, Assert.Single(queued).PeriodKey);
    }

    /// <summary>Under the old stream rules a window stops nothing, neither before a run nor during it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-recalc-self-heal")]
    public async Task Under_the_old_rules_a_window_closed_during_a_run_stops_nothing()
    {
        var f = await CalculatedAsync(enforced: false);
        f.Source.WhileReading = () => ShortenWindowAsync(f);

        await RunAsync(f, 209702, LastDays);

        Assert.Equal(["EF1|30"], await CurrentShapeAsync(f, 209702));
    }

    /// <summary>
    /// The check holds: from it to the commit of the results the project row cannot be changed by the action that closes the window,
    /// so the window never closes between the check and the write.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-recalc-self-heal")]
    public async Task Window_cannot_be_closed_between_the_check_and_the_write()
    {
        var f = await ArrangeAsync(enforced: true);
        SqlException? closing = null;
        var results = Substitute.For<ICalculationResultStore>();
        results.WriteResultsAsync(default, default!, default).ReturnsForAnyArgs(async _ =>
        {
            await using var other = f.Builder.CreateContext();
            closing = await Record.ExceptionAsync(() => other.Database.ExecuteSqlAsync(
                $"SET LOCK_TIMEOUT 300; UPDATE doc.Project SET WindowOffsetDays = 0 WHERE Id = {f.ProjectId}")) as SqlException;
        });
        await using var db = f.Builder.CreateContext();
        var store = new CalcSubjectStore(db, results);
        var run = await store.StartRunAsync(f.SubjectId, 209702, 7, LastDays, default);

        var outcome = await store.CompleteRunAsync(run, f.SubjectId, 209702, [], 0, [], null, null, LastDays, default);

        Assert.Equal(CalcSubjectCompleteOutcome.Written, outcome);
        Assert.Equal(1222, closing?.Number);
    }

    /// <summary>February is calculated (20) while the window is open; its source document then changes (30 after a new run).</summary>
    private async Task<Fixture> CalculatedAsync(bool enforced)
    {
        var f = await ArrangeAsync(enforced);
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(2, 2m);
        await RunAsync(f, 209702, Open);
        f.Documents.Set(2, 3m);
        return f;
    }

    /// <summary>The administrator's «Change window…» to 0 days: the window ended on 01.03.2097.</summary>
    private static async Task ShortenWindowAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET WindowOffsetDays = 0 WHERE Id = {f.ProjectId}"));
    }

    private static async Task<(long Id, string Status, string? Summary, string? Message)> LastRunAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        var run = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.CalcSubjectId == f.SubjectId && r.PeriodKey == 209702).OrderByDescending(r => r.Id).FirstAsync();
        return (run.Id, run.Status, run.ModulesProfileJson, run.ErrorMessage);
    }
}
