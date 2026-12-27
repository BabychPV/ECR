using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>More rows than fit into one portion, and one of them is being edited all the time.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>
    /// Five rows by two in a portion; somebody keeps editing the first row, and the source has nothing for the others yet. The pass goes through
    /// all rows and ends; the edited row is asked for again a little later. Before, the repeat for the edited row was in the queue first and the rest
    /// of the pass joined it: every portion began from the first row again, and the last rows waited until the editing stopped.
    /// </summary>
    /// <remarks>Mutation: queue the repeat also when rows are left, or read the rows in the order of their keys in every portion.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "D43")]
    public async Task A_row_that_is_being_edited_does_not_keep_the_pass_at_the_first_rows()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        const int rows = 5;
        for (var n = 0; n < rows; n++)
        {
            await AddRowAsync(stand, $"R{n + 1}", LocalStart.AddHours(-n), LocalEnd.AddHours(-n));
        }

        var edited = LocalStart.AddHours(-5);
        var source = new FakeWindowSource(Result(5m)) { Fail = r => r.FromUtc != edited };
        var key = DbBackgroundJobScheduler.TargetKeyOf<IRowWindowFetchJob>(RowWindowFetchTarget.Of(stand.InstanceId));
        object? payload = new RowWindowFetchRequest(stand.InstanceId, 202601);
        RowWindowFetchRequest? later = null;
        var runs = 0;
        try
        {
            while (later is null && runs < 6)
            {
                await using (var scope = stand.Provider.CreateAsyncScope())
                {
                    var services = scope.ServiceProvider;
                    var clock = Substitute.For<IClock>();
                    clock.UtcNow.Returns(Now.AddSeconds(runs++));
                    var context = services.GetRequiredService<EcrDbContext>();
                    var job = new RowWindowFetchJob(
                        context, [source], RowIsBeingChanged(), services.GetRequiredService<IntegrationActor>(), clock, QueueOf(context)) { RowsPerRun = 2 };
                    var cost = await ConnectionCost.OfAsync(
                        context, () => job.ExecuteAsync(payload, Substitute.For<IJobProgress>(), CancellationToken.None));
                    output.WriteLine($"portion {runs}: {cost.Commands} commands, {cost.Pages} pages");
                }

                await using var db = sql.CreateContext();
                var next = Assert.Single(await db.JobProgresses.AsNoTracking().Where(j => j.TargetKey == key)
                    .Select(j => new { j.Payload, j.AvailableAt }).ToListAsync());
                payload = next.Payload;
                later = next.AvailableAt > DateTime.UtcNow.AddSeconds(1) ? RowWindowFetchRequest.Parse(payload) : null;
                await db.JobProgresses.Where(j => j.TargetKey == key).ExecuteDeleteAsync();
            }
        }
        finally
        {
            await using var db = sql.CreateContext();
            await db.JobProgresses.Where(j => j.TargetKey == key).ExecuteDeleteAsync();
        }

        var reads = Enumerable.Range(0, rows).Select(n => source.Requests.Count(r => r.FromUtc == edited.AddHours(-n))).ToList();
        output.WriteLine($"{runs} run(s), reads of the rows: {string.Join(", ", reads)}");
        Assert.True(reads.TrueForAll(n => n > 0), $"{runs} run(s), reads of the rows: {string.Join(", ", reads)}");
        Assert.All(reads.Skip(1), n => Assert.Equal(1, n));
        Assert.Equal(3, runs);
        Assert.Null(later!.TriedSince);
        Assert.Equal(1, later.Repeat);
    }

    /// <summary>
    /// Three rows by two in a portion, and all of them are being edited. The pass asks for each and ends; one repeat waits a little. Before, the row that
    /// did not fit was asked for at once, then one of the others did not fit, and so on without a pause while the editing lasted.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G21")]
    public async Task Rows_that_are_all_being_edited_are_asked_for_again_after_a_pause()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        for (var n = 0; n < 3; n++)
        {
            await AddRowAsync(stand, $"R{n + 1}", LocalStart.AddHours(-n), LocalEnd.AddHours(-n));
        }

        var source = new FakeWindowSource(Result(5m));
        var key = DbBackgroundJobScheduler.TargetKeyOf<IRowWindowFetchJob>(RowWindowFetchTarget.Of(stand.InstanceId));
        object? payload = new RowWindowFetchRequest(stand.InstanceId, 202601);
        RowWindowFetchRequest? later = null;
        var runs = 0;
        try
        {
            while (later is null && runs < 6)
            {
                await using (var scope = stand.Provider.CreateAsyncScope())
                {
                    var services = scope.ServiceProvider;
                    var clock = Substitute.For<IClock>();
                    clock.UtcNow.Returns(Now.AddSeconds(runs++));
                    var context = services.GetRequiredService<EcrDbContext>();
                    await new RowWindowFetchJob(
                            context, [source], RowIsBeingChanged(), services.GetRequiredService<IntegrationActor>(), clock, QueueOf(context)) { RowsPerRun = 2 }
                        .ExecuteAsync(payload, Substitute.For<IJobProgress>(), CancellationToken.None);
                }

                await using var db = sql.CreateContext();
                var next = Assert.Single(await db.JobProgresses.AsNoTracking().Where(j => j.TargetKey == key)
                    .Select(j => new { j.Payload, j.AvailableAt }).ToListAsync());
                payload = next.Payload;
                later = next.AvailableAt > DateTime.UtcNow.AddSeconds(1) ? RowWindowFetchRequest.Parse(payload) : null;
                await db.JobProgresses.Where(j => j.TargetKey == key).ExecuteDeleteAsync();
            }
        }
        finally
        {
            await using var db = sql.CreateContext();
            await db.JobProgresses.Where(j => j.TargetKey == key).ExecuteDeleteAsync();
        }

        Assert.Equal(3, source.Requests.Select(r => r.FromUtc).Distinct().Count());
        Assert.Equal(2, runs);
        Assert.Null(later!.TriedSince);
        Assert.Equal(1, later.Repeat);
    }
}
