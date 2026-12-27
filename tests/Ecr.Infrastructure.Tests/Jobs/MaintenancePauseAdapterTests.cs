// tests/Ecr.Infrastructure.Tests/Jobs/MaintenancePauseAdapterTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ project-window етап 7, порція 2 (P3): ворота паузи вікна обслуговування в <see cref="QuartzJobAdapter"/> і правила
/// <see cref="MaintenancePause"/> / <see cref="MaintenanceWindowSettings"/> / <see cref="JobDeferral.ExcludePause"/> — без бази.
/// </summary>
/// <remarks>
/// Мутації (локально, по одній на правило; див. опис коміту): ворота в <c>Execute</c> прибрано — червоні «не стартує» і
/// «одна перевірка»; <c>IsExempt</c> → <c>false</c> — червоний «білий список»; зсув стелі прибрано (сирий <c>since</c>) —
/// червоний «40 хвилин паузи»; <c>IsExpiredAt</c> ігнорується — червоний «прострочений стан».
/// </remarks>
[Trait("Requirement", "project-window")]
public sealed class MaintenancePauseAdapterTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 4, 10, 0, DateTimeKind.Utc);

    private static readonly MaintenanceWindowStatus Paused = new(
        MaintenanceWindowState.Paused, 2025, Now.AddMinutes(-10), Now.AddMinutes(-10) + MaintenanceWindowSettings.DefaultLifetime);

    [Fact]
    public async Task На_паузі_задача_не_стартує_повтор_через_хвилину_спроба_та_сама_стеля_зсунута()
    {
        var since = Now.AddMinutes(-20);
        var world = new World(Paused, Now);
        var before = SystemTime.UtcNow();

        await world.ExecuteAsync<CountingJob>(attempt: 2, since: since);

        Assert.Equal(0, world.Counter.Runs);
        await world.Progress.DidNotReceiveWithAnyArgs().StartAsync(default!, default!, default, default, default, default);
        var trigger = world.SingleScheduled();
        Assert.Equal("2", trigger.JobDataMap.GetString(QuartzJobScheduler.RetryAttemptKey));
        Assert.Equal("1", trigger.JobDataMap.GetString(QuartzJobAdapter.MaintenancePausedKey));
        Assert.InRange(trigger.StartTimeUtc, before.AddMinutes(1).AddSeconds(-1), SystemTime.UtcNow().AddMinutes(1));
        Assert.Equal(Ticks(since.AddMinutes(1)), trigger.JobDataMap.GetString(JobDeferral.QuartzSinceKey));
    }

    [Fact]
    public async Task Білий_список_виконується_на_паузі()
    {
        var world = new World(Paused, Now);

        await world.ExecuteAsync<ExemptCountingJob>(attempt: 0, since: null);

        Assert.Equal(1, world.Counter.Runs);
        Assert.Empty(world.ScheduledTriggers());
    }

    [Theory]
    [InlineData("announced")]
    [InlineData("expired")]
    [InlineData("absent")]
    public async Task Без_чинної_паузи_задача_виконується(string kind)
    {
        var status = kind switch
        {
            "announced" => Paused with { State = MaintenanceWindowState.Announced },
            "expired" => Paused with { ExpiresAtUtc = Now },
            _ => null,
        };
        var world = new World(status, Now);

        await world.ExecuteAsync<CountingJob>(attempt: 0, since: null);

        Assert.Equal(1, world.Counter.Runs);
        Assert.Empty(world.ScheduledTriggers());
    }

    [Fact]
    public async Task Одна_перевірка_на_задачу_тик_при_наявному_триґері_паузи_пропускається()
    {
        var world = new World(Paused, Now);
        var waiting = Substitute.For<ITrigger>();
        waiting.Key.Returns(new TriggerKey("already-paused"));
        waiting.JobDataMap.Returns(new JobDataMap { { QuartzJobAdapter.MaintenancePausedKey, "1" } });
        world.Waiting.Add(waiting);

        await world.ExecuteAsync<CountingJob>(attempt: 0, since: null);

        Assert.Equal(0, world.Counter.Runs);
        Assert.Empty(world.ScheduledTriggers());
    }

    [Fact]
    public async Task Сорок_хвилин_паузи_не_вичерпують_стелю_відкладень()
    {
        // Задача відкладалась за локом 20 хв до паузи; 40 перевірок паузи по хвилині; після паузи лок і далі зайнятий.
        var clock = new TestClock(Now);
        string? since = Ticks(Now.AddMinutes(-20));
        var attempt = "0";
        for (var i = 0; i < 40; i++)
        {
            var world = new World(Paused, clock);
            await world.ExecuteAsync<DeferringJob>(int.Parse(attempt, CultureInfo.InvariantCulture), Parse(since), paused: i > 0);
            var trigger = world.SingleScheduled();
            since = trigger.JobDataMap.GetString(JobDeferral.QuartzSinceKey);
            attempt = trigger.JobDataMap.GetString(QuartzJobScheduler.RetryAttemptKey)!;
            clock.Advance(MaintenancePause.RecheckDelay);
        }

        Assert.Equal("0", attempt);
        var after = new World(null, clock);
        await after.ExecuteAsync<DeferringJob>(0, Parse(since), paused: true);

        // Відкладення, а не Failed: від першого відкладення без паузи минуло 20 хв < 30.
        await after.Progress.Received(1).QueueAsync(
            Arg.Any<string>(), Arg.Any<string>(), clock.UtcNow, Arg.Any<CancellationToken>(),
            Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<long?>());
        await after.Progress.DidNotReceive().FinishAsync(
            Arg.Any<string>(), "Failed", Arg.Any<string?>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<string?>());
        Assert.Equal(Ticks(Now.AddMinutes(-20).AddMinutes(40)), after.SingleScheduled().JobDataMap.GetString(JobDeferral.QuartzSinceKey));
    }

    // ── Правила ──────────────────────────────────────────────────────────────

    [Fact]
    public void Білий_список_рівно_архів_пошта_партиції()
    {
        var exempt = typeof(QuartzJobAdapter).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IBackgroundJob).IsAssignableFrom(t))
            .Where(MaintenancePause.IsExempt)
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal);

        // ✎ P7a: + сам диригент перенесення (ArchiveTransferJob).
        Assert.Equal([nameof(ArchiveJob), nameof(ArchiveTransferJob), nameof(OutboxFlushJob), nameof(PartitionCheckJob)], exempt);

        // Те, що §10.3 зупиняє: потоки й події PI, збір, перерахунки (і нічний), стан періодів.
        foreach (var paused in new[]
                 {
                     typeof(CalcSubjectSyncJob), typeof(CalcSubjectRunJob), typeof(SourceEventSyncJob), typeof(CollectionJob),
                     typeof(MaterializeCollectedDataJob), typeof(RecalculationJob), typeof(FormulaRecalculationJob),
                     typeof(PeriodStateJob), typeof(ProjectAutoArchiveJob),
                 })
        {
            Assert.False(MaintenancePause.IsExempt(paused), paused.Name);
        }
    }

    [Fact]
    public void Стан_пишеться_й_читається_прострочений_не_пауза_зіпсований_як_відсутній()
    {
        var raw = MaintenanceWindowSettings.Format(Paused);
        Assert.Equal(Paused, MaintenanceWindowSettings.Parse(raw));
        Assert.Contains("\"state\":\"Paused\"", raw, StringComparison.Ordinal);

        Assert.True(Paused.IsPausedAt(Now));
        Assert.False(Paused.IsPausedAt(Paused.ExpiresAtUtc));
        Assert.True(Paused.IsExpiredAt(Paused.ExpiresAtUtc));
        Assert.False((Paused with { State = MaintenanceWindowState.Announced }).IsPausedAt(Now));

        Assert.Null(MaintenanceWindowSettings.Parse(null));
        Assert.Null(MaintenanceWindowSettings.Parse("1"));
        Assert.Null(MaintenanceWindowSettings.Parse("{\"state\":\"Paused\",\"year\":2025}"));
        Assert.Null(MaintenanceWindowSettings.Parse("{\"state\":\"Sleeping\",\"year\":2025,\"startsAtUtc\":\"2026-12-16T04:00:00Z\",\"expiresAtUtc\":\"2026-12-16T08:30:00Z\"}"));
    }

    [Fact]
    public void Перевірка_не_пізніше_прострочення_й_зсув_стелі_лише_на_паузу()
    {
        Assert.Equal(MaintenancePause.RecheckDelay, MaintenancePause.RecheckAfter(Paused, Now));
        Assert.Equal(TimeSpan.FromSeconds(20), MaintenancePause.RecheckAfter(Paused, Paused.ExpiresAtUtc.AddSeconds(-20)));
        Assert.Equal(MaintenancePause.MinRecheckDelay, MaintenancePause.RecheckAfter(Paused, Paused.ExpiresAtUtc.AddSeconds(5)));

        var from = Now;
        var until = Now.AddMinutes(30);
        Assert.Null(JobDeferral.ExcludePause(null, from, until));
        Assert.Equal(Now.AddMinutes(20), JobDeferral.ExcludePause(Now.AddMinutes(-10), from, until));
        Assert.Equal(until, JobDeferral.ExcludePause(Now.AddMinutes(5), from, until));
        Assert.Equal(until.AddMinutes(1), JobDeferral.ExcludePause(until.AddMinutes(1), from, until));
    }

    // ── Світ ─────────────────────────────────────────────────────────────────

    private static string Ticks(DateTime at) => at.Ticks.ToString(CultureInfo.InvariantCulture);

    private static DateTime? Parse(string? ticks)
        => ticks is null ? null : new DateTime(long.Parse(ticks, CultureInfo.InvariantCulture), DateTimeKind.Utc);

    private sealed class World
    {
        public World(MaintenanceWindowStatus? status, DateTime now)
            : this(status, new TestClock(now))
        {
        }

        public World(MaintenanceWindowStatus? status, IClock clock)
        {
            Window = new FakeMaintenanceWindow { Status = status };
            Clock = clock;
            Scheduler.GetTriggersOfJob(Arg.Any<JobKey>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyCollection<ITrigger>>(Waiting));
        }

        public FakeMaintenanceWindow Window { get; }

        public IClock Clock { get; }

        public PauseCounter Counter { get; } = new();

        public IJobProgressStore Progress { get; } = Substitute.For<IJobProgressStore>();

        public IScheduler Scheduler { get; } = Substitute.For<IScheduler>();

        public List<ITrigger> Waiting { get; } = [];

        public async Task ExecuteAsync<TJob>(int attempt, DateTime? since, bool paused = false)
            where TJob : class, IBackgroundJob
        {
            var services = new ServiceCollection();
            services.AddSingleton(Progress);
            services.AddSingleton(Clock);
            services.AddSingleton<IMaintenanceWindow>(Window);
            services.AddSingleton(Counter);
            services.AddScoped<TJob>();
            await using var provider = services.BuildServiceProvider();

            var detail = Substitute.For<IJobDetail>();
            detail.Key.Returns(new JobKey("maintenance-pause-1"));
            detail.JobDataMap.Returns(new JobDataMap
            {
                { QuartzJobScheduler.JobCodeKey, typeof(TJob).FullName! },
                { QuartzJobScheduler.PayloadKey, "null" },
            });
            var map = new JobDataMap { { QuartzJobScheduler.RetryAttemptKey, attempt.ToString(CultureInfo.InvariantCulture) } };
            if (since is { } first)
            {
                map[JobDeferral.QuartzSinceKey] = Ticks(first);
            }

            if (paused)
            {
                map[QuartzJobAdapter.MaintenancePausedKey] = "1";
            }

            var trigger = Substitute.For<ITrigger>();
            trigger.Key.Returns(new TriggerKey("current"));
            trigger.JobDataMap.Returns(map);
            var context = Substitute.For<IJobExecutionContext>();
            context.JobDetail.Returns(detail);
            context.Trigger.Returns(trigger);
            context.Scheduler.Returns(Scheduler);

            await new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance).Execute(context);
        }

        public IReadOnlyList<ITrigger> ScheduledTriggers()
            => [.. Scheduler.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IScheduler.ScheduleJob) && c.GetArguments()[0] is ITrigger)
                .Select(c => (ITrigger)c.GetArguments()[0]!)];

        public ITrigger SingleScheduled() => Assert.Single(ScheduledTriggers());
    }
}

/// <summary>Підмінне вікно обслуговування: стан задає тест; рахує читання на паузі.</summary>
public sealed class FakeMaintenanceWindow : IMaintenanceWindow
{
    private int pausedReads;

    /// <summary>Стан, який віддає <see cref="ReadAsync"/>.</summary>
    public MaintenanceWindowStatus? Status { get; set; }

    /// <summary>Скільки разів читали стан <see cref="MaintenanceWindowState.Paused"/>.</summary>
    public int PausedReads => Volatile.Read(ref pausedReads);

    /// <summary>Спрацьовує на N-му читанні паузи (<see cref="SignalAfterPausedReads"/>).</summary>
    public TaskCompletionSource PausedSeen { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int signalAt = int.MaxValue;

    /// <summary>Нове очікування: сигнал після ще <paramref name="reads"/> читань паузи.</summary>
    public Task SignalAfterPausedReads(int reads)
    {
        PausedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref signalAt, PausedReads + reads);
        return PausedSeen.Task;
    }

    /// <inheritdoc />
    public ValueTask<MaintenanceWindowStatus?> ReadAsync(CancellationToken ct)
    {
        var status = Status;
        if (status?.State == MaintenanceWindowState.Paused && Interlocked.Increment(ref pausedReads) >= Volatile.Read(ref signalAt))
        {
            PausedSeen.TrySetResult();
        }

        return ValueTask.FromResult(status);
    }

    /// <inheritdoc />
    public void Invalidate()
    {
    }
}

/// <summary>Лічильник прогонів тестових задач паузи.</summary>
public sealed class PauseCounter
{
    private int runs;

    public int Runs => Volatile.Read(ref runs);

    public TaskCompletionSource Ran { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Hit()
    {
        Interlocked.Increment(ref runs);
        Ran.TrySetResult();
    }
}

/// <summary>Звичайна задача: на паузі стоїть.</summary>
public sealed class CountingJob(PauseCounter counter) : IBackgroundJob
{
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        counter.Hit();
        return Task.CompletedTask;
    }
}

/// <summary>Задача з білого списку: виконується й на паузі.</summary>
[RunsDuringMaintenance]
public sealed class ExemptCountingJob(PauseCounter counter) : IBackgroundJob
{
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        counter.Hit();
        return Task.CompletedTask;
    }
}
