using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A test host whose scheduler only writes down what it is asked for.</summary>
internal static class RecordedQueue
{
    /// <summary>Installs the scheduler, and nothing that stores jobs of an ended process.</summary>
    /// <param name="services">Services of the host.</param>
    /// <param name="jobs">The scheduler that writes down.</param>
    /// <remarks>
    /// ⛔ A stopping host with the queue in memory opens every intent closed since the oldest live job of its process again
    /// (<see cref="LostRecalculations"/>). All hosts of a test run are one process, so the live row of any earlier test is enough. The
    /// intents of a host that only writes jobs down were handed over to the test; opened again they hold its sheets for good.
    /// </remarks>
    public static void Install(IServiceCollection services, IBackgroundJobScheduler jobs)
    {
        services.AddScoped(_ => jobs);
        services.RemoveAll<LostRecalculations>();
    }
}

/// <summary>What the end of a host does to the closed intents of others.</summary>
[Collection("SqlServer")]
public sealed class RecordedQueueTests(SqlServerFixture sql)
{
    /// <summary>The first case shows the cause: the live job of another test and the end of any host open the closed intent.</summary>
    /// <param name="recorded">Whether the host is built with <see cref="RecordedQueue"/>.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    public async Task The_end_of_a_host_that_only_writes_jobs_down_opens_no_closed_intent(bool recorded)
    {
        var key = $"recorded-{Guid.NewGuid():N}";
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            await new JobProgressStore(db)
                .QueueAsync(key, typeof(IRecalculationJob).FullName!, DateTime.UtcNow.AddSeconds(-5), CancellationToken.None).ConfigureAwait(true);
            using (var app = new EcrApiFactory(sql) { ExtraServices = services => Register(services, recorded) })
            {
                _ = app.Services;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, DispatchedAt)
                    VALUES ('MigrationRecalc', {key}, N'null', SYSUTCDATETIME(), SYSUTCDATETIME(), 0, SYSUTCDATETIME());
                    """).ConfigureAwait(true);
            }

            var closed = await db.Set<RecalcOutboxItem>().AsNoTracking()
                .Where(i => i.DedupKey == key).Select(i => i.DispatchedAt != null).SingleAsync().ConfigureAwait(true);
            Assert.Equal(recorded, closed);
        }
        finally
        {
            await db.Set<RecalcOutboxItem>().Where(i => i.DedupKey == key).ExecuteDeleteAsync().ConfigureAwait(true);
            await db.JobProgresses.Where(j => j.JobId == key).ExecuteDeleteAsync().ConfigureAwait(true);
        }
    }

    private static void Register(IServiceCollection services, bool recorded)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.IsValidCron(Arg.Any<string>(), out _).ReturnsForAnyArgs(true);
        if (recorded)
        {
            RecordedQueue.Install(services, jobs);
        }
        else
        {
            services.AddScoped(_ => jobs);
        }
    }
}
