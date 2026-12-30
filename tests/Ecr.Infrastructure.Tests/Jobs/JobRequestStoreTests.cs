using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Who asked for a job (F390): once per person, with the queueing or not at all, gone with the job, passed on with its work.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class JobRequestStoreTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const int Person = 910_001;
    private const int Other = 910_002;

    [Fact]
    public async Task Presses_at_once_leave_one_record_per_person()
    {
        var jobId = await EnqueueAsync();

        await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
        {
            await using var host = NewHost();
            await new JobProgressStore(host.Db).MarkAskedAsync(jobId, i % 2 == 0 ? Person : Other, CancellationToken.None);
        }));

        Assert.Equal([Person, Other], await AskedAsync(jobId));
        await using var db = Sql.CreateContext();
        var store = new JobProgressStore(db);
        Assert.True(await store.WasAskedByAsync(jobId, Person, CancellationToken.None));
        Assert.False(await store.WasAskedByAsync(jobId, Person + 7, CancellationToken.None));

        // A job that has gone in the meantime is no failure of the press.
        await store.MarkAskedAsync("no-such-job", Person, CancellationToken.None);
        Assert.Empty(await AskedAsync("no-such-job"));
    }

    [Fact]
    public async Task The_record_goes_back_with_the_transaction_of_the_queueing()
    {
        await using var host = NewHost();
        var store = new JobProgressStore(host.Db);
        var target = Target();
        string queued;
        await using (var tx = await host.Db.Database.BeginTransactionAsync())
        {
            queued = (await host.Queue.EnqueueAsync(Request(target), CancellationToken.None)).JobId;
            await store.MarkAskedAsync(queued, Person, CancellationToken.None);
            await tx.RollbackAsync();
        }

        Assert.Null(await RowAsync(queued));
        Assert.Empty(await AskedAsync(queued));
    }

    [Fact]
    public async Task Work_taken_over_by_the_job_behind_takes_its_requests_along()
    {
        var target = Target();
        var first = await EnqueueAsync(target);
        await using var worker = NewHost();
        var store = new JobProgressStore(worker.Db);
        await store.MarkAskedAsync(first, Person, CancellationToken.None);
        await store.MarkAskedAsync(first, Other, CancellationToken.None);
        var claim = (await worker.ClaimAsync())!.Claim;
        var behind = await EnqueueAsync(target);
        await store.MarkAskedAsync(behind, Other, CancellationToken.None);
        Assert.NotEqual(first, behind);

        Assert.True(await worker.Queue.RequeueAsync(claim, TimeSpan.Zero, CancellationToken.None));

        Assert.Equal("Cancelled", (await RowAsync(first))!.State);
        Assert.Equal([Person, Other], await AskedAsync(behind));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_superseded_job_hands_its_requests_to_the_new_one_through_a_chain(bool batch)
    {
        var target = Target();
        await using var worker = NewHost();
        var store = new JobProgressStore(worker.Db);
        var superseding = Request(target) with { SupersedeRunning = true };
        async Task<string> SupersedeAsync()
            => (batch
                ? (await worker.Queue.EnqueueManyAsync([superseding], CancellationToken.None))[0]
                : await worker.Queue.EnqueueAsync(superseding, CancellationToken.None)).JobId;

        // One person asks, another joins, and the job runs.
        var first = await EnqueueAsync(target);
        await store.MarkAskedAsync(first, Person, CancellationToken.None);
        Assert.Equal(first, await EnqueueAsync(target));
        await store.MarkAskedAsync(first, Other, CancellationToken.None);
        var claim = (await worker.ClaimAsync())!.Claim;

        var second = await SupersedeAsync();
        Assert.NotEqual(first, second);
        Assert.Equal([Person, Other], await AskedAsync(second));

        // Again while the second one waits: it stays, and nobody is there twice.
        Assert.Equal(second, await SupersedeAsync());
        Assert.Equal([Person, Other], await AskedAsync(second));
        await store.MarkAskedAsync(second, Person + 2, CancellationToken.None);

        Assert.True(await worker.Queue.AcknowledgeCancelAsync(claim, CancellationToken.None));
        Assert.Equal(second, (await worker.ClaimAsync())!.Claim.JobId);
        var third = await SupersedeAsync();
        Assert.NotEqual(second, third);
        Assert.Equal([Person, Other, Person + 2], await AskedAsync(third));
    }

    [Fact]
    public async Task Requests_of_a_superseded_job_go_back_with_the_transaction()
    {
        var target = Target();
        var first = await EnqueueAsync(target);
        await using var host = NewHost();
        await new JobProgressStore(host.Db).MarkAskedAsync(first, Person, CancellationToken.None);
        await host.ClaimAsync();
        string second;
        await using (var tx = await host.Db.Database.BeginTransactionAsync())
        {
            second = (await host.Queue.EnqueueAsync(Request(target) with { SupersedeRunning = true }, CancellationToken.None)).JobId;
            await tx.RollbackAsync();
        }

        Assert.Empty(await AskedAsync(second));
        Assert.Equal([Person], await AskedAsync(first));
        Assert.False(await host.Queue.IsCancelRequestedAsync(first, CancellationToken.None));
    }

    [Fact]
    public async Task Requests_are_passed_on_by_a_job_that_runs_or_is_cancelled_and_not_by_one_that_has_ended()
    {
        var at = DateTime.UtcNow;
        var ids = new Dictionary<string, string>();
        await using var db = Sql.CreateContext();
        foreach (var state in new[] { "Running", "Cancelled", "Failed", "Succeeded" })
        {
            var job = new JobProgress(ids[state] = $"{state}-{Guid.NewGuid():N}", Code, at, null);
            if (state != "Running")
            {
                job.Finish(state, null, at);
            }

            db.JobProgresses.Add(job);
        }

        await db.SaveChangesAsync();
        var store = new JobProgressStore(db);
        var person = Person;
        foreach (var id in ids.Values)
        {
            await store.MarkAskedAsync(id, person++, CancellationToken.None);
        }

        var next = await EnqueueAsync();
        await store.PassRequestsOnAsync([.. ids.Values], next, CancellationToken.None);
        await store.PassRequestsOnAsync([.. ids.Values], next, CancellationToken.None);
        Assert.Equal([Person, Person + 1], await AskedAsync(next));

        // These four are in no lane, so the clean-up of the queue tests leaves them.
        var rows = ids.Values.ToList();
        await db.JobRequests.Where(r => rows.Contains(r.JobId)).ExecuteDeleteAsync();
        await db.JobProgresses.Where(p => rows.Contains(p.JobId)).ExecuteDeleteAsync();
    }

    [Fact]
    public async Task The_daily_clean_up_leaves_what_was_asked_for_and_the_monthly_one_takes_both()
    {
        var at = new DateTime(2002, 8, 1, 9, 0, 0, DateTimeKind.Utc);
        var formula = typeof(IFormulaRecalculationJob).FullName!;
        var asked = $"asked-{Guid.NewGuid():N}";
        var routine = $"routine-{Guid.NewGuid():N}";
        await using var db = Sql.CreateContext();
        foreach (var id in new[] { asked, routine })
        {
            var job = new JobProgress(id, formula, at, Person);
            job.Finish("Succeeded", null, at);
            db.JobProgresses.Add(job);
        }

        await db.SaveChangesAsync();
        var store = new JobProgressStore(db);
        await store.MarkAskedAsync(asked, Person, CancellationToken.None);
        await db.JobRequests.Where(r => r.JobId == asked).ExecuteUpdateAsync(s => s.SetProperty(r => r.RequestedAt, at));

        await store.PurgeRoutineSucceededAsync(at.AddDays(1), 100_000, CancellationToken.None);
        Assert.NotNull(await RowAsync(asked));
        Assert.Null(await RowAsync(routine));

        await store.PurgeFinishedAsync(at.AddDays(1), 100_000, CancellationToken.None);
        Assert.Null(await RowAsync(asked));
        Assert.Empty(await AskedAsync(asked));
    }

    private async Task<List<int>> AskedAsync(string jobId)
    {
        await using var db = Sql.CreateContext();
        return await db.JobRequests.AsNoTracking().Where(r => r.JobId == jobId).Select(r => r.UserId).OrderBy(u => u).ToListAsync();
    }
}
