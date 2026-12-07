// tests/Ecr.Infrastructure.Tests/Jobs/ReportViewsRestartRequeueTests.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// C-02c (P-1206-FULL-UI-PASS): <c>IReportViewsJob</c>, перерваний перезапуском («Застосунок перезапущено…»), не
/// лишається без повтору: старт спершу закриває його як <c>Failed</c> (крок 5 <c>StartupSequence</c>), а потім —
/// ПІСЛЯ закриття — ставить задачу «усі шаблони» злиттям (крок 4b), тож рівно одна нова (без дубля, якщо така вже стоїть:
/// це <c>EnqueueCoalescedAsync</c> із ціллю <see cref="ReportViewsTarget.All"/>).
/// </summary>
/// <remarks>
/// Мутація (в описі коміту): прибрати виклик <c>EnqueueCoalescedAsync</c> у <c>ReportViewsJob.QueueAllOnStartupAsync</c> —
/// тест червоний (нічого не поставлено після перерваної задачі).
/// </remarks>
[Collection("SqlServer")]
public sealed class ReportViewsRestartRequeueTests(SqlServerFixture sql)
{
    private static readonly DateTime At = new(2031, 6, 5, 9, 0, 0, DateTimeKind.Utc);

    private const string Reason = "Застосунок перезапущено: задача не завершилася до зупинки процесу.";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Перервана_рестартом_перегенерація_вюх_закривається_а_після_неї_ставиться_одна_нова()
    {
        var machine = $"t{Guid.NewGuid():N}"[..12];
        var current = JobProgressStore.InstanceIdOf(machine, JobProgressStore.RoleApi, Guid.NewGuid());
        var previous = JobProgressStore.InstanceIdOf(machine, JobProgressStore.RoleApi, Guid.NewGuid());
        var jobId = $"reportviews-{Guid.NewGuid():N}";

        await using var db = sql.CreateContext();
        try
        {
            await new JobProgressStore(db).StartAsync(jobId, typeof(IReportViewsJob).FullName!, At.AddSeconds(-30), CancellationToken.None);
            await db.JobProgresses.Where(p => p.JobId == jobId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.InstanceId, previous));

            // Крок 5 старту: прибирання покинутих задач попереднього процесу цієї машини.
            await new AbandonedWorkSweeper(db, new JobProgressStore(db))
                .SweepAsync(Reason, At, purge: false, CancellationToken.None, (machine, JobProgressStore.RoleApi, current));

            await using (var check = sql.CreateContext())
            {
                var closed = await check.JobProgresses.AsNoTracking().SingleAsync(p => p.JobId == jobId);
                Assert.Equal(("Failed", Reason), (closed.State, closed.Error));
            }

            // Крок 4b старту (ПІСЛЯ кроку 5): рівно одна постановка «усі шаблони» злиттям.
            var jobs = Substitute.For<IBackgroundJobScheduler>();
            Assert.True(await ReportViewsJob.QueueAllOnStartupAsync(jobs, Substitute.For<IReportViewGenerator>(), null, CancellationToken.None));

            await jobs.Received(1).EnqueueCoalescedAsync<IReportViewsJob>(
                ReportViewsTarget.All,
                Arg.Is<object?>(p => p is ReportViewsTask && ((ReportViewsTask)p).AllTemplates),
                Arg.Any<CancellationToken>(),
                null);
        }
        finally
        {
            await db.JobProgresses.Where(p => p.JobId == jobId).ExecuteDeleteAsync();
        }
    }
}
