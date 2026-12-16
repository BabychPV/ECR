// tests/Ecr.Api.Tests/CollectionScheduleInactiveEntityStartupTests.cs
using Ecr.Api.Startup;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-source-entity-active-toggle: увімкнений розклад ВИМКНЕНОЇ сутності на старті в планувальник не ставиться (сутність
/// вимкнено з інтерфейсу — розклад лишається в базі незмінним і повертається ввімкненням).
/// </summary>
/// <remarks>
/// До правки старт брав усі увімкнені розклади: задача вимкненої сутності щотику падала «сутність недоступна».
/// ⚠ Обидві сутності наприкінці неактивні, розклади прибираються: база спільна на весь прогін Api.
/// </remarks>
[Collection("SqlServer")]
public sealed class CollectionScheduleInactiveEntityStartupTests(SqlServerFixture sql) : IAsyncLifetime
{
    private readonly List<int> schedules = [];
    private readonly List<int> entities = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await using var db = Context();
        await db.CollectionSchedules.Where(s => schedules.Contains(s.Id)).ExecuteDeleteAsync();
        await db.SourceEntities.Where(e => entities.Contains(e.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Розклад_вимкненої_сутності_на_старті_не_ставиться_а_увімкненої_ставиться()
    {
        var active = await AddScheduleAsync(active: true);
        var inactive = await AddScheduleAsync(active: false);

        await using var db = Context();
        var picked = await RecurringScheduleService.EnabledCollectionSchedules(db)
            .Where(s => s.Id == active || s.Id == inactive)
            .Select(s => s.Id)
            .ToListAsync();

        Assert.Equal([active], picked);
    }

    private async Task<int> AddScheduleAsync(bool active)
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        await using var db = Context();

        var dataSource = new DataSource(
            EcrCode.Create($"Src{tag}"),
            new LocalizedText(new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = "Source" }),
            ExternalTransport.PiWebApi,
            "https://example.test",
            "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync();

        var entity = new SourceEntity(dataSource.Id, $"Ent{tag}", RegistrySourceKind.External);
        if (!active)
        {
            entity.Deactivate();
        }

        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        entities.Add(entity.Id);

        var schedule = new CollectionSchedule(entity.Id, "0 0 3 * * ?");
        db.CollectionSchedules.Add(schedule);
        await db.SaveChangesAsync();
        schedules.Add(schedule.Id);

        return schedule.Id;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
