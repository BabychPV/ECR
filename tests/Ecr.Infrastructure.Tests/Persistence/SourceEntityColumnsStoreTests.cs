// tests/Ecr.Infrastructure.Tests/Persistence/SourceEntityColumnsStoreTests.cs
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// integ-pi-source-wizard lane 2: <c>ext.SourceEntityColumn</c> на живому SQL Server — колонки з ролями зберігаються й
/// читаються разом із сутністю (<see cref="CollectionStore.FindSourceEntityAsync"/>), повторне задання замінює набір цілком
/// (старі рядки видалено, а не дописано), спосіб читання й запит — у <c>ext.SourceEntity</c>.
/// </summary>
[Collection("SqlServer")]
public sealed class SourceEntityColumnsStoreTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Колонки_зберігаються_читаються_з_сутністю_і_замінюються_цілком()
    {
        var id = await ArrangeAsync();

        await using (var db = Context())
        {
            var store = new CollectionStore(db, new TestClock(DateTime.UtcNow));
            var entity = await store.FindSourceEntityAsync(id, CancellationToken.None);
            entity!.ConfigureColumns(SourceReadMethod.Sql, "SELECT ID, StartTime, Volume FROM [Master].[Category].[V]",
            [
                ("ID", SourceColumnRole.Key, "Подія", "Guid"),
                ("StartTime", SourceColumnRole.Start, "Початок", "DateTime"),
                ("Volume", SourceColumnRole.Value, "Обʼєм", "Double"),
            ]);
            await store.SaveSourceEntityAsync(entity, CancellationToken.None);
        }

        await using (var db = Context())
        {
            var store = new CollectionStore(db, new TestClock(DateTime.UtcNow));
            var entity = await store.FindSourceEntityAsync(id, CancellationToken.None);

            Assert.Equal(SourceReadMethod.Sql, entity!.ReadMethod);
            Assert.StartsWith("SELECT ID", entity.SourceSql, StringComparison.Ordinal);
            Assert.Equal("ID", entity.KeyAttribute);
            Assert.Equal(["ID", "StartTime", "Volume"], entity.Columns.OrderBy(c => c.Ordinal).Select(c => c.ColumnName));
            Assert.Equal(SourceColumnRole.Value, entity.Columns.Single(c => c.ColumnName == "Volume").Role);

            entity.ConfigureColumns(SourceReadMethod.View, null,
                [("EFID", SourceColumnRole.Key, "Подія", "Guid"), ("StartTime", SourceColumnRole.Start, "Початок", "DateTime")]);
            await store.SaveSourceEntityAsync(entity, CancellationToken.None);
        }

        await using (var db = Context())
        {
            var rows = await db.Database
                .SqlQuery<string>($"SELECT ColumnName AS [Value] FROM ext.SourceEntityColumn WHERE SourceEntityId = {id} ORDER BY Ordinal")
                .ToListAsync();
            Assert.Equal(["EFID", "StartTime"], rows);

            var entity = await db.SourceEntities.AsNoTracking().SingleAsync(e => e.Id == id);
            Assert.Equal(SourceReadMethod.View, entity.ReadMethod);
            Assert.Null(entity.SourceSql);
            Assert.Equal("EFID", entity.KeyAttribute);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Наявна_сутність_без_колонок_читається_як_раніше()
    {
        var id = await ArrangeAsync();

        await using var db = Context();
        var entity = await new CollectionStore(db, new TestClock(DateTime.UtcNow)).FindSourceEntityAsync(id, CancellationToken.None);

        Assert.Null(entity!.ReadMethod);
        Assert.Empty(entity.Columns);
    }

    private async Task<int> ArrangeAsync()
    {
        await using var db = Context();
        var source = new DataSource(
            EcrCode.Create($"PSW{_tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "PI" }),
            ExternalTransport.PiSqlClient, "Driver={PI SQL Client};AF Server=pi.test;AF Database=Flaring", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();

        var entity = new SourceEntity(source.Id, $"FlareEventFull_Manual_V_{_tag}", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        return entity.Id;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
