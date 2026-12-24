using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Quartz.Impl;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// In Quartz mode the target is a part of the job id, and the id has 100 characters in the base. A longer id is refused there, so
/// the job is not queued and its work is lost: collected values of cell bindings stayed old (review of #1529, H1).
/// </summary>
/// <remarks>Mutation: the target as it is, without the bound - the tests of the length are red.</remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "integ-silent-read-limits")]
public sealed class QuartzTargetLengthTests
{
    private static readonly string AnyGuid = Guid.NewGuid().ToString("N");

    public static TheoryData<string> JobTypes()
        => [.. new[] { typeof(IBackgroundJob).Assembly, typeof(QuartzJobScheduler).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => t != typeof(IBackgroundJob) && typeof(IBackgroundJob).IsAssignableFrom(t))
            .Select(t => t.Name)
            .Distinct()
            .Order(StringComparer.Ordinal)];

    /// <summary>The longest target a job may have (its own column) with every type of job.</summary>
    [Theory]
    [MemberData(nameof(JobTypes))]
    public void An_id_fits_whatever_the_target(string jobType)
    {
        var target = new string('9', JobProgress.MaxTargetKeyLength);

        var id = QuartzJobScheduler.TargetPrefixOf(jobType, target) + AnyGuid;

        Assert.True(id.Length <= JobProgress.MaxJobIdLength, $"{id.Length}: {id}");
        Assert.Equal(QuartzJobScheduler.TargetPrefixOf(jobType, target), QuartzJobScheduler.TargetPrefixOfJobId(id));
    }

    [Fact]
    public void A_long_target_stays_one_target_and_two_stay_two()
    {
        var one = new string('9', 90) + ":b26010100-26020100";
        var other = new string('9', 90) + ":b26020100-26030100";

        var prefix = QuartzJobScheduler.TargetPrefixOf(nameof(IMaterializeCollectedDataJob), one);

        Assert.Equal(prefix, QuartzJobScheduler.TargetPrefixOf(nameof(IMaterializeCollectedDataJob), one));
        Assert.NotEqual(prefix, QuartzJobScheduler.TargetPrefixOf(nameof(IMaterializeCollectedDataJob), other));
        Assert.StartsWith($"{nameof(IMaterializeCollectedDataJob)}~999", prefix, StringComparison.Ordinal);
    }

    [Fact]
    public void A_target_that_fits_is_not_changed()
        => Assert.Equal(
            "IRecalculationJob~doc700-p202601~", QuartzJobScheduler.TargetPrefixOf(nameof(IRecalculationJob), "doc700-p202601"));

    [Fact]
    public void The_bound_is_the_length_of_the_columns()
    {
        using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer("Server=(does-not-connect);Database=Ecr;Trusted_Connection=True").Options);

        var lengths = db.Model.GetEntityTypes()
            .Where(e => e.GetSchema() == "itg")
            .Select(e => e.FindProperty("JobId")?.GetMaxLength())
            .Where(l => l is not null)
            .ToList();

        Assert.True(lengths.Count >= 2, $"{lengths.Count} columns");
        Assert.Equal(JobProgress.MaxJobIdLength, lengths.Min());
    }

    /// <summary>The job of a collection with cell bindings, through the real scheduler, with the largest ids there can be.</summary>
    [Fact]
    public async Task A_collection_of_cell_bindings_is_queued_with_an_id_that_fits()
    {
        var factory = new StdSchedulerFactory(new System.Collections.Specialized.NameValueCollection
        {
            ["quartz.scheduler.instanceName"] = $"ecr-tests-{Guid.NewGuid():N}",
            ["quartz.threadPool.threadCount"] = "1",
        });
        var quartz = await factory.GetScheduler();
        try
        {
            var scheduler = Substitute.For<IBackgroundJobScheduler>();
            string? target = null;
            scheduler.EnqueuesInBatch.Returns(false);
            scheduler.EnqueueCoalescedAsync<IMaterializeCollectedDataJob>(
                    Arg.Do<string>(t => target = t), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
                .Returns("job");
            await MaterializationTargets.EnqueueOfInstancesAsync(
                scheduler,
                [
                    new MaterializationTarget(
                        int.MaxValue, int.MaxValue, long.MaxValue, long.MaxValue, 209912, new DateOnly(2099, 12, 1), new DateOnly(2099, 12, 31),
                        "UTC", PeriodState.Open, int.MaxValue, HasBindings: true),
                ],
                CancellationToken.None);

            var id = await new QuartzJobScheduler(factory)
                .EnqueueCoalescedAsync<IMaterializeCollectedDataJob>(target!, new { n = 1 }, CancellationToken.None);

            Assert.True(id.Length <= JobProgress.MaxJobIdLength, $"{id.Length}: {id}");
        }
        finally
        {
            await quartz.Shutdown(waitForJobsToComplete: false);
        }
    }
}
