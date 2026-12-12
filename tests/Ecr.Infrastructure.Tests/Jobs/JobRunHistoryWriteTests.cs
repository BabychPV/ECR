// tests/Ecr.Infrastructure.Tests/Jobs/JobRunHistoryWriteTests.cs
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Історія завершених запусків (<c>itg.JobRunHistory</c>) — джерело статистики продуктивності: рядок з'являється
/// рівно тоді, коли запуск, що ВИКОНУВАВСЯ, закривається, — і в черзі в базі, і в дзеркалі Quartz.
/// </summary>
/// <remarks>
/// ⛔ Мутації: прибрати <c>recordRun: true</c> з <c>DbJobQueue.CompleteAsync</c> — червоний перший тест; писати
/// історію без перевірки стану «до» (<c>JobRunHistory.Records</c>) — червоний
/// <see cref="Quartz_закриття_задачі_що_лише_чекала_в_історію_не_йде"/>; ключ історії за <c>JobId</c> — червоний
/// <see cref="Quartz_планова_задача_зі_сталим_ідентифікатором_лишає_рядок_на_кожен_запуск"/>.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class JobRunHistoryWriteTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const string QuartzCode = "Ecr.Test.JobRunHistory.Quartz";

    private async Task<List<JobRunHistory>> HistoryAsync(string jobId)
    {
        await using var db = Sql.CreateContext();

        return await db.JobRunHistory.AsNoTracking().Where(h => h.JobId == jobId).OrderBy(h => h.Id).ToListAsync();
    }

    private async Task DropHistoryAsync(string jobId)
    {
        await using var db = Sql.CreateContext();
        await db.JobRunHistory.Where(h => h.JobId == jobId).ExecuteDeleteAsync();
        await db.JobProgresses.Where(p => p.JobId == jobId).ExecuteDeleteAsync();
    }

    [Fact]
    public async Task Черга_успіх_провал_і_скасування_під_час_виконання_лишають_по_рядку_з_часами_журналу()
    {
        await using var worker = NewHost();
        await using var api = NewHost();

        var done = await EnqueueAsync();
        Assert.True(await worker.Queue.CompleteAsync((await worker.ClaimAsync())!.Claim, CancellationToken.None));

        var failed = await EnqueueAsync();
        Assert.True(await worker.Queue.FailAsync((await worker.ClaimAsync())!.Claim, "boom", "ECR-INT-0500", CancellationToken.None));

        var cancelled = await EnqueueAsync();
        var claim = (await worker.ClaimAsync())!.Claim;
        await api.Queue.RequestCancelAsync(cancelled, CancellationToken.None);
        Assert.True(await worker.Queue.AcknowledgeCancelAsync(claim, CancellationToken.None));

        try
        {
            foreach (var (jobId, state) in new[] { (done, "Succeeded"), (failed, "Failed"), (cancelled, "Cancelled") })
            {
                var row = (await RowAsync(jobId))!;
                var run = Assert.Single(await HistoryAsync(jobId));

                Assert.Equal(state, run.State);
                Assert.Equal(Code, run.JobCode);
                Assert.Equal((row.StartedAt, row.UpdatedAt, row.CreatedAt), (run.StartedAt, run.FinishedAt, run.CreatedAt));
                Assert.Equal((row.Attempt, row.TargetKey), (run.Attempt, run.TargetKey));
            }
        }
        finally
        {
            foreach (var jobId in new[] { done, failed, cancelled })
            {
                await DropHistoryAsync(jobId);
            }
        }
    }

    [Fact]
    public async Task Черга_скасування_в_черзі_і_повернення_в_чергу_в_історію_не_йдуть()
    {
        await using var worker = NewHost();
        await using var api = NewHost();

        var queued = await EnqueueAsync();
        await api.Queue.RequestCancelAsync(queued, CancellationToken.None);

        var requeued = await EnqueueAsync();
        Assert.True(await worker.Queue.RequeueAsync((await worker.ClaimAsync())!.Claim, TimeSpan.FromHours(1), CancellationToken.None));

        Assert.Empty(await HistoryAsync(queued));
        Assert.Empty(await HistoryAsync(requeued));
    }

    [Fact]
    public async Task Quartz_планова_задача_зі_сталим_ідентифікатором_лишає_рядок_на_кожен_запуск()
    {
        var jobId = $"jrh-{Guid.NewGuid():N}";
        var at = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        try
        {
            for (var fire = 0; fire < 3; fire++)
            {
                await using var db = Sql.CreateContext();
                var store = new JobProgressStore(db);
                var start = at.AddHours(fire);

                await store.StartAsync(jobId, QuartzCode, start, CancellationToken.None);
                await store.FinishAsync(
                    jobId, fire == 1 ? "Failed" : "Succeeded", fire == 1 ? "boom" : null, start.AddSeconds(10 + fire),
                    CancellationToken.None);
            }

            // Журнал тримає ОДИН рядок на ідентифікатор — історія тримає всі три запуски.
            var runs = await HistoryAsync(jobId);

            Assert.Equal(["Succeeded", "Failed", "Succeeded"], runs.Select(run => run.State));
            Assert.Equal([10d, 11d, 12d], runs.Select(run => (run.FinishedAt - run.StartedAt).TotalSeconds));
            Assert.All(runs, run => Assert.Equal(QuartzCode, run.JobCode));
        }
        finally
        {
            await DropHistoryAsync(jobId);
        }
    }

    [Fact]
    public async Task Quartz_закриття_задачі_що_лише_чекала_в_історію_не_йде()
    {
        var jobId = $"jrh-{Guid.NewGuid():N}";
        var at = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        try
        {
            await using var db = Sql.CreateContext();
            var store = new JobProgressStore(db);

            await store.QueueAsync(jobId, QuartzCode, at, CancellationToken.None, createdByUserId: null);
            await store.FinishAsync(jobId, "Failed", "deferred too long", at.AddMinutes(30), CancellationToken.None);

            Assert.Empty(await HistoryAsync(jobId));
        }
        finally
        {
            await DropHistoryAsync(jobId);
        }
    }
}
