using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ sync-months-outside-project (AC-D, coordinator review of #1462): a month outside every linked project that already has numbers.
/// Old stream rules. When its source rows change or disappear, the numbers are marked out of date everywhere and
/// cannot be approved; the month is not queued, not recalculated and not deleted.
/// </summary>
public sealed partial class CalcSubjectStreamSqlTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    [InlineData("changed")]
    [InlineData("deleted")]
    public async Task Числа_місяця_поза_проєктами_позначено_коли_рядок_змінено_чи_видалено(string damage)
    {
        var f = await ArrangeAsync();
        object?[] inside = Row("E1", Utc(2026, 3, 5), "North", 10m);
        f.View.Rows = [inside, Row("E3", Utc(2027, 1, 10), "North", 1m)];

        // The month belongs to a 2027 project and is calculated; then the project is unlinked. The rows did not change: no mark.
        var next = await LinkYear2027Async(f);
        Assert.Contains(202701, (await SyncAsync(f)).EnqueuedPeriods);
        await RunAsync(f, 202701);
        await using (var db = f.Builder.CreateContext())
        {
            await db.CalcSubjectProjects.Where(l => l.CalcSubjectId == f.SubjectId && l.ProjectId == next).ExecuteDeleteAsync();
        }

        Assert.DoesNotContain(202701, (await SyncAsync(f)).EnqueuedPeriods);
        await using (var db = f.Builder.CreateContext())
        {
            var clean = await CalcSubjectMonthProbe.MonthAsync(db, f.SubjectId, 202701, Now);
            Assert.True(clean.GetProperty("LastRunId").ValueKind != System.Text.Json.JsonValueKind.Null);
        }

        f.View.Rows = damage == "changed"
            ? [inside, Row("E3", Utc(2027, 1, 10), "North", 7m, Utc(2027, 1, 20))]
            : [inside];
        Assert.DoesNotContain(202701, (await SyncAsync(f)).EnqueuedPeriods);

        await CalcSubjectMonthProbe.AssertReasonAsync(sql.ConnectionString, f.Builder.CreateContext, f.SubjectId, 202701, "OutsideProjects", Now);
        Assert.Equal(
            ["MonthOutsideProjects"],
            await CalcSubjectMonthProbe.ColumnAsync(sql.ConnectionString, $"SELECT Kind FROM rpt.v_CalcSubjectIssue WHERE CalcSubjectId = {f.SubjectId} AND PeriodKey = 202701"));

        // The stream drawer names the month (from the dirty list even when its last row is gone).
        await using (var provider = Provider(f.View))
        await using (var scope = provider.CreateAsyncScope())
        {
            var stored = await scope.ServiceProvider.GetRequiredService<ICalcSubjectStreamAdminStore>().ReadAllRowsAsync(f.SubjectId, default);
            Assert.All(stored, r => Assert.NotNull(r.PeriodKey));
            var state = await scope.ServiceProvider.GetRequiredService<ICalcSubjectSyncStore>().FindSyncStateAsync(f.SubjectId, default);
            Assert.Contains(202701, state!.DirtyPeriods);
        }

        // Nobody recalculates it: neither a person nor a job queued before; the job leaves no failed run and the mark stays.
        await using (var provider = Provider(f.View))
        await using (var scope = provider.CreateAsyncScope())
        {
            var links = scope.ServiceProvider.GetRequiredService<ICalcSubjectSyncStore>();
            await using var db = f.Builder.CreateContext();
            var refused = await Assert.ThrowsAsync<BusinessRuleException>(
                () => CalcSubjectMonthProbe.Service(db, Now, links).StartRunAsync(f.SubjectId, 202701, default));
            Assert.Equal("err.ECR-CALC-0409.calcSubjectMonthOutsideProjects", refused.Details!["messageKey"]);
        }

        await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 202701));
        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(1, await db.CalculationRuns.CountAsync(r => r.CalcSubjectId == f.SubjectId && r.PeriodKey == 202701));
        }

        // A project of that year is linked again: the month is queued, recalculated, and the mark is gone.
        await using (var db = f.Builder.CreateContext())
        {
            db.CalcSubjectProjects.Add(new CalcSubjectProject(f.SubjectId, next, 0, 0));
            await db.SaveChangesAsync();
        }

        Assert.Contains(202701, (await SyncAsync(f)).EnqueuedPeriods);
        await RunAsync(f, 202701);
        if (damage == "changed")
        {
            await CalcSubjectMonthProbe.AssertReasonAsync(sql.ConnectionString, f.Builder.CreateContext, f.SubjectId, 202701, null, Now);
        }
    }

    /// <summary>
    /// A run queued before the project was unlinked is refused afterwards: its month had been taken off the dirty list when it was
    /// queued, so the refusal must put it back — otherwise the old numbers would stay unmarked.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Прогін_у_черзі_відмовлений_після_відв_язування_лишає_місяць_позначеним()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 10m), Row("E3", Utc(2027, 1, 10), "North", 1m)];
        var next = await LinkYear2027Async(f);
        await SyncAsync(f);
        await RunAsync(f, 202701);
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 10m), Row("E3", Utc(2027, 1, 10), "North", 7m, Utc(2027, 1, 20))];
        Assert.Contains(202701, (await SyncAsync(f)).EnqueuedPeriods); // queued, off the dirty list
        await using (var db = f.Builder.CreateContext())
        {
            await db.CalcSubjectProjects.Where(l => l.CalcSubjectId == f.SubjectId && l.ProjectId == next).ExecuteDeleteAsync();
        }

        await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 202701));

        await CalcSubjectMonthProbe.AssertReasonAsync(sql.ConnectionString, f.Builder.CreateContext, f.SubjectId, 202701, "OutsideProjects", Now);
    }

    /// <summary>
    /// The live case: an outside month whose only run failed long ago (no cause code) and that has no source rows any more. The
    /// list says that the month is outside every project, so that the screen does not advise a recalculation.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Місяць_поза_проєктами_без_результату_названо_таким_навіть_для_старого_прогону()
    {
        var f = await ArrangeAsync();
        await using (var db = f.Builder.CreateContext())
        {
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
            foreach (var period in new[] { 202512, 202604 })
            {
                var run = await store.StartRunAsync(f.SubjectId, period, null, Now, default);
                await store.FailRunAsync(run, "stored before the cause code", [], null, Now, default);
            }
        }

        await using var context = f.Builder.CreateContext();
        foreach (var (period, outside) in new[] { (202512, true), (202604, false) })
        {
            var month = await CalcSubjectMonthProbe.MonthAsync(context, f.SubjectId, period, Now);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, month.GetProperty("LastRunId").ValueKind);
            Assert.True(month.TryGetProperty("OutsideProjects", out var flag), "no OutsideProjects");
            Assert.Equal(outside, flag.GetBoolean());
        }
    }

    private async Task<int> LinkYear2027Async(Fixture f)
    {
        var next = (await f.Builder.BuildAsync(periodKey: 202701, columnCount: 1, rowCount: 1)).ProjectId;
        await using var db = f.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET PeriodStart = '2027-01-01', PeriodEnd = '2027-12-31' WHERE Id = {next}");
        db.CalcSubjectProjects.Add(new CalcSubjectProject(f.SubjectId, next, 0, 0));
        await db.SaveChangesAsync();
        return next;
    }
}
