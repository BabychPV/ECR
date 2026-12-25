// tests/Ecr.Infrastructure.Tests/Jobs/NotificationJobManyFailuresTests.cs
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Notifications;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The digest of failures goes to channels by the kind of the event: a failed collection to one, a failed job to another. Many failures
/// of the first kind must not take away the message about the second.
/// </summary>
/// <remarks>
/// The database is shared by the collection and the digest has no upper bound of time, so the class has a year no other class uses
/// (2061) and removes everything it wrote.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class NotificationJobManyFailuresTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2061, 5, 6, 3, 0, 0, DateTimeKind.Utc);

    /// <summary>Control, green today: one failure of each kind, each channel gets its own.</summary>
    [Fact]
    public async Task One_failed_collection_and_one_failed_job_reach_their_channels()
    {
        var (collections, jobs, tag) = await RunAsync(failedCollections: 1);

        Assert.Single(collections);
        var message = Assert.Single(jobs);
        Assert.Contains($"recalc-{tag}", message.Body, StringComparison.Ordinal);
    }

    /// <summary>
    /// Red before the fix: the digest keeps the first <see cref="NotificationJob.MaxDigestItems"/> failures of all kinds together,
    /// collections first, and only then divides them between the channels.
    /// </summary>
    [Fact]
    public async Task A_failed_job_reaches_its_channel_when_more_collections_failed_than_the_digest_holds()
    {
        var (collections, jobs, tag) = await RunAsync(failedCollections: NotificationJob.MaxDigestItems + 1);

        Assert.Single(collections);
        Assert.True(
            jobs.Count == 1 && jobs[0].Body.Contains($"recalc-{tag}", StringComparison.Ordinal),
            $"The channel for failed jobs got {jobs.Count} messages about the failed recalculation: {NotificationJob.MaxDigestItems + 1} "
            + "failed collections took all places of the digest.");
    }

    /// <summary>Red before the fix: nothing says that the list is shortened, and the subject counts only the shown ones.</summary>
    [Fact]
    public async Task Failures_without_a_line_of_their_own_are_counted_for_the_person()
    {
        var (collections, _, _) = await RunAsync(failedCollections: NotificationJob.MaxDigestItems + 1);

        // One place of the digest is for the failed recalculation.
        var message = Assert.Single(collections);
        Assert.Contains("[collection] and 2 more of this kind.", message.Body, StringComparison.Ordinal);
        Assert.Contains($"{NotificationJob.MaxDigestItems + 1}", message.Subject, StringComparison.Ordinal);
    }

    /// <summary>Red before the fix: 101 newer recalculations take the whole list of failed jobs, and the export has a channel of its own.</summary>
    [Fact]
    public async Task A_failed_export_reaches_its_channel_when_many_recalculations_failed()
    {
        var (_, jobs, tag) = await RunAsync(failedCollections: 0, (db, _, mark) =>
        {
            for (var i = 0; i < NotificationJob.MaxDigestItems; i++)
            {
                db.JobProgresses.Add(FailedJob($"many-{i}-{mark}", typeof(IRecalculationJob), Now.AddMinutes(-4)));
            }

            db.JobProgresses.Add(FailedJob($"export-{mark}", typeof(IExcelExportJob), Now.AddMinutes(-30)));
        });

        Assert.Contains($"export-{tag}", Assert.Single(_exports).Body, StringComparison.Ordinal);
        Assert.Contains("[recalculation] and 2 more of this kind.", Assert.Single(jobs).Body, StringComparison.Ordinal);
    }

    /// <summary>Red before the fix: the refused sign-in is older than 101 other failures of the same channel, so it has no line.</summary>
    [Fact]
    public async Task A_refused_sign_in_is_named_among_many_other_failures_of_collection()
    {
        var (collections, _, tag) = await RunAsync(failedCollections: NotificationJob.MaxDigestItems + 1, (db, entityId, mark) =>
        {
            var at = Now.AddHours(-10);
            var run = new CollectionRun(entityId, at.AddMinutes(-1), at, false, null, at);
            run.Complete("Failed", 0, at, CollectionFailure.AuthenticationRefused($"STACK-{mark}"));
            db.CollectionRuns.Add(run);
        });

        Assert.Contains($"[{NotificationJob.AuthenticationKind}] MANY-{tag}", Assert.Single(collections).Body, StringComparison.Ordinal);
    }

    /// <summary>Red before the fix: 101 newer warnings take the list, and a channel for errors only hears nothing.</summary>
    [Fact]
    public async Task An_error_of_coverage_is_named_among_many_warnings()
    {
        var (collections, _, _) = await RunAsync(failedCollections: 0, (db, entityId, _) =>
        {
            for (var i = 0; i <= NotificationJob.MaxDigestItems; i++)
            {
                db.CollectionCoverages.Add(CollectionCoverage.Skipped(
                    entityId, ((1900 + i) * 100) + 1, CollectionCoverage.SkippedPeriodClosed, "closed", Now.AddMinutes(-10)));
            }

            db.CollectionCoverages.Add(CollectionCoverage.Skipped(
                entityId, 206104, CollectionCoverage.SkippedPointCeiling, "ceiling", Now.AddMinutes(-30)));
        });

        Assert.Contains(CollectionCoverage.SkippedPointCeiling, Assert.Single(collections).Body, StringComparison.Ordinal);
    }

    /// <summary>
    /// 101 errors and 5 warnings of coverage: of the failures without a line of their own a channel is told as many as it would get. One
    /// error has no place beside the failed recalculation, one is over the limit of the read.
    /// </summary>
    /// <remarks>Red before the fix for the channel that takes errors only: "and 7 more".</remarks>
    [Theory]
    [InlineData(NotificationSeverity.Error, 2)]
    [InlineData(NotificationSeverity.Info, 7)]
    public async Task A_channel_is_told_of_as_many_unnamed_failures_as_it_takes(NotificationSeverity from, int more)
    {
        var (collections, _, _) = await RunAsync(failedCollections: 0, (db, entityId, _) =>
        {
            AddCoverage(db, entityId, 1900, NotificationJob.MaxDigestItems + 1, CollectionCoverage.SkippedPointCeiling);
            AddCoverage(db, entityId, 2100, 5, CollectionCoverage.SkippedPeriodClosed);
        }, from: from);

        var message = Assert.Single(collections);
        Assert.Contains($"[coverage] and {more} more of this kind.", message.Body, StringComparison.Ordinal);
        Assert.Contains($"{NotificationJob.MaxDigestItems - 1 + more}", message.Subject, StringComparison.Ordinal);
    }

    /// <summary>One error among a few warnings: a channel for errors only is told of the error alone, by name and by number.</summary>
    /// <remarks>Red before the fix: the message is made for the most serious line and carries all the others too.</remarks>
    [Fact]
    public async Task A_channel_for_errors_only_is_not_told_of_warnings()
    {
        var (collections, _, _) = await RunAsync(failedCollections: 0, (db, entityId, _) =>
        {
            AddCoverage(db, entityId, 1900, 1, CollectionCoverage.SkippedPointCeiling);
            AddCoverage(db, entityId, 2100, 3, CollectionCoverage.SkippedPeriodClosed);
        }, from: NotificationSeverity.Error);

        var message = Assert.Single(collections);
        Assert.Contains(CollectionCoverage.SkippedPointCeiling, message.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(CollectionCoverage.SkippedPeriodClosed, message.Body, StringComparison.Ordinal);
    }

    /// <summary>Control, green before the fix too: the failures that were only counted do not come again an hour later.</summary>
    [Fact]
    public async Task The_next_run_does_not_send_the_same_failures_again()
    {
        var (collections, jobs, _) = await RunAsync(failedCollections: NotificationJob.MaxDigestItems + 1, runs: 2);

        Assert.Single(collections);
        Assert.Single(jobs);
    }

    /// <summary>
    /// The same source goes on failing: ten minutes later there are seven more failures without a line of their own, and it is still the
    /// same event. Many times more failures are another one.
    /// </summary>
    /// <remarks>Red before the fix with 137 failures: the exact number of the unnamed ones was a part of the event, so it was told again.</remarks>
    [Theory]
    [InlineData(137, 1)]
    [InlineData(330, 2)]
    public async Task The_same_failures_in_another_number_are_told_once_within_half_an_hour(int failedLater, int messages)
    {
        var (collections, _, _) = await RunAsync(
            failedCollections: 130, runs: 2, step: TimeSpan.FromMinutes(10), later: (db, entityId, tag) => AddFailed(
                db, entityId, tag, failedLater, first: Now.AddMinutes(8)));

        Assert.True(collections.Count == messages, $"130 failures, then {failedLater}: {collections.Count} messages, expected {messages}.");
    }

    private readonly List<NotificationMessage> _exports = [];

    /// <summary>Failed collections of one source, a second apart, the latest one at <paramref name="first"/>.</summary>
    private static void AddFailed(EcrDbContext db, int entityId, string tag, int count, DateTime first)
    {
        for (var i = 0; i < count; i++)
        {
            var at = first.AddSeconds(-i);
            var run = new CollectionRun(entityId, at.AddMinutes(-1), at, false, null, at);
            run.Complete("Failed", 0, at, $"boom-{tag}");
            db.CollectionRuns.Add(run);
        }
    }

    /// <summary>Records of coverage with one status, each in a month of its own.</summary>
    private static void AddCoverage(EcrDbContext db, int entityId, int fromYear, int count, string status)
    {
        for (var i = 0; i < count; i++)
        {
            db.CollectionCoverages.Add(CollectionCoverage.Skipped(entityId, ((fromYear + i) * 100) + 1, status, "said", Now.AddMinutes(-10)));
        }
    }

    private static JobProgress FailedJob(string id, Type job, DateTime at)
    {
        var failed = new JobProgress(id, job.FullName!, at.AddMinutes(-1));
        failed.Finish("Failed", "Failure.", at);
        return failed;
    }

    /// <summary>The digest over the failures; the messages of the channel for collections and of the channel for jobs.</summary>
    private async Task<(IReadOnlyList<NotificationMessage> Collections, IReadOnlyList<NotificationMessage> Jobs, string Tag)> RunAsync(
        int failedCollections, Action<EcrDbContext, int, string>? alsoFailed = null, int runs = 1, TimeSpan? step = null,
        Action<EcrDbContext, int, string>? later = null, NotificationSeverity from = NotificationSeverity.Info)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var entityCode = $"MANY-{tag}";
        int entityId;

        await using (var setup = CreateContext())
        {
            // Without earlier runs of the digest its window is the day before Now.
            await setup.MaintenanceRuns.Where(r => r.JobCode == NotificationJob.Code).ExecuteDeleteAsync();

            var source = new DataSource(
                EcrCode.Create($"MANYS{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Many failures" }),
                ExternalTransport.PiWebApi, "https://example.test", "secret");
            source.Deactivate();
            setup.DataSources.Add(source);
            await setup.SaveChangesAsync();

            var entity = new SourceEntity(source.Id, entityCode, RegistrySourceKind.External);
            entity.Deactivate();
            setup.SourceEntities.Add(entity);
            await setup.SaveChangesAsync();
            entityId = entity.Id;

            for (var i = 0; i < failedCollections; i++)
            {
                var at = Now.AddMinutes(-10 - i);
                var run = new CollectionRun(entityId, at.AddMinutes(-1), at, false, null, at);
                run.Complete("Failed", 0, at, $"boom-{tag}");
                setup.CollectionRuns.Add(run);
            }

            var failed = new JobProgress($"recalc-{tag}", typeof(IRecalculationJob).FullName!, Now.AddMinutes(-10));
            failed.Finish("Failed", $"Failure {tag}.", Now.AddMinutes(-5));
            setup.JobProgresses.Add(failed);
            alsoFailed?.Invoke(setup, entityId, tag);
            await setup.SaveChangesAsync();
        }

        try
        {
            var collectionChannel = Channel(1, $"collections-{tag}");
            var jobChannel = Channel(2, $"jobs-{tag}");
            var exportChannel = Channel(3, $"exports-{tag}");
            var store = Substitute.For<INotificationDispatchStore>();
            store.GetPlanAsync(Arg.Any<CancellationToken>()).Returns(new NotificationDispatchPlan(
                $"many-{tag}",
                [collectionChannel, jobChannel, exportChannel],
                [
                    new NotificationRule(NotificationEventKind.CollectionFailed, collectionChannel.Id, from),
                    new NotificationRule(NotificationEventKind.JobFailed, jobChannel.Id, NotificationSeverity.Info),
                    new NotificationRule(NotificationEventKind.ExportFailed, exportChannel.Id, NotificationSeverity.Info),
                ]));

            // What was sent is remembered, as the journal of deliveries does.
            var delivered = new List<NotificationDelivery>();
            store.AppendDeliveryAsync(Arg.Do<NotificationDelivery>(delivered.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            store.WasSentSinceAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(call => delivered.Exists(d =>
                    d.ChannelId == call.ArgAt<int>(0) && d.EventKey == call.ArgAt<string>(1) && d.At >= call.ArgAt<DateTime>(2)
                    && d.Status == NotificationDeliveryStatus.Sent));

            var sent = new List<(int ChannelId, NotificationMessage Message)>();
            var channelSender = Substitute.For<INotificationChannelSender>();
            channelSender.Kind.Returns(NotificationChannelKind.Smtp);
            channelSender.SendAsync(Arg.Any<NotificationChannel>(), Arg.Any<NotificationMessage>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    sent.Add((call.ArgAt<NotificationChannel>(0).Id, call.ArgAt<NotificationMessage>(1)));
                    return Task.CompletedTask;
                });

            var mail = Substitute.For<INotificationSender>();
            mail.IsConfigured.Returns(false);

            for (var i = 0; i < runs; i++)
            {
                var clock = new TestClock(Now.Add(i * (step ?? TimeSpan.FromHours(1))));
                await using var db = CreateContext();
                if (i > 0 && later is not null)
                {
                    later(db, entityId, tag);
                    await db.SaveChangesAsync();
                }

                await new NotificationJob(
                        db, clock, new OutboxDispatcher(db, clock, mail),
                        new NotificationDispatcher(store, [channelSender], clock),
                        Substitute.For<IUiStringCatalog>())
                    .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
            }

            _exports.AddRange(sent.Where(s => s.ChannelId == exportChannel.Id).Select(s => s.Message));
            return (
                [.. sent.Where(s => s.ChannelId == collectionChannel.Id).Select(s => s.Message)],
                [.. sent.Where(s => s.ChannelId == jobChannel.Id).Select(s => s.Message)],
                tag);
        }
        finally
        {
            await using var cleanup = CreateContext();
            await cleanup.MaintenanceRuns.Where(r => r.JobCode == NotificationJob.Code).ExecuteDeleteAsync();
            await cleanup.CollectionRuns.Where(r => r.SourceEntityId == entityId).ExecuteDeleteAsync();
            await cleanup.CollectionCoverages.Where(c => c.SourceEntityId == entityId).ExecuteDeleteAsync();
            await cleanup.JobProgresses.Where(p => p.JobId.EndsWith(tag)).ExecuteDeleteAsync();
            await cleanup.NotificationOutbox.Where(n => n.Body.Contains(tag)).ExecuteDeleteAsync();
        }
    }

    /// <summary>The database gives the number of a channel; without it here both would be 0 and one rule would match both.</summary>
    private static NotificationChannel Channel(int id, string name)
    {
        var channel = new NotificationChannel(NotificationChannelKind.Smtp, name, "{}", Now, null);
        typeof(NotificationChannel).GetProperty(nameof(NotificationChannel.Id))!.SetValue(channel, id);
        return channel;
    }

    private EcrDbContext CreateContext() => sql.CreateContext();
}
