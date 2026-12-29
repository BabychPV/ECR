// tests/Ecr.Infrastructure.Tests/Persistence/CollectionStoreLastRunTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// AN-56: останній прогін кожної сутності в переліку джерел (екран і <c>/health/ready</c>) - точний, без стелі
/// «N найсвіжіших прогонів усіх сутностей».
/// </summary>
/// <remarks>⚠ Сутності тестів НЕАКТИВНІ (збирач їх не бере); прогони прибираються у <c>finally</c>.</remarks>
[Collection("SqlServer")]
public sealed class CollectionStoreLastRunTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "AN-56")]
    public async Task Давній_прогін_сутності_не_губиться_за_двадцятьма_тисячами_свіжіших_чужих()
    {
        // ⛔ Сутність A мала один прогін рік тому; сусідня B - 20 001 свіжіший. Колишня форма брала 20 000
        // найсвіжіших прогонів УСІХ сутностей і згортала їх у пам'яті: A лишалась без прогону («не збиралось»).
        // МУТАЦІЙНИЙ ДОКАЗ (прогнано): повернути `CollectionRuns.Where(ids.Contains).OrderByDescending(StartedAt)
        // .Take(20_000)` + GroupBy - LastRun сутності A null, тест червоний.
        const int count = 20_001;

        await using var db = sql.CreateContext();
        var a = await ArrangeEntityAsync(db);
        var b = await ArrangeEntityAsync(db);

        try
        {
            var store = new CollectionStore(db, new TestClock(Now.AddDays(-365)));
            var oldRun = await store.StartRunAsync(a, Now.AddDays(-366), Now.AddDays(-365), false, null, CancellationToken.None);
            await store.FinishRunAsync(oldRun, "Succeeded", 7, null, CancellationToken.None);

            await db.Database.ExecuteSqlAsync($"""
                DECLARE @i int = 0;
                WHILE @i < {count}
                BEGIN
                    INSERT INTO itg.CollectionRun (SourceEntityId, RangeFrom, RangeTo, StartedAt, FinishedAt, Status, PointsRetrieved, IsCatchUp)
                    SELECT {b},
                           DATEADD(minute, -(@i + n.i), {Now}),
                           DATEADD(minute, -(@i + n.i), {Now}),
                           DATEADD(minute, -(@i + n.i), {Now}),
                           DATEADD(minute, -(@i + n.i), {Now}),
                           N'Succeeded', 1, 0
                    FROM (SELECT TOP ({Chunk}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS int) AS i
                          FROM sys.all_columns x CROSS JOIN sys.all_columns y) n
                    WHERE @i + n.i < {count};
                    SET @i += {Chunk};
                    CHECKPOINT;
                END;
                """);

            var statuses = await store.ListSourceEntitiesAsync(CancellationToken.None);

            var statusA = Assert.Single(statuses, s => s.Id == a);
            Assert.NotNull(statusA.LastRun);
            Assert.Equal("Succeeded", statusA.LastRun!.Status);
            Assert.Equal(7, statusA.LastRun.PointsRetrieved);

            Assert.NotNull(Assert.Single(statuses, s => s.Id == b).LastRun);
        }
        finally
        {
            await CleanUpAsync(a, b);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "AN-56")]
    public async Task Останній_прогін_найновіший_а_сутність_без_прогонів_без_нього()
    {
        await using var db = sql.CreateContext();
        var withRuns = await ArrangeEntityAsync(db);
        var none = await ArrangeEntityAsync(db);

        try
        {
            var store = new CollectionStore(db, new TestClock(Now.AddHours(-2)));
            var first = await store.StartRunAsync(withRuns, Now.AddHours(-3), Now.AddHours(-2), false, null, CancellationToken.None);
            await store.FinishRunAsync(first, "Succeeded", 10, null, CancellationToken.None);

            store = new CollectionStore(db, new TestClock(Now));
            var second = await store.StartRunAsync(withRuns, Now.AddHours(-1), Now, false, null, CancellationToken.None);
            await store.FinishRunAsync(second, "Failed", 0, "boom", CancellationToken.None);

            var statuses = await store.ListSourceEntitiesAsync(CancellationToken.None);

            var last = Assert.Single(statuses, s => s.Id == withRuns).LastRun;
            Assert.NotNull(last);
            Assert.Equal("Failed", last!.Status);
            Assert.Equal(Now, last.FinishedAt);

            Assert.Null(Assert.Single(statuses, s => s.Id == none).LastRun);
        }
        finally
        {
            await CleanUpAsync(withRuns, none);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task C2_перелік_несе_атрибут_ключа_сутності()
    {
        // PI-FLOW-C2 (AC-8): вкладка Entities показує й редагує ключ — значення приходить у переліку.
        // Мутація (після міграції C2): прибрати `entity.KeyAttribute` з `new SourceEntityStatus(` → null, тест червоний.
        await using var db = sql.CreateContext();
        var keyed = await ArrangeEntityAsync(db, "IssueId");
        var plain = await ArrangeEntityAsync(db);

        var statuses = await new CollectionStore(db, new TestClock(Now)).ListSourceEntitiesAsync(CancellationToken.None);

        Assert.Equal("IssueId", Assert.Single(statuses, s => s.Id == keyed).KeyAttribute);
        Assert.Null(Assert.Single(statuses, s => s.Id == plain).KeyAttribute);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task C2_синхронізовані_ключі_довідника_блокують_зміну_ключа()
    {
        // Самоогляд C2: записи довідника, зіставлені в з'єднанні сутності, — «є синхронізовані ключі»; чужий довідник —
        // ні. Мутація: у `HasSyncedKeysAsync` прибрати умову `entry.RegistryDefId == registryDefId` → червоне.
        await using var db = sql.CreateContext();
        var bound = await ArrangeEntityAsync(db, "IssueId");
        var entity = await db.SourceEntities.SingleAsync(e => e.Id == bound);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var own = new RegistryDef(EcrCode.Create($"KAO{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "own" }), isTemporal: false);
        var foreign = new RegistryDef(EcrCode.Create($"KAF{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "foreign" }), isTemporal: false);
        db.RegistryDefs.AddRange(own, foreign);
        await db.SaveChangesAsync(CancellationToken.None);
        entity.BindRegistry(own.Id);
        var foreignEntry = new RegistryEntry(foreign.Id, EcrCode.Create($"E{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "e" }));
        db.RegistryEntries.Add(foreignEntry);
        await db.SaveChangesAsync(CancellationToken.None);
        db.RegistryExternalKeys.Add(new RegistryExternalKey(foreignEntry.Id, entity.DataSourceId, $"X{tag}"));
        await db.SaveChangesAsync(CancellationToken.None);
        var store = new CollectionStore(db, new TestClock(Now));

        Assert.False(await store.HasSyncedKeysAsync(bound, CancellationToken.None));

        var ownEntry = new RegistryEntry(own.Id, EcrCode.Create($"O{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "o" }));
        db.RegistryEntries.Add(ownEntry);
        await db.SaveChangesAsync(CancellationToken.None);
        db.RegistryExternalKeys.Add(new RegistryExternalKey(ownEntry.Id, entity.DataSourceId, $"Y{tag}"));
        await db.SaveChangesAsync(CancellationToken.None);

        Assert.True(await store.HasSyncedKeysAsync(bound, CancellationToken.None));

        // F359: a key put by hand was not read; the key of the foreign registry is not a read of this entity.
        async Task<DateTime?> ReadAt()
            => Assert.Single(await store.ListSourceEntitiesAsync(CancellationToken.None), s => s.Id == bound).ReadElsewhereAt;
        (await db.RegistryExternalKeys.SingleAsync(k => k.RegistryEntryId == foreignEntry.Id)).MarkSynced(null, Now);
        await db.SaveChangesAsync(CancellationToken.None);
        Assert.Null(await ReadAt());
        (await db.RegistryExternalKeys.SingleAsync(k => k.RegistryEntryId == ownEntry.Id)).MarkSynced(null, Now);
        await db.SaveChangesAsync(CancellationToken.None);
        Assert.Equal(Now, await ReadAt());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task C2_зв_язок_події_мапінгу_сутності_блокує_зміну_ключа_а_чужого_ні()
    {
        // Огляд #1104 (MED-2): гілка зв'язків подій — зв'язок мапінгу ЦІЄЇ сутності → «є синхронізовані ключі», зв'язок
        // мапінгу іншої сутності — ні. Мутація: у `HasSyncedKeysAsync` прибрати `map.SourceEntityId == sourceEntityId`
        // → червоне (перше твердження).
        await using var db = sql.CreateContext();
        var keyed = await ArrangeEntityAsync(db, "IssueId");
        var other = await ArrangeEntityAsync(db);
        var chain = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(rowCount: 0, rowMode: TableRowMode.Dynamic, ct: CancellationToken.None);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var start = new ColumnDef(chain.TableDefId, EcrCode.Create($"KST{tag}"), Text("Start"), 10, CellDataType.Date);
        var end = new ColumnDef(chain.TableDefId, EcrCode.Create($"KEN{tag}"), Text("End"), 11, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);
        await db.SaveChangesAsync(CancellationToken.None);

        var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == chain.TableDefId);
        SourceEventMap MapOf(int entityId) => SourceEventMap.Create(
            entityId,
            chain.DocumentId,
            table,
            [new(start, SourceEventMap.StartAttribute), new(end, SourceEventMap.EndAttribute)],
            SourceEventVolumeMode.None);
        var ownMap = MapOf(keyed);
        var otherMap = MapOf(other);
        db.SourceEventMaps.AddRange(ownMap, otherMap);
        await db.SaveChangesAsync(CancellationToken.None);

        SourceEventLink LinkOf(int mapId) => SourceEventLink.FirstSeenUnwritten(
            mapId,
            new SourceEventObservation($"ef-{mapId}", "F", Now, Now.AddMinutes(15), null, null),
            SourceEventLinkStatus.RowLimit,
            Now);
        db.SourceEventLinks.Add(LinkOf(otherMap.Id));
        await db.SaveChangesAsync(CancellationToken.None);
        var store = new CollectionStore(db, new TestClock(Now));

        Assert.False(await store.HasSyncedKeysAsync(keyed, CancellationToken.None));

        // F359: events are read without a collection run, and the list says so only of the entity they belong to.
        async Task<SourceEntityStatus> StatusAsync(int id)
            => Assert.Single(await store.ListSourceEntitiesAsync(CancellationToken.None), s => s.Id == id);
        Assert.Null((await StatusAsync(keyed)).ReadElsewhereAt);
        Assert.Equal(Now, (await StatusAsync(other)).ReadElsewhereAt);

        db.SourceEventLinks.Add(LinkOf(ownMap.Id));
        await db.SaveChangesAsync(CancellationToken.None);

        Assert.True(await store.HasSyncedKeysAsync(keyed, CancellationToken.None));
        Assert.Equal((null, Now), ((await StatusAsync(keyed)).LastRun, (await StatusAsync(keyed)).ReadElsewhereAt));

        // A read that found no change touches no event: the mark of the schedule tells of it.
        var schedule = new CollectionSchedule(keyed, "0 5 * * * ?");
        schedule.AdvanceWatermark(Now.AddHours(2));
        db.CollectionSchedules.Add(schedule);
        await db.SaveChangesAsync(CancellationToken.None);
        Assert.Equal(Now.AddHours(2), (await StatusAsync(keyed)).ReadElsewhereAt);

        // With a run of its own the run answers.
        await store.StartRunAsync(keyed, Now.AddHours(-1), Now, false, null, CancellationToken.None);
        Assert.Null((await StatusAsync(keyed)).ReadElsewhereAt);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static async Task<int> ArrangeEntityAsync(EcrDbContext db, string? keyAttribute = null)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];

        var dataSource = new DataSource(
            EcrCode.Create($"Src{tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "AN-56" }),
            ExternalTransport.PiWebApi,
            "https://example.test",
            "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync(CancellationToken.None);

        // ⚠ Код із «0» на початку: перелік упорядкований за кодом зі стелею, і сутність мусить потрапити в нього в
        // спільній базі.
        var entity = new SourceEntity(dataSource.Id, $"0AN56{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        entity.SetKeyAttribute(keyAttribute);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync(CancellationToken.None);

        return entity.Id;
    }

    private async Task CleanUpAsync(int first, int second)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            WHILE 1 = 1
            BEGIN
                DELETE TOP ({Chunk}) FROM itg.CollectionRun WHERE SourceEntityId IN ({first}, {second});
                IF @@ROWCOUNT = 0 BREAK;
                CHECKPOINT;
            END;
            """);
    }

    /// <summary>Порція вставки й прибирання: тримає журнал тестової бази малим.</summary>
    private const int Chunk = 10_000;
}
