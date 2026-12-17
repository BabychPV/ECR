// tests/Ecr.Infrastructure.Tests/Jobs/JobWindowLiveReloadTests.cs
using Ecr.Application.Health.JobWindows;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-job-windows-screen (AC-2, AC-U): час задач читається НАЖИВО — кеш на процес зі строком і скиданням; розклад
/// переставляється лише для задачі, чий cron змінився; без перезапуску служб.
/// </summary>
/// <remarks>
/// Мутації (локально): (1) <c>JobWindowSettings.Invalidate</c> порожній — червоний «скидання»; (2) строк кешу нескінченний
/// (<c>_expiresAt = DateTime.MaxValue</c>) — червоний «інший вузол за строком»; (3) у <c>JobWindowRescheduler.ApplyAsync</c>
/// не порівнювати з поставленим (завжди ставити) — червоний «лише змінена задача»; (4) прибрати мапу однієї задачі з
/// <c>Schedulers</c> — червоний «кожна задача каталогу має постановку».
/// </remarks>
public sealed class JobWindowLiveReloadTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    private readonly Dictionary<string, string?> _saved = new(StringComparer.Ordinal);
    private readonly TestClock _clock = new(Now);
    private int _reads;

    private JobWindowSettings Settings(Dictionary<string, string?>? configuration = null)
    {
        var store = Substitute.For<IJobWindowStore>();
        store.ListSettingsAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _reads++;
            return _saved.Select(p => new JobWindowSettingRow(p.Key, p.Value, Now, null)).ToList();
        });
        var services = new ServiceCollection().AddScoped(_ => store).BuildServiceProvider();
        return new JobWindowSettings(
            services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().AddInMemoryCollection(configuration ?? []).Build(),
            _clock);
    }

    private static JobWindowDefinition Def(string code) => JobWindowCatalog.Find(code)!;

    /// <summary>Скидання після збереження — нове значення одразу; без скидання — за строком кешу (інший вузол, EcrWorker).</summary>
    [Fact]
    [Trait("Requirement", "integ-job-windows-screen")]
    public async Task Кеш_оновлюється_скиданням_одразу_і_за_строком_без_перезапуску()
    {
        var settings = Settings(new() { ["Jobs:Schedules:ConsistencyCheck"] = "03:30" });
        var definition = Def("consistency-check");

        var initial = await settings.GetAsync(definition, CancellationToken.None);
        Assert.Equal(("03:30", JobWindowSource.Configuration), (initial.Window.ToString(), initial.Source));

        // Збережено на цьому вузлі → скидання → одразу.
        _saved["consistency-check"] = "04:45";
        Assert.Equal("03:30", (await settings.GetAsync(definition, CancellationToken.None)).Window.ToString());
        settings.Invalidate();
        var saved = await settings.GetAsync(definition, CancellationToken.None);
        Assert.Equal(("04:45", JobWindowSource.System), (saved.Window.ToString(), saved.Source));

        // Збережено на ІНШОМУ вузлі (скидання тут немає) → видно після строку кешу.
        _saved["consistency-check"] = "05:05";
        _clock.Advance(JobWindowSettings.CacheLifetime - TimeSpan.FromSeconds(1));
        Assert.Equal("04:45", (await settings.GetAsync(definition, CancellationToken.None)).Window.ToString());
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("05:05", (await settings.GetAsync(definition, CancellationToken.None)).Window.ToString());

        // Кеш — один запит на всі задачі, а не на кожну.
        var before = _reads;
        foreach (var each in JobWindowCatalog.All)
        {
            await settings.GetAsync(each, CancellationToken.None);
        }

        Assert.Equal(before, _reads);
    }

    /// <summary>Збій читання бази не ламає задачу: діє останнє відоме значення.</summary>
    [Fact]
    [Trait("Requirement", "integ-job-windows-screen")]
    public async Task Збій_бази_лишає_останнє_відоме_значення()
    {
        var store = Substitute.For<IJobWindowStore>();
        var fail = false;
        store.ListSettingsAsync(Arg.Any<CancellationToken>()).Returns(_ => fail
            ? throw new InvalidOperationException("db down")
            : [new JobWindowSettingRow("orphan-scan", "01:10", Now, null)]);
        var services = new ServiceCollection().AddScoped(_ => store).BuildServiceProvider();
        var settings = new JobWindowSettings(
            services.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), _clock);

        Assert.Equal("01:10", (await settings.GetAsync(Def("orphan-scan"), CancellationToken.None)).Window.ToString());
        fail = true;
        settings.Invalidate();
        Assert.Equal("01:10", (await settings.GetAsync(Def("orphan-scan"), CancellationToken.None)).Window.ToString());
    }

    /// <summary>Кожна задача каталогу має постановку розкладу (каталог — єдиний перелік).</summary>
    [Fact]
    [Trait("Requirement", "integ-job-windows-screen")]
    public void Кожна_задача_каталогу_має_постановку()
        => Assert.Equal(
            JobWindowCatalog.All.Select(d => d.Code).Order(StringComparer.Ordinal),
            JobWindowRescheduler.Schedulers.Keys.Order(StringComparer.Ordinal));

    /// <summary>
    /// AC-2, AC-U: старт ставить усі розклади; до старту звірка нічого не робить; після зміни на екрані переставляється
    /// РІВНО змінена задача, з новим cron — для кожної з трьох задач.
    /// </summary>
    [Theory]
    [Trait("Requirement", "integ-job-windows-screen")]
    [InlineData("superseded-results-sweep", "01:00-04:00", typeof(SupersededResultsSweepJob), "0 0 1,2,3 * * ?")]
    [InlineData("consistency-check", "04:40", typeof(ConsistencyCheckJob), "0 40 4 * * ?")]
    [InlineData("submission-snapshot-retention", "23:05", typeof(SubmissionSnapshotRetentionJob), "0 5 23 * * ?")]
    public async Task Звірка_переставляє_лише_змінену_задачу(string code, string value, Type jobType, string cron)
    {
        var settings = Settings();
        using var rescheduler = new JobWindowRescheduler(settings);
        var scheduler = Substitute.For<IBackgroundJobScheduler>();

        Assert.Equal(0, await rescheduler.ApplyAsync(scheduler, force: false, CancellationToken.None));
        Assert.Empty(scheduler.ReceivedCalls());

        Assert.Equal(JobWindowCatalog.All.Count, await rescheduler.ApplyAsync(scheduler, force: true, CancellationToken.None));
        Assert.Equal("0 15 2 * * ?", rescheduler.Applied["consistency-check"]);
        Assert.Equal("0 15 2,3,4 * * ?", rescheduler.Applied["superseded-results-sweep"]);
        scheduler.ClearReceivedCalls();

        // Нічого не змінилось — нічого не переставляється.
        Assert.Equal(0, await rescheduler.ApplyAsync(scheduler, force: false, CancellationToken.None));

        _saved[code] = value;
        settings.Invalidate();
        Assert.Equal(1, await rescheduler.ApplyAsync(scheduler, force: false, CancellationToken.None));

        var call = Assert.Single(scheduler.ReceivedCalls());
        Assert.Equal(jobType, call.GetMethodInfo().GetGenericArguments()[0]);
        Assert.Equal(cron, call.GetArguments()[0]);
        Assert.Equal(cron, rescheduler.Applied[code]);
    }
}

/// <summary>✎ integ-job-windows-screen: сховище часу задач на справжній базі — запис, читання з іменем автора, останній прогін.</summary>
[Collection("SqlServer")]
public sealed class JobWindowStoreTests(SqlServerFixture sql)
{
    private EcrDbContext Context() => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-job-windows-screen")]
    public async Task Запис_і_читання_значення_та_останнього_прогону()
    {
        var definition = JobWindowCatalog.Find("report-dataset-range-check")!;
        var at = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        try
        {
            await using (var db = Context())
            {
                var store = new JobWindowStore(db);
                await store.WriteSettingAsync(definition, "03:05", 1, at, CancellationToken.None);
                await store.WriteSettingAsync(definition, "03:10", 1, at.AddMinutes(1), CancellationToken.None);
            }

            await using (var db = Context())
            {
                var row = Assert.Single(
                    await new JobWindowStore(db).ListSettingsAsync(CancellationToken.None), r => r.Code == definition.Code);
                Assert.Equal(("03:10", at.AddMinutes(1)), (row.Value, row.ModifiedAt));

                // Останній прогін — найпізніший за початком; незавершений — без кінця.
                var code = $"jw-{Guid.NewGuid():N}"[..20];
                var first = new Ecr.Domain.Entities.Integration.MaintenanceRun(code, at.AddHours(-30));
                first.Complete("Succeeded", null, at.AddHours(-29));
                db.MaintenanceRuns.Add(first);
                var last = new Ecr.Domain.Entities.Integration.MaintenanceRun(code, at.AddHours(-2));
                last.Complete("Degraded", null, at.AddHours(-2).AddMinutes(4));
                db.MaintenanceRuns.Add(last);
                await db.SaveChangesAsync();

                var runs = await new JobWindowStore(db).LastRunsAsync([code, "no-such-job"], CancellationToken.None);
                var run = Assert.Single(runs);
                Assert.Equal((code, at.AddHours(-2), "Degraded"), (run.Code, run.StartedAt, run.Status));
            }
        }
        finally
        {
            await using var connection = new SqlConnection(sql.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("DELETE FROM sys_ecr.SystemSetting WHERE [Key] = @k", connection);
            command.Parameters.AddWithValue("@k", definition.SettingKey);
            await command.ExecuteNonQueryAsync();
        }
    }
}
