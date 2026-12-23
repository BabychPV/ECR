// tests/Ecr.Api.Tests/Startup/NightlyCatchUpTests.cs
using Ecr.Api.Startup;
using Ecr.Application.Health.JobWindows;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Наздоганяння нічних задач на старті (<see cref="NightlyCatchUp"/>).
/// </summary>
/// <remarks>
/// ⛔ Аудит live 12.11: у <c>itg.MaintenanceRun</c> немає жодної нічної задачі за 15, 17, 20, 23, 25, 31.10, 01.11
/// і 12.11 — застосунок не працював о 02:15, а cron пропущеного тику не повторює. Мутаційні докази: прибрати
/// постановку в <c>EnqueueMissedAsync</c> (або порівняння з <see cref="NightlyCatchUp.MaxAge"/>) — перший тест
/// червоніє; ставити й задачу без жодної відмітки — третій.
/// </remarks>
public sealed class NightlyCatchUpTests
{
    /// <summary>Night by the built-in window (02:15-05:00) in <see cref="TimeZoneInfo.Utc"/>.</summary>
    private static readonly DateTime Now = new(2026, 11, 12, 3, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Задача_остання_відмітка_якої_старша_за_добу_ставиться_в_чергу_одразу()
    {
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var lastRuns = new Dictionary<string, DateTime>(StringComparer.Ordinal)
        {
            // 12.11 00:15 пропущено: остання перевірка — 11.11 00:15, тобто 26 год 45 хв тому.
            [ConsistencyCheckJob.Code] = new(2026, 11, 11, 0, 15, 0, DateTimeKind.Utc),
            // Свіжа — не чіпаємо.
            [SupersededResultsSweepJob.Code] = Now.AddHours(-2),
        };

        var missed = await NightlyCatchUp.EnqueueMissedAsync(lastRuns, scheduler, Now, CancellationToken.None, zone: TimeZoneInfo.Utc);

        Assert.Equal([ConsistencyCheckJob.Code], missed);
        await scheduler.Received(1).EnqueueCoalescedAsync<ConsistencyCheckJob>(
            "nightly-catch-up", null, Arg.Any<CancellationToken>());
        await scheduler.DidNotReceive().EnqueueCoalescedAsync<SupersededResultsSweepJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    /// <summary>
    /// fx-calc-purge-schedule (live 17.12): служба піднялась УСЕРЕДИНІ нічного вікна прибирання, а тік вікна вже минув —
    /// прибирання ставиться одразу, навіть якщо попередній прохід був менше доби тому (інакше ніч пропадає до наступного
    /// тіку чи наступної ночі). Мутація: прибрати гілку «у вікні» — тест червоніє.
    /// </summary>
    [Fact]
    public async Task Старт_у_нічному_вікні_ставить_прибирання_навіть_зі_свіжою_відміткою()
    {
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var purge = SupersededPurgeOptions.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SupersededPurgeOptions.NightWindowKey] = "22:00-02:00" })
            .Build());
        var inWindow = new DateTime(2026, 12, 17, 23, 40, 0, DateTimeKind.Utc);
        var lastRuns = new Dictionary<string, DateTime>(StringComparer.Ordinal)
        {
            [SupersededResultsSweepJob.Code] = inWindow.AddHours(-20),
        };

        var missed = await NightlyCatchUp.EnqueueMissedAsync(
            lastRuns, scheduler, inWindow, CancellationToken.None, purge, TimeZoneInfo.Utc);

        Assert.Equal([SupersededResultsSweepJob.Code], missed);
        await scheduler.Received(1).EnqueueCoalescedAsync<SupersededResultsSweepJob>(
            "nightly-catch-up", null, Arg.Any<CancellationToken>());

        // Поза вікном зі свіжою відміткою — не ставиться (наступний тік вікна зробить прохід).
        var outside = Substitute.For<IBackgroundJobScheduler>();
        Assert.Empty(await NightlyCatchUp.EnqueueMissedAsync(
            lastRuns, outside, inWindow.AddHours(4), CancellationToken.None, purge, TimeZoneInfo.Utc));
    }

    [Fact]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    public async Task Daytime_restart_with_an_old_check_does_not_start_it_and_the_light_jobs_still_catch_up()
    {
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var day = new DateTime(2026, 11, 12, 13, 0, 0, DateTimeKind.Utc);
        var lastRuns = NightlyCatchUp.Codes.ToDictionary(code => code, _ => day.AddDays(-3), StringComparer.Ordinal);

        var missed = await NightlyCatchUp.EnqueueMissedAsync(lastRuns, scheduler, day, CancellationToken.None, Night("02:15-05:00"), TimeZoneInfo.Utc);

        Assert.Equal(NightlyCatchUp.Codes.Where(code => code != ConsistencyCheckJob.Code), missed);
        await scheduler.DidNotReceive().EnqueueCoalescedAsync<ConsistencyCheckJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    [Fact]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    public async Task Night_restart_starts_an_old_check_once()
    {
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var lastRuns = new Dictionary<string, DateTime>(StringComparer.Ordinal) { [ConsistencyCheckJob.Code] = Now.AddDays(-3) };

        Assert.Equal(
            [ConsistencyCheckJob.Code],
            await NightlyCatchUp.EnqueueMissedAsync(lastRuns, scheduler, Now, CancellationToken.None, Night("02:15-05:00"), TimeZoneInfo.Utc));

        // The run is in the journal from its first second: a second instance or another restart the same night adds nothing.
        // Two instances that start together share one coalescing key.
        lastRuns[ConsistencyCheckJob.Code] = Now.AddSeconds(5);
        Assert.Empty(await NightlyCatchUp.EnqueueMissedAsync(
            lastRuns, scheduler, Now.AddMinutes(40), CancellationToken.None, Night("02:15-05:00"), TimeZoneInfo.Utc));
        await scheduler.Received(1).EnqueueCoalescedAsync<ConsistencyCheckJob>("nightly-catch-up", null, Arg.Any<CancellationToken>());
    }

    /// <summary>The window is local time of the server: across midnight, in another zone, on the nights the clock is moved.</summary>
    [Theory]
    [InlineData("22:00-02:00", "UTC", "2026-11-12T23:40:00Z", true)]
    [InlineData("22:00-02:00", "UTC", "2026-11-12T00:30:00Z", true)]
    [InlineData("22:00-02:00", "UTC", "2026-11-12T02:00:00Z", false)]
    [InlineData("22:00-02:00", "UTC", "2026-11-12T12:00:00Z", false)]
    [InlineData("02:15-05:00", "Asia/Tashkent", "2026-11-11T21:30:00Z", true)]
    [InlineData("02:15-05:00", "Asia/Tashkent", "2026-11-12T02:30:00Z", false)]
    // Spring forward (29.03, 02:00 -> 03:00): 01:59 is not night yet, 03:00 is.
    [InlineData("02:15-05:00", "Europe/Berlin", "2026-03-29T00:59:00Z", false)]
    [InlineData("02:15-05:00", "Europe/Berlin", "2026-03-29T01:00:00Z", true)]
    [InlineData("02:15-05:00", "Europe/Berlin", "2026-03-29T03:00:00Z", false)]
    // Fall back (25.10, 03:00 -> 02:00): 02:30 comes twice, both are night; the window ends at 05:00 winter time.
    [InlineData("02:15-05:00", "Europe/Berlin", "2026-10-25T00:30:00Z", true)]
    [InlineData("02:15-05:00", "Europe/Berlin", "2026-10-25T01:30:00Z", true)]
    [InlineData("02:15-05:00", "Europe/Berlin", "2026-10-25T03:59:00Z", true)]
    [InlineData("02:15-05:00", "Europe/Berlin", "2026-10-25T04:00:00Z", false)]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    public async Task Old_check_starts_only_inside_the_night_window(string window, string zone, string at, bool started)
    {
        var now = DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;
        var lastRuns = new Dictionary<string, DateTime>(StringComparer.Ordinal) { [ConsistencyCheckJob.Code] = now.AddDays(-3) };

        var missed = await NightlyCatchUp.EnqueueMissedAsync(
            lastRuns, Substitute.For<IBackgroundJobScheduler>(), now, CancellationToken.None, Night(window),
            TimeZoneInfo.FindSystemTimeZoneById(zone));

        Assert.Equal(started, missed.Contains(ConsistencyCheckJob.Code));
    }

    /// <summary>The schedule still comes this night: the check runs once, by the schedule. After it, or outside the window - by the catch-up.</summary>
    [Theory]
    [InlineData("03:30", false)]
    [InlineData("02:15", true)]
    [InlineData("06:00", true)]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    public async Task Night_restart_before_the_scheduled_time_leaves_the_check_to_the_schedule(string time, bool started)
    {
        var lastRuns = new Dictionary<string, DateTime>(StringComparer.Ordinal) { [ConsistencyCheckJob.Code] = Now.AddDays(-3) };

        var missed = await NightlyCatchUp.EnqueueMissedAsync(
            lastRuns, Substitute.For<IBackgroundJobScheduler>(), Now, CancellationToken.None, Night("02:15-05:00"), TimeZoneInfo.Utc,
            JobWindow.Parse(JobWindowKind.DailyAt, time));

        Assert.Equal(started, missed.Contains(ConsistencyCheckJob.Code));
    }

    /// <summary>The window set on the screen wins over the configuration, for the catch-up as for the cleanup job.</summary>
    [Fact]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    public async Task Night_window_set_on_the_screen_is_the_one_in_force()
    {
        var night = await Night("02:15-05:00").WithLiveWindowAsync(new ScreenWindow("22:00-01:00"), CancellationToken.None);

        Assert.False(night.InNightWindowAt(Now, TimeZoneInfo.Utc));
        Assert.True(night.InNightWindowAt(Now.AddHours(-3), TimeZoneInfo.Utc));
    }

    /// <summary>Job times with one value set on the screen for every job.</summary>
    private sealed class ScreenWindow(string value) : IJobWindowSettings
    {
        public ValueTask<EffectiveJobWindow> GetAsync(JobWindowDefinition definition, CancellationToken ct)
            => ValueTask.FromResult(JobWindowCatalog.Resolve(definition, value, ConfiguredValue(definition)));

        public string? ConfiguredValue(JobWindowDefinition definition) => null;

        public string? ConfiguredDeploymentWindows() => null;

        public void Invalidate()
        {
        }
    }

    private static SupersededPurgeOptions Night(string window)
        => SupersededPurgeOptions.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SupersededPurgeOptions.NightWindowKey] = window })
            .Build());

    [Fact]
    public async Task Прибирання_ставиться_раніше_за_перевірку_узгодженості()
    {
        // ⚠ Порядок постановки: прибирання першим, перевірка — останньою (межа NON_CURRENT_RUN_ROWS спирається на
        // старт останнього успішного прибирання).
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var stale = Now.AddDays(-3);
        var lastRuns = NightlyCatchUp.Codes.ToDictionary(code => code, _ => stale, StringComparer.Ordinal);

        var missed = await NightlyCatchUp.EnqueueMissedAsync(lastRuns, scheduler, Now, CancellationToken.None, zone: TimeZoneInfo.Utc);

        Assert.Equal(NightlyCatchUp.Codes, missed);
        Assert.Equal(SupersededResultsSweepJob.Code, missed[0]);
        Assert.Equal(ConsistencyCheckJob.Code, missed[^1]);
    }

    [Fact]
    public async Task Ідентифікатор_кожної_задачі_наздоганяння_вміщається_в_колонки_JobProgress()
    {
        // ⛔ Live 13.11 (приймання): «SubmissionSnapshotRetentionJob~nightly-catch-up:submission-snapshot-retention~<guid>»
        // = 110 символів при itg.JobProgress.JobId nvarchar(100) — SqlException, і решта переліку не ставилась.
        // Довжини — з моделі EF (не з числа в тесті): звузять колонку — тест почервоніє.
        using var db = ModelOnlyContext();
        var entity = db.Model.FindEntityType(typeof(JobProgress))!;
        var jobIdMax = entity.FindProperty(nameof(JobProgress.JobId))!.GetMaxLength()!.Value;
        var targetKeyMax = entity.FindProperty(nameof(JobProgress.TargetKey))!.GetMaxLength()!.Value;

        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var lastRuns = NightlyCatchUp.Codes.ToDictionary(code => code, _ => Now.AddDays(-3), StringComparer.Ordinal);

        await NightlyCatchUp.EnqueueMissedAsync(lastRuns, scheduler, Now, CancellationToken.None, zone: TimeZoneInfo.Utc);

        var calls = scheduler.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync))
            .Select(c => (Type: c.GetMethodInfo().GetGenericArguments()[0].Name, Key: (string)c.GetArguments()[0]!))
            .ToList();
        Assert.Equal(NightlyCatchUp.Codes.Count, calls.Count);

        foreach (var (type, key) in calls)
        {
            // Форма QuartzJobScheduler.TargetPrefixOf + Guid("N") (CoalesceAsync): {Тип}~{ціль}~{32 hex}.
            var quartzJobId = $"{type}~{key.Replace('~', '_')}~{Guid.NewGuid():N}";
            // Форма DbBackgroundJobScheduler.TargetKeyOf: {Тип}~{ціль}.
            var dbTargetKey = $"{type}~{key.Replace('~', '_')}";

            Assert.True(
                quartzJobId.Length <= jobIdMax,
                $"JobId {quartzJobId} — {quartzJobId.Length} символів, колонка JobProgress.JobId — {jobIdMax}.");
            Assert.True(
                dbTargetKey.Length <= targetKeyMax,
                $"TargetKey {dbTargetKey} — {dbTargetKey.Length} символів, колонка JobProgress.TargetKey — {targetKeyMax}.");
        }
    }

    [Fact]
    public async Task Збій_постановки_однієї_задачі_не_зупиняє_решту()
    {
        // ⛔ Live 13.11: виняток постановки SubmissionSnapshotRetentionJob обривав цикл, і перевірка узгодженості
        // (остання в переліку) не наздоганялась. Тепер решта ставиться, а збій повертається одним винятком.
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        scheduler.EnqueueCoalescedAsync<SubmissionSnapshotRetentionJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(Task.FromException<string>(new InvalidOperationException("String or binary data would be truncated")));
        var lastRuns = NightlyCatchUp.Codes.ToDictionary(code => code, _ => Now.AddDays(-3), StringComparer.Ordinal);

        var error = await Record.ExceptionAsync(
            () => NightlyCatchUp.EnqueueMissedAsync(lastRuns, scheduler, Now, CancellationToken.None, zone: TimeZoneInfo.Utc));

        await scheduler.Received(1).EnqueueCoalescedAsync<ConsistencyCheckJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        await scheduler.Received(1).EnqueueCoalescedAsync<SupersededResultsSweepJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        Assert.NotNull(error);
        Assert.Contains(SubmissionSnapshotRetentionJob.Code, error.Message, StringComparison.Ordinal);
        Assert.Contains("truncated", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Скасування_не_ковтається()
    {
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        scheduler.EnqueueCoalescedAsync<SupersededResultsSweepJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(Task.FromException<string>(new OperationCanceledException()));
        var lastRuns = NightlyCatchUp.Codes.ToDictionary(code => code, _ => Now.AddDays(-3), StringComparer.Ordinal);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => NightlyCatchUp.EnqueueMissedAsync(lastRuns, scheduler, Now, CancellationToken.None, zone: TimeZoneInfo.Utc));
        await scheduler.DidNotReceive().EnqueueCoalescedAsync<ConsistencyCheckJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    private static EcrDbContext ModelOnlyContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer("Server=(model-only-does-not-connect);Database=Ecr;Trusted_Connection=True")
            .Options);

    [Fact]
    public async Task Задача_без_жодної_відмітки_не_наздоганяється()
    {
        // Свіжа база (розгортання, стенд smoke/e2e): наздоганяти нічого — перший прохід зробить нічний cron.
        var scheduler = Substitute.For<IBackgroundJobScheduler>();

        // Навіть усередині вікна прибирання (вікно взято навколо Now).
        var purge = SupersededPurgeOptions.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SupersededPurgeOptions.NightWindowKey] = "02:00-04:00" })
            .Build());
        var missed = await NightlyCatchUp.EnqueueMissedAsync(
            new Dictionary<string, DateTime>(StringComparer.Ordinal), scheduler, Now, CancellationToken.None, purge, TimeZoneInfo.Utc);

        Assert.Empty(missed);
        Assert.Empty(scheduler.ReceivedCalls());
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Увімкнено_за_замовчуванням_і_вимикається_ключем(string? value, bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [NightlyCatchUp.EnabledKey] = value })
            .Build();

        Assert.Equal(expected, NightlyCatchUp.IsEnabled(configuration));
    }
}
