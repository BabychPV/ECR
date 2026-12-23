// tests/Ecr.Api.Tests/CollectionScheduleStartupTests.cs
using Ecr.Api.Startup;
using Ecr.Application.Integration;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Logging;
using Quartz;
using Quartz.Impl.Matchers;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Постановка розкладів збору на старті (ФВ-14.3): описка в одному cron не
/// валить застосунок, а стеля переліку не мовчить.
/// </summary>
/// <remarks>
/// ⚠ Планувальник — справжній Quartz у пам'яті, не запущений; бази не треба:
/// <c>ApplyCollectionSchedulesAsync</c> приймає вже прочитані розклади.
/// Колекція <c>SqlServer</c> — не заради бази, а щоб жоден тестовий хост не
/// перев'язав статичний журнал Quartz посеред тесту (див. <see cref="StandaloneQuartz"/>).
/// </remarks>
[Collection("SqlServer")]
public sealed class CollectionScheduleStartupTests
{
    private const string Hourly = "0 5 * * * ?";

    private static readonly DateTime Now = new(2026, 9, 20, 8, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlySet<int> NoLocal = new HashSet<int>();

    private static async Task<(QuartzJobScheduler Jobs, IScheduler Quartz)> SchedulerAsync()
    {
        var factory = StandaloneQuartz.Factory("ecr-tests");

        return (new QuartzJobScheduler(factory), await factory.GetScheduler().ConfigureAwait(false));
    }

    private static async Task<int> JobCountAsync(IScheduler quartz)
        => (await quartz.GetJobKeys(GroupMatcher<JobKey>.AnyGroup())).Count;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Невалідний_cron_одного_розкладу_не_валить_старт_і_решта_ставляться()
    {
        var (jobs, quartz) = await SchedulerAsync();
        var logger = new RecordingLogger<RecurringScheduleService>();

        var broken = new CollectionSchedule(7, "15 2 * * *");
        var repaired = new CollectionSchedule(8, Hourly);
        repaired.MarkInvalid("stale error from the previous start", Now.AddDays(-1));

        var applied = await RecurringScheduleService.ApplyCollectionSchedulesAsync(
            [broken, repaired], NoLocal, jobs, new CollectionScheduleApplier(jobs), logger, Now, CancellationToken.None);

        Assert.Equal(1, applied);

        // Пропущений розклад несе причину на собі — її покаже API, не лише журнал.
        Assert.False(string.IsNullOrWhiteSpace(broken.LastError));
        Assert.Equal(Now, broken.LastErrorAt);

        // Поставлений — чистий, хоч би що лишилося з минулого старту.
        Assert.Null(repaired.LastError);
        Assert.Null(repaired.LastErrorAt);
        Assert.Equal(1, await JobCountAsync(quartz));

        // Оператор має побачити, ЯКИЙ розклад пропущено і чому.
        var error = Assert.Single(logger.OfLevel(LogLevel.Error));
        Assert.Contains("7", error.Message, StringComparison.Ordinal);
        Assert.Contains("15 2 * * *", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every schedule that is switched on runs. The start used to take the first thousand and say so only in the log, while
    /// the screen showed the others as switched on.
    /// </summary>
    [Theory]
    [InlineData(999)]
    [InlineData(1001)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Every_schedule_that_is_switched_on_is_set(int count)
    {
        var (jobs, quartz) = await SchedulerAsync();
        var logger = new RecordingLogger<RecurringScheduleService>();
        var schedules = Enumerable.Range(1, count).Select(i => new CollectionSchedule(i, Hourly)).ToList();

        var applied = await RecurringScheduleService.ApplyCollectionSchedulesAsync(
            schedules, NoLocal, jobs, new CollectionScheduleApplier(jobs), logger, Now, CancellationToken.None);

        Assert.Equal(count, applied);
        Assert.Equal(count, await JobCountAsync(quartz));
        Assert.Empty(logger.OfLevel(LogLevel.Warning));
    }

    /// <remarks>
    /// Мутаційний доказ: прибрати пропуск у <c>ApplyCollectionSchedulesAsync</c>
    /// (гілку <c>localSourceEntityIds.Contains</c>) → тест червоний (2 задачі в
    /// планувальнику, <c>LastError</c> порожній, жодного Warning).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-12.8")]
    public async Task ФВ_12_8_увімкнений_розклад_власної_форми_на_старті_не_ставиться_і_несе_причину()
    {
        var (jobs, quartz) = await SchedulerAsync();
        var logger = new RecordingLogger<RecurringScheduleService>();

        var local = new CollectionSchedule(7, Hourly);
        var external = new CollectionSchedule(8, Hourly);

        var applied = await RecurringScheduleService.ApplyCollectionSchedulesAsync(
            [local, external], new HashSet<int> { 7 }, jobs, new CollectionScheduleApplier(jobs), logger, Now,
            CancellationToken.None);

        // Контроль: External ставиться; власна форма — ні.
        Assert.Equal(1, applied);
        Assert.Equal(1, await JobCountAsync(quartz));
        Assert.Null(external.LastError);

        // Причина видима на вкладці розкладу, а розклад не вимкнено автоматично.
        Assert.Equal(RecurringScheduleService.LocalEntityScheduleSkipped, local.LastError);
        Assert.Contains("ФВ-12.8", local.LastError, StringComparison.Ordinal);
        Assert.Equal(Now, local.LastErrorAt);
        Assert.True(local.IsEnabled);

        // Оператор бачить, яку сутність пропущено.
        var warning = Assert.Single(logger.OfLevel(LogLevel.Warning));
        Assert.Contains("7", warning.Message, StringComparison.Ordinal);
        Assert.Contains("ФВ-12.8", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Вимкнений_розклад_знімається_а_новий_cron_замінює_старий()
    {
        var (jobs, quartz) = await SchedulerAsync();
        var applier = new CollectionScheduleApplier(jobs);
        var schedule = new CollectionSchedule(7, Hourly);

        await applier.ApplyAsync(schedule, CancellationToken.None);

        schedule.Reschedule(RecurringScheduleService.NightlyCron);
        await applier.ApplyAsync(schedule, CancellationToken.None);

        var triggerKey = Assert.Single(await quartz.GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup()));
        var trigger = Assert.IsAssignableFrom<ICronTrigger>(await quartz.GetTrigger(triggerKey));
        Assert.Equal(RecurringScheduleService.NightlyCron, trigger.CronExpressionString);

        schedule.Disable();
        await applier.ApplyAsync(schedule, CancellationToken.None);
        Assert.Equal(0, await JobCountAsync(quartz));

        schedule.Enable();
        await applier.ApplyAsync(schedule, CancellationToken.None);
        Assert.Equal(1, await JobCountAsync(quartz));
    }
}
