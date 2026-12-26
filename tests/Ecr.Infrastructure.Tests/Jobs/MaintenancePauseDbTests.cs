// tests/Ecr.Infrastructure.Tests/Jobs/MaintenancePauseDbTests.cs
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Maintenance;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;
using Quartz.Impl;
using Quartz.Spi;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ project-window етап 7, порція 2 (P3): пауза вікна обслуговування на справжній базі — сховище стану
/// (<see cref="MaintenanceWindowStore"/>), черга в базі (<see cref="JobWorker"/>) і справжній Quartz; кожен сценарій знімає
/// відбиток архіву (<see cref="ArchiveFingerprint"/>) до і після — пауза й зняття паузи <c>arc.*</c> не змінюють.
/// </summary>
/// <remarks>
/// Тести на час і черги — 20 прогонів поспіль (число — в описі коміту). Мутації (локально, по одній): ворота в
/// <c>JobWorker.ClaimAsync</c> прибрано — червоний «черга не видає»; <c>ExcludeLastPause</c> → сирий момент — червоний
/// «стеля черги»; прострочення в сховищі не звіряється — червоний «прострочений стан»; ворота Quartz прибрано — червоний
/// «Quartz один раз».
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "project-window")]
public sealed class MaintenancePauseDbTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Сховище_читає_стан_кеш_5_с_прострочений_і_зіпсований_як_відсутні()
    {
        var before = await ArchiveFingerprint.CaptureAsync(Sql.ConnectionString, CancellationToken.None);
        var clock = new TestClock(new DateTime(2026, 12, 16, 4, 0, 0, DateTimeKind.Utc));
        var services = new ServiceCollection();
        services.AddScoped(_ => Sql.CreateContext());
        await using var provider = services.BuildServiceProvider();
        var store = new MaintenanceWindowStore(provider.GetRequiredService<IServiceScopeFactory>(), clock);
        var paused = new MaintenanceWindowStatus(
            MaintenanceWindowState.Paused, 2025, clock.UtcNow, clock.UtcNow + MaintenanceWindowSettings.DefaultLifetime);

        try
        {
            await ClearSettingAsync();
            Assert.Null(await store.ReadAsync(CancellationToken.None));

            // Кеш: запис на іншому вузлі видно не пізніше ніж за 5 с; скидання на цьому — одразу.
            await SetSettingAsync(MaintenanceWindowSettings.Format(paused));
            Assert.Null(await store.ReadAsync(CancellationToken.None));
            clock.Advance(MaintenanceWindowStore.CacheLifetime);
            Assert.Equal(paused, await store.ReadAsync(CancellationToken.None));

            await SetSettingAsync(MaintenanceWindowSettings.Format(paused with { State = MaintenanceWindowState.Announced }));
            store.Invalidate();
            Assert.Equal(MaintenanceWindowState.Announced, (await store.ReadAsync(CancellationToken.None))?.State);

            // ⛔ Прострочений стан не діє — і з кешу теж, без нового читання бази.
            await SetSettingAsync(MaintenanceWindowSettings.Format(paused));
            store.Invalidate();
            Assert.Equal(paused, await store.ReadAsync(CancellationToken.None));
            clock.Set(paused.ExpiresAtUtc.AddMilliseconds(-1));
            Assert.True((await store.ReadAsync(CancellationToken.None))!.IsPausedAt(clock.UtcNow));
            clock.Set(paused.ExpiresAtUtc);
            Assert.Null(await store.ReadAsync(CancellationToken.None));
            store.Invalidate();
            Assert.Null(await store.ReadAsync(CancellationToken.None));

            // Зіпсований руками рядок систему не зупиняє.
            await SetSettingAsync("{\"state\":\"Paused\"");
            store.Invalidate();
            Assert.Null(await store.ReadAsync(CancellationToken.None));
        }
        finally
        {
            await ClearSettingAsync();
        }

        ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(Sql.ConnectionString, CancellationToken.None));
    }

    [Fact]
    public async Task Черга_на_паузі_не_видає_задач_спроба_й_оренди_цілі_після_паузи_виконується()
    {
        var before = await ArchiveFingerprint.CaptureAsync(Sql.ConnectionString, CancellationToken.None);
        var clock = new TestClock(new DateTime(2026, 12, 16, 4, 0, 0, DateTimeKind.Utc));
        var window = new FakeMaintenanceWindow { Status = PausedAt(clock.UtcNow) };
        var probe = new WorkerProbe();
        await using var provider = BuildHost(clock, window, probe, documentId: null);
        var seen = window.SignalAfterPausedReads(5);

        string jobId;
        await using (var host = NewHost())
        {
            jobId = (await host.Queue.EnqueueAsync(
                new JobEnqueueRequest(typeof(WorkerProbeJob).FullName!, JobLanes.Default, "{}"), CancellationToken.None)).JobId;
        }

        await MakeAvailableAsync(jobId);
        using var worker = NewWorker(provider);
        await worker.StartAsync(CancellationToken.None);

        try
        {
            await seen.WaitAsync(Patience);

            var row = await RowAsync(jobId);
            Assert.Equal("Queued", row?.State);
            Assert.Equal(0, row?.Attempt ?? 0);
            Assert.Equal(0, row?.ReclaimCount ?? 0);
            Assert.Null(row?.ClaimToken);
            Assert.Empty(probe.Runs);

            window.Status = null;
            row = await WaitAsync(jobId, r => r.State is "Succeeded" or "Failed");
            Assert.Equal("Succeeded", row.State);
            Assert.Equal(1, row.Attempt);
            Assert.Single(probe.Runs);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(Sql.ConnectionString, CancellationToken.None));
    }

    [Fact]
    public async Task Черга_час_паузи_не_рахується_в_стелю_відкладень()
    {
        var documentId = LockedDocumentJob.NewDocumentId();
        await using var held = (await SqlDistributedLock.AcquireAsync(
            Sql.ConnectionString, RecalculationDocumentLock.Resource(documentId), TimeSpan.Zero, CancellationToken.None))!;
        var clock = new TestClock(new DateTime(2026, 12, 16, 3, 50, 0, DateTimeKind.Utc));
        var t0 = clock.UtcNow;
        var window = new FakeMaintenanceWindow();
        await using var provider = BuildHost(clock, window, new WorkerProbe(), documentId);

        string jobId;
        await using (var host = NewHost())
        {
            jobId = (await host.Queue.EnqueueAsync(
                new JobEnqueueRequest(typeof(LockedDocumentJob).FullName!, JobLanes.Default, "{\"n\":1}"),
                CancellationToken.None)).JobId;
        }

        using var worker = NewWorker(provider);
        await worker.StartAsync(CancellationToken.None);

        try
        {
            // Відкладення за локом до паузи: відлік стелі з t0.
            var row = await WaitAsync(jobId, r => r.State == "Queued" && JobDeferral.SinceOf(r.Payload) is not null);
            Assert.Equal(t0, JobDeferral.SinceOf(row.Payload));

            // Пауза: виконавець її побачив (друге читання — перехід уже записано), задача доступна, але не береться.
            var seen = window.SignalAfterPausedReads(2);
            window.Status = PausedAt(clock.UtcNow);
            await seen.WaitAsync(Patience);
            await MakeAvailableAsync(jobId);
            await window.SignalAfterPausedReads(3).WaitAsync(Patience);
            row = (await RowAsync(jobId))!;
            Assert.Equal("Queued", row.State);
            Assert.Equal(t0, row.UpdatedAt);

            // 40 хв паузи; лок і далі зайнятий. Без виключення паузи 40 хв > 30 — Failed; з ним — звичайне відкладення.
            clock.Advance(TimeSpan.FromMinutes(40));
            window.Status = null;
            await MakeAvailableAsync(jobId);
            row = await WaitAsync(jobId, r => r.State != "Running" && r.UpdatedAt == clock.UtcNow);

            Assert.Equal("Queued", row.State);
            Assert.Equal(t0, JobDeferral.SinceOf(row.Payload));
            Assert.Equal(0, row.Attempt ?? 0);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Quartz_на_паузі_задача_чекає_й_після_паузи_виконується_один_раз()
    {
        var before = await ArchiveFingerprint.CaptureAsync(Sql.ConnectionString, CancellationToken.None);

        var clock = new TestClock(new SystemClock().UtcNow);
        var window = new FakeMaintenanceWindow { Status = PausedAt(clock.UtcNow) };
        var counter = new PauseCounter();
        var services = new ServiceCollection();
        services.AddSingleton<IClock>(clock);
        services.AddSingleton<IMaintenanceWindow>(window);
        services.AddSingleton(counter);
        services.AddScoped<CountingJob>();
        services.AddScoped<ExemptCountingJob>();
        await using var provider = services.BuildServiceProvider();

        var quartz = await new StdSchedulerFactory(new System.Collections.Specialized.NameValueCollection
        {
            ["quartz.scheduler.instanceName"] = $"ecr-tests-{Guid.NewGuid():N}",
            ["quartz.threadPool.threadCount"] = "2",
        }).GetScheduler();
        quartz.JobFactory = new AdapterFactory(provider);
        var jobId = $"maintenance-pause-{Guid.NewGuid():N}";

        try
        {
            var seen = window.SignalAfterPausedReads(6);
            await quartz.ScheduleJob(Detail(jobId, typeof(CountingJob)), TriggerBuilder.Create().StartNow().Build());
            await quartz.Start();
            await WithoutTheWaitAsync(quartz, new JobKey(jobId), seen).WaitAsync(Patience);
            Assert.Equal(0, counter.Runs);

            window.Status = null;
            await WithoutTheWaitAsync(quartz, new JobKey(jobId), counter.Ran.Task).WaitAsync(Patience);

            // Повторна перевірка не множить прогонів: після паузи задача виконалась один раз і знялася.
            var watch = Stopwatch.StartNew();
            while ((await quartz.GetJobDetail(new JobKey(jobId))) is not null && watch.Elapsed < Patience)
            {
                await Task.Delay(20);
            }

            await Task.Delay(200);
            Assert.Equal(1, counter.Runs);
            Assert.Null(await quartz.GetJobDetail(new JobKey(jobId)));
        }
        finally
        {
            await quartz.Shutdown(waitForJobsToComplete: false);
        }

        ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(Sql.ConnectionString, CancellationToken.None));
    }

    /// <summary>
    /// The look a minute later is made at once, as often as it is planned, until the task ends. The wait goes by the clock of the machine
    /// (<see cref="QuartzMoment"/>), so a clock of the test cannot shorten it.
    /// </summary>
    private static async Task WithoutTheWaitAsync(IScheduler quartz, JobKey job, Task until)
    {
        while (!until.IsCompleted)
        {
            var soon = QuartzMoment.After(TimeSpan.FromSeconds(1));
            foreach (var trigger in await quartz.GetTriggersOfJob(job))
            {
                if (trigger.GetNextFireTimeUtc() > soon)
                {
                    await quartz.RescheduleJob(trigger.Key, trigger.GetTriggerBuilder().StartNow().Build());
                }
            }

            await Task.Delay(20);
        }

        await until;
    }

    // ── Світ ─────────────────────────────────────────────────────────────────

    private static MaintenanceWindowStatus PausedAt(DateTime utcNow)
        => new(MaintenanceWindowState.Paused, 2025, utcNow, utcNow + MaintenanceWindowSettings.DefaultLifetime);

    private ServiceProvider BuildHost(TestClock clock, IMaintenanceWindow window, WorkerProbe probe, long? documentId)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Sql.CreateContext());
        services.AddSingleton<IClock>(clock);
        services.AddSingleton(window);
        services.AddScoped<IJobQueue>(sp => new DbJobQueue(sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<IClock>()));
        services.AddScoped<IJobProgressStore>(sp => new JobProgressStore(sp.GetRequiredService<EcrDbContext>()));
        services.AddScoped<JobLeaseContext>();
        services.AddScoped<IJobLeaseContext>(sp => sp.GetRequiredService<JobLeaseContext>());
        services.AddSingleton<JobQueueSignal>();
        services.AddSingleton(probe);
        services.AddScoped<WorkerProbeJob>();
        if (documentId is { } id)
        {
            services.AddScoped(sp => new LockedDocumentJob(sp.GetRequiredService<EcrDbContext>(), id));
        }

        return services.BuildServiceProvider();
    }

    private static JobWorker NewWorker(ServiceProvider provider)
        => new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new JobWorkerOptions
            {
                Lanes = JobLanes.All,
                Role = JobProgressStore.CurrentRole,
                MaxConcurrency = 1,
                PollInterval = TimeSpan.FromMilliseconds(50),
                RenewInterval = TimeSpan.FromMilliseconds(200),
            },
            provider.GetRequiredService<JobQueueSignal>(),
            NullLogger<JobWorker>.Instance);

    private Task MakeAvailableAsync(string jobId)
        => ExecAsync(
            "UPDATE itg.JobProgress SET AvailableAt = DATEADD(second, -1, SYSUTCDATETIME()) WHERE JobId = @id AND [State] = 'Queued';",
            jobId);

    private async Task<JobProgress> WaitAsync(string jobId, Func<JobProgress, bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var row = await RowAsync(jobId);
            if (row is not null && done(row))
            {
                return row;
            }

            Assert.True(watch.Elapsed < Patience, $"{jobId}: умови не досягнуто, стан {row?.State ?? "—"}.");
            await Task.Delay(50);
        }
    }

    private async Task SetSettingAsync(string value)
    {
        await ClearSettingAsync();
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId) "
            + "VALUES (@k, @v, N'test', SYSUTCDATETIME(), 0)";
        command.Parameters.AddWithValue("@k", MaintenanceWindowSettings.Key);
        command.Parameters.AddWithValue("@v", value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task ClearSettingAsync()
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sys_ecr.SystemSetting WHERE [Key] = @k";
        command.Parameters.AddWithValue("@k", MaintenanceWindowSettings.Key);
        await command.ExecuteNonQueryAsync();
    }

    private static IJobDetail Detail(string jobId, Type job)
        => JobBuilder.Create<QuartzJobAdapter>()
            .WithIdentity(jobId)
            .StoreDurably()
            .UsingJobData(QuartzJobScheduler.JobCodeKey, job.FullName!)
            .UsingJobData(QuartzJobScheduler.PayloadKey, "null")
            .Build();

    private sealed class AdapterFactory(IServiceProvider provider) : IJobFactory
    {
        public IJob NewJob(TriggerFiredBundle bundle, IScheduler scheduler)
            => new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance);

        public void ReturnJob(IJob job)
        {
        }
    }
}
