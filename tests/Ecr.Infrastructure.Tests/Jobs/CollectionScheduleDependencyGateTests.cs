// tests/Ecr.Infrastructure.Tests/Jobs/CollectionScheduleDependencyGateTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Залежність розкладу збору від іншого розкладу того ж з'єднання (<c>ФВ-13.15</c>):
/// плановий запуск чекає успішного прогону залежного, ручний і з вікном — ні.
/// </summary>
/// <remarks>
/// ⚠ На справжньому SQL Server: гілка читає <c>ext.CollectionSchedule</c> запитом, а
/// зовнішній ключ-самопосилання без каскаду існує лише в базі.
/// </remarks>
[Collection("SqlServer")]
public sealed class CollectionScheduleDependencyGateTests(SqlServerFixture sql) : IAsyncLifetime
{
    private readonly List<int> _entities = [];

    /// <inheritdoc />
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Сутності тесту — знову вимкнені (див. <see cref="ActiveSourceEntities"/>).</summary>
    /// <returns>Завершення.</returns>
    public Task DisposeAsync() => ActiveSourceEntities.DeactivateAsync(sql.ConnectionString, [.. _entities]);

    private static readonly DateTime Now = new(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.15")]
    public async Task Плановий_запуск_пропускається_доки_залежний_розклад_не_відбіг_після_нашого_прогону()
    {
        await using var db = Context();
        var (dependent, waiting) = await ArrangeAsync(db, dependencyRan: Now.AddHours(-5), ownRan: Now.AddHours(-3));
        var runner = Substitute.For<ICollectionRunner>();
        var progress = Substitute.For<IJobProgress>();

        await Job(db, runner).ExecuteAsync(new CollectionJobRequest(waiting, null, null), progress, CancellationToken.None);

        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: прибрати гілку `IsDependencyMet` у `CollectionJob` — збір іде, і
        // `DidNotReceive` червоніє; а зробити `IsDependencyMet` завжди `false` — червоніють решта тестів.
        await runner.DidNotReceiveWithAnyArgs().RunAsync(default, default, default, default!, default);
        await progress.Received().ReportAsync(
            100, Arg.Is<string?>(m => m!.Contains("jobs.collectionDependencyWaiting", StringComparison.Ordinal)), Arg.Any<CancellationToken>());

        // Пропуск видно в журналі покриття: подія SkippedDependency із конвертом; повторний
        // пропуск тієї ж години не дублює її. ⛔ МУТАЦІЯ: прибрати RecordCoverageEventAsync — червоніє.
        await Job(db, runner).ExecuteAsync(new CollectionJobRequest(waiting, null, null), progress, CancellationToken.None);
        var events = await db.CollectionCoverages.AsNoTracking()
            .Where(c => c.SourceEntityId == waiting && c.Status == CollectionCoverage.SkippedDependency).ToListAsync();
        var skipped = Assert.Single(events);
        Assert.Contains("coverageEvents.skippedDependency", skipped.Details, StringComparison.Ordinal);

        // Той, від кого залежимо, збирається без обмежень.
        await Job(db, runner).ExecuteAsync(new CollectionJobRequest(dependent, null, null), progress, CancellationToken.None);
        await runner.Received(1).RunAsync(dependent, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<IJobProgress>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.15")]
    public async Task Ручний_збір_і_збір_із_вікном_залежність_не_блокує()
    {
        await using var db = Context();
        var (_, waiting) = await ArrangeAsync(db, dependencyRan: Now.AddHours(-5), ownRan: Now.AddHours(-3));
        var runner = Substitute.For<ICollectionRunner>();

        await Job(db, runner).ExecuteAsync(
            new CollectionJobRequest(waiting, null, null, Manual: true), Substitute.For<IJobProgress>(), CancellationToken.None);
        await Job(db, runner).ExecuteAsync(
            new CollectionJobRequest(waiting, Now.AddDays(-2), Now.AddDays(-1)), Substitute.For<IJobProgress>(), CancellationToken.None);

        await runner.Received(2).RunAsync(waiting, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<IJobProgress>(), Arg.Any<CancellationToken>());
        Assert.False(await db.CollectionCoverages.AnyAsync(
            c => c.SourceEntityId == waiting && c.Status == CollectionCoverage.SkippedDependency));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.15")]
    public async Task Залежний_відбіг_після_нашого_прогону_або_застарів_понад_дві_доби_збір_іде()
    {
        await using var db = Context();
        var (_, fresh) = await ArrangeAsync(db, dependencyRan: Now.AddHours(-2), ownRan: Now.AddHours(-3));
        var (_, stale) = await ArrangeAsync(db, dependencyRan: Now.AddHours(-60), ownRan: Now.AddHours(-30));
        var runner = Substitute.For<ICollectionRunner>();

        await Job(db, runner).ExecuteAsync(new CollectionJobRequest(fresh, null, null), Substitute.For<IJobProgress>(), CancellationToken.None);
        await Job(db, runner).ExecuteAsync(new CollectionJobRequest(stale, null, null), Substitute.For<IJobProgress>(), CancellationToken.None);

        await runner.Received(1).RunAsync(fresh, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<IJobProgress>(), Arg.Any<CancellationToken>());
        await runner.Received(1).RunAsync(stale, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<IJobProgress>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.15")]
    public async Task Збір_із_половиною_вікна_теж_не_плановий_і_залежність_його_не_блокує()
    {
        await using var db = Context();
        var (_, waiting) = await ArrangeAsync(db, dependencyRan: Now.AddHours(-5), ownRan: Now.AddHours(-3));
        var runner = Substitute.For<ICollectionRunner>();

        // ⚠ МУТАЦІЙНИЙ ДОКАЗ (CollectionJob): прибрати з умови «планового» запуску `FromUtc: null` або
        // `ToUtc: null` — попередній тест (обидві межі задані) лишався зеленим, а тут один із двох запусків
        // пропускався б як плановий.
        await Job(db, runner).ExecuteAsync(
            new CollectionJobRequest(waiting, Now.AddDays(-2), null), Substitute.For<IJobProgress>(), CancellationToken.None);
        await Job(db, runner).ExecuteAsync(
            new CollectionJobRequest(waiting, null, Now.AddHours(-1)), Substitute.For<IJobProgress>(), CancellationToken.None);

        await runner.Received(2).RunAsync(waiting, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<IJobProgress>(), Arg.Any<CancellationToken>());
        Assert.False(await db.CollectionCoverages.AnyAsync(
            c => c.SourceEntityId == waiting && c.Status == CollectionCoverage.SkippedDependency));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.15")]
    public async Task Ключ_самопосилання_без_каскаду_видалення_без_зняття_залежності_відхиляється_базою()
    {
        await using var db = Context();
        var (dependencyEntity, dependentEntity) = await ArrangeAsync(db, dependencyRan: null, ownRan: null);

        var store = new CollectionScheduleStore(db);

        // ⚠ Контекст очищено: відстежуваний залежний EF сам знімає ключ при видаленні
        // принципала, і ключ у БД не перевірився б. Обробник видалення, навпаки, не покладається на це.
        db.ChangeTracker.Clear();
        var dependency = await db.CollectionSchedules.SingleAsync(s => s.SourceEntityId == dependencyEntity);

        // ⛔ Без `FindDependentsAsync` + зняття видалення впало б на `FK_CS_DependsOn`.
        db.CollectionSchedules.Remove(dependency);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(CancellationToken.None));
        db.ChangeTracker.Clear();

        var again = await db.CollectionSchedules.SingleAsync(s => s.SourceEntityId == dependencyEntity);
        var dependents = await store.FindDependentsAsync(again.Id, CancellationToken.None);

        Assert.Equal(dependentEntity, Assert.Single(dependents).SourceEntityId);

        foreach (var dependent in dependents)
        {
            dependent.SetDependency(null);
        }

        store.Remove(again);
        await db.SaveChangesAsync(CancellationToken.None);

        Assert.False(await db.CollectionSchedules.AnyAsync(s => s.SourceEntityId == dependencyEntity));
        Assert.Null((await db.CollectionSchedules.SingleAsync(s => s.SourceEntityId == dependentEntity)).DependsOnScheduleId);
    }

    /// <summary>
    /// I1-06: прогін, що закрився <c>Degraded</c> (джерело відмовило), не «відбігає» розклад: <c>LastRunAt</c> і
    /// watermark стоять, тож залежні розклади не вважають залежність виконаною.
    /// </summary>
    /// <remarks>
    /// Мутація: прибрати умову <c>summary?.Degraded != true</c> у <c>CollectionJob</c> - <c>LastRunAt</c> рухається і на
    /// відмові, перший рядок теорії червоний.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I1-06")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task I1_06_Degraded_прогін_не_відбігає_розклад_а_успішний_відбігає(bool degraded)
    {
        await using var db = Context();
        var ranBefore = Now.AddHours(-5);
        var (dependencyEntity, _) = await ArrangeAsync(db, dependencyRan: ranBefore, ownRan: null);
        var runner = Substitute.For<ICollectionRunner>();
        runner.RunAsync(dependencyEntity, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<IJobProgress>(), Arg.Any<CancellationToken>())
            .Returns(new CollectionRunSummary(Now.AddDays(-7), 5, degraded));

        await Job(db, runner).ExecuteAsync(
            new CollectionJobRequest(dependencyEntity, null, null), Substitute.For<IJobProgress>(), CancellationToken.None);

        var schedule = await db.CollectionSchedules.AsNoTracking().SingleAsync(s => s.SourceEntityId == dependencyEntity);
        Assert.Equal(degraded ? ranBefore : Now, schedule.LastRunAt);
        Assert.Equal(degraded, schedule.Watermark is null);
    }

    private static CollectionJob Job(EcrDbContext db, ICollectionRunner runner)
        => new(
            runner,
            db,
            Substitute.For<IBackgroundJobScheduler>(),
            new TestClock(Now),
            Substitute.For<INotificationOutbox>(),
            new OutboxDispatcher(db, new TestClock(Now), Substitute.For<INotificationSender>()),
            Substitute.For<IRegistrySyncJob>());

    /// <summary>Два розклади одного з'єднання: перший (залежність) і другий (залежить від першого).</summary>
    /// <returns>Сутності: залежності та залежного.</returns>
    private async Task<(int DependencyEntity, int DependentEntity)> ArrangeAsync(
        EcrDbContext db, DateTime? dependencyRan, DateTime? ownRan)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];

        var dataSource = new DataSource(
            EcrCode.Create($"Src{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "FV-13.15" }),
            ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync(CancellationToken.None);

        // ⚠ Сутності АКТИВНІ лише на час тесту: задача збору вимкненої сутності пропускається (fx-source-entity-active-toggle),
        // а активна без завершеного збору, що лишилась у спільній базі, жовтить `SourcesHealthCheck` — `DisposeAsync` їх вимикає.
        var first = new SourceEntity(dataSource.Id, $"Dep{tag}", RegistrySourceKind.External);
        var second = new SourceEntity(dataSource.Id, $"Own{tag}", RegistrySourceKind.External);
        db.SourceEntities.AddRange(first, second);
        await db.SaveChangesAsync(CancellationToken.None);
        _entities.AddRange([first.Id, second.Id]);

        var dependency = new CollectionSchedule(first.Id, "0 5 * * * ?");
        db.CollectionSchedules.Add(dependency);
        await db.SaveChangesAsync(CancellationToken.None);

        var own = new CollectionSchedule(second.Id, "0 15 2 * * ?");
        own.SetDependency(dependency.Id);
        db.CollectionSchedules.Add(own);
        await db.SaveChangesAsync(CancellationToken.None);

        if (dependencyRan is { } theirs)
        {
            dependency.MarkRun(theirs, watermark: null);
        }

        if (ownRan is { } mine)
        {
            own.MarkRun(mine, watermark: null);
        }

        await db.SaveChangesAsync(CancellationToken.None);

        return (first.Id, second.Id);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
