// tests/Ecr.Api.Tests/CalcSubjectStreamSqlTests.WindowClosed.cs
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// integ-recalc-self-heal: a source row of a stream month changed, the sync queued the month and took it off its list, and the run was
/// refused because the project window is closed. After the window is extended somebody must calculate the change: the next sync or
/// the composition sweep. The rows do not change again, so neither can find the month by them.
/// </summary>
public sealed partial class CalcSubjectStreamSqlTests
{
    /// <param name="duringRun">The window closes while the run calculates; otherwise while the run waits in the queue.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Change_of_a_month_refused_by_a_closed_window_is_calculated_after_the_extension(bool duringRun)
    {
        const int month = 202603;
        var f = await ArrangeAsync();
        await EnforceWindowAsync(f, offsetDays: 60);
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 10m)];
        Assert.Contains(month, (await SyncAsync(f)).EnqueuedPeriods);
        await RunAsync(f, month);

        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 25m, Utc(2026, 3, 20))];
        Assert.Contains(month, (await SyncAsync(f)).EnqueuedPeriods);

        void Close()
        {
            using var db = f.Builder.CreateContext();
            db.Database.ExecuteSql($"UPDATE doc.Project SET WindowOffsetDays = 0 WHERE Id = {f.ProjectA}");
        }

        if (!duringRun)
        {
            Close();
        }

        await using (var provider = Provider(
            f.View,
            extra: services => services.AddScoped<ICalcSubjectEvaluator>(p => new BeforeEvaluation(
                ActivatorUtilities.CreateInstance<CalcSubjectEvaluator>(p), duringRun ? Close : () => { }))))
        await using (var scope = provider.CreateAsyncScope())
        {
            var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => scope.ServiceProvider
                .GetRequiredService<RunCalcSubjectHandler>().RunAsync(f.SubjectId, month, null, CancellationToken.None));
            Assert.Equal(CalcSubjectWindowGuard.RunKey, refused.Details!["messageKey"]);
        }

        await EnforceWindowAsync(f, offsetDays: 60);
        var bySync = (await SyncAsync(f)).EnqueuedPeriods.Contains(month);
        var bySweep = await SweptAsync(f, month);
        Assert.True(bySync || bySweep, "the change is lost: neither the sync nor the sweep queued the month after the extension");
    }

    /// <summary>A listed month outlives the syncs that run while its project window is closed.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Listed_month_survives_a_sync_in_a_closed_window()
    {
        const int month = 202603;
        var f = await ArrangeAsync();
        await EnforceWindowAsync(f, offsetDays: 60);
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 10m)];
        await SyncAsync(f);
        await RunAsync(f, month);
        await EnforceWindowAsync(f, offsetDays: 0);
        await using (var provider = Provider(f.View))
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICalcSubjectSyncStore>().MarkDirtyAsync(f.SubjectId, month, default);
        }

        Assert.Empty((await SyncAsync(f)).EnqueuedPeriods);
        Assert.Equal([month], await DirtyAsync(f));
    }

    /// <summary>One active project of 2026 under the new stream rules, with its own window offset.</summary>
    private static async Task EnforceWindowAsync(Fixture f, int offsetDays)
    {
        await using var db = f.Builder.CreateContext();
        await db.CalcSubjectProjectFilters.Where(l => l.CalcSubjectId == f.SubjectId).ExecuteDeleteAsync();
        await db.CalcSubjectProjects.Where(l => l.CalcSubjectId == f.SubjectId && l.ProjectId == f.ProjectB).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.Project
               SET PeriodStart = '2026-01-01', PeriodEnd = '2026-12-31', TimeZoneId = N'UTC', WindowOffsetDays = {offsetDays},
                   StreamEnforcement = {(byte)StreamEnforcement.Enforced}, Status = {(byte)ProjectStatus.Active}
             WHERE Id = {f.ProjectA}
            """);
    }

    private async Task<bool> SweptAsync(Fixture f, int month)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var provider = Provider(f.View, jobs);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CalcSubjectCompositionSweep>().RunAsync(CancellationToken.None);
        return jobs.ReceivedCalls().Any(c => c.GetArguments().Contains(CalcSubjectService.TargetKey(f.SubjectId, month)));
    }

    /// <summary>Does something right before the evaluation: the guard of the run has already passed.</summary>
    private sealed class BeforeEvaluation(ICalcSubjectEvaluator inner, Action action) : ICalcSubjectEvaluator
    {
        public Task<CalcSubjectEvaluation> EvaluateAsync(CalcSubjectEvaluationRequest request, CancellationToken ct)
        {
            action();
            return inner.EvaluateAsync(request, ct);
        }
    }
}
