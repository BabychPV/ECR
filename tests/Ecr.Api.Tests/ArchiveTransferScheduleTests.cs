// tests/Ecr.Api.Tests/ArchiveTransferScheduleTests.cs
using Ecr.Api.Startup;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using NSubstitute;
using Quartz;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P7a): розклад нічного диригента перенесення — рішення власника П3: 03:45 оголошення,
/// 04:00 пауза, очікування задач до 04:30; ставиться диригент, а не <see cref="ArchiveJob"/> одного проєкту.
/// </summary>
/// <remarks>
/// Мутації (локально, 15.12): cron 02:45 — червоний «О_03_45…»; <c>AnnounceLead</c> 10 хв — той самий; розклад
/// <c>ArchiveJob</c> замість диригента — червоний «Ставиться_диригент…».
/// </remarks>
[Trait("Requirement", "project-window")]
public sealed class ArchiveTransferScheduleTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Ставиться_диригент_а_не_перенесення_одного_проєкту()
    {
        var scheduler = Substitute.For<IBackgroundJobScheduler>();

        await RecurringScheduleService.ScheduleArchiveTransferAsync(scheduler, CancellationToken.None);

        await scheduler.Received(1).ScheduleAsync<ArchiveTransferJob>(
            RecurringScheduleService.ArchiveTransferCron, null, Arg.Any<CancellationToken>());
        await scheduler.DidNotReceive().ScheduleAsync<ArchiveJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void О_03_45_оголошення_04_00_пауза_до_04_30_очікування_після_нічних_перевірок()
    {
        var day = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
        var announce = new CronExpression(RecurringScheduleService.ArchiveTransferCron) { TimeZone = TimeZoneInfo.Utc }
            .GetTimeAfter(day)!.Value.TimeOfDay;
        var checks = new CronExpression(RecurringScheduleService.NightlyCron) { TimeZone = TimeZoneInfo.Utc }
            .GetTimeAfter(day)!.Value.TimeOfDay;
        var timing = ArchiveTransferTiming.Default;

        Assert.Equal(new TimeSpan(3, 45, 0), announce);
        Assert.Equal(new TimeSpan(4, 0, 0), announce + timing.AnnounceLead);
        Assert.Equal(new TimeSpan(4, 30, 0), announce + timing.AnnounceLead + timing.DrainTimeout);
        Assert.True(checks < announce);
        Assert.True(timing.PollInterval < timing.DrainTimeout);
    }
}
