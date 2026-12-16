// tests/Ecr.Infrastructure.Tests/Jobs/CollectionJobInactiveEntityTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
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
/// fx-source-entity-active-toggle (огляд #1280, MED): задача збору ВИМКНЕНОЇ сутності завершується чисто — без читання джерела,
/// без синку довідника, без руху розкладу — і пише причину в прогрес (<c>jobs.collectionEntityInactive</c>), а не падає
/// невдачею на кожному тику.
/// </summary>
/// <remarks>
/// Мутація: прибрати перевірку активності в <see cref="CollectionJob.ExecuteAsync"/> — збирач викликається, червоне.
/// На справжньому SQL Server: активність читається з <c>ext.SourceEntity</c>.
/// </remarks>
[Collection("SqlServer")]
public sealed class CollectionJobInactiveEntityTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Задача_збору_вимкненої_сутності_пропускається_з_причиною_без_читання_джерела()
    {
        await using var db = Context();
        var (entityId, schedule) = await ArrangeAsync(db);

        var runner = Substitute.For<ICollectionRunner>();
        var registrySync = Substitute.For<IRegistrySyncJob>();
        var progress = Substitute.For<IJobProgress>();
        var job = new CollectionJob(
            runner,
            db,
            Substitute.For<IBackgroundJobScheduler>(),
            new TestClock(Now),
            Substitute.For<INotificationOutbox>(),
            new OutboxDispatcher(db, new TestClock(Now), Substitute.For<INotificationSender>()),
            registrySync);

        // Плановий тик (без меж) і ручний з вікном — обидва пропускаються.
        await job.ExecuteAsync(new CollectionJobRequest(entityId, null, null), progress, CancellationToken.None);
        await job.ExecuteAsync(new CollectionJobRequest(entityId, Now.AddDays(-2), Now, Manual: true), progress, CancellationToken.None);

        await runner.DidNotReceiveWithAnyArgs().RunAsync(default, default, default, default!, default);
        await registrySync.DidNotReceiveWithAnyArgs().ExecuteAsync(default, default);
        await progress.Received(2).ReportAsync(
            100, Arg.Is<string?>(m => m != null && m.Contains("jobs.collectionEntityInactive", StringComparison.Ordinal)), Arg.Any<CancellationToken>());

        var saved = await db.CollectionSchedules.AsNoTracking().SingleAsync(s => s.Id == schedule);
        Assert.Null(saved.LastRunAt);
    }

    /// <summary>Вимкнена сутність із розкладом (вимкнена — і для спільної бази: не жовтить <c>SourcesHealthCheck</c>).</summary>
    private static async Task<(int EntityId, int ScheduleId)> ArrangeAsync(EcrDbContext db)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];

        var dataSource = new DataSource(
            EcrCode.Create($"Src{tag}"), Name("inactive entity"), ExternalTransport.PiWebApi,
            "https://example.test", "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync(CancellationToken.None);

        var entity = new SourceEntity(dataSource.Id, $"Ent{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync(CancellationToken.None);

        var schedule = new CollectionSchedule(entity.Id, "0 5 * * * ?");
        db.CollectionSchedules.Add(schedule);
        await db.SaveChangesAsync(CancellationToken.None);

        return (entity.Id, schedule.Id);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value)
        => new(new Dictionary<string, string> { ["en"] = value });
}
