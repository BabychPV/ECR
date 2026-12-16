// tests/Ecr.Infrastructure.Tests/Persistence/CollectionStoreSourceEntityActiveTests.cs
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-source-entity-active-toggle: вимкнену сутність збору можна знайти для ввімкнення (<c>FindSourceEntityAnyStateAsync</c>),
/// тоді як збір і решта дій (<c>FindSourceEntityAsync</c>) її, як і раніше, не бачать.
/// </summary>
/// <remarks>⚠ Сутність лишається НЕАКТИВНОЮ наприкінці: активна в спільній базі фарбувала б <c>SourcesHealthCheck</c>.</remarks>
[Collection("SqlServer")]
public sealed class CollectionStoreSourceEntityActiveTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Вимкнена_сутність_знаходиться_для_ввімкнення_і_зберігає_стан()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        int entityId;
        await using (var db = sql.CreateContext())
        {
            var dataSource = new DataSource(
                EcrCode.Create($"Act{tag}"),
                new LocalizedText(new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = "Toggle" }),
                ExternalTransport.PiWebApi,
                "https://example.test",
                "secret");
            db.DataSources.Add(dataSource);
            await db.SaveChangesAsync();
            var entity = new SourceEntity(dataSource.Id, $"Ent{tag}", RegistrySourceKind.External);
            entity.Deactivate();
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            entityId = entity.Id;
        }

        await using (var db = sql.CreateContext())
        {
            var store = new CollectionStore(db, new TestClock(DateTime.UtcNow));

            Assert.Null(await store.FindSourceEntityAsync(entityId, CancellationToken.None));
            var found = await store.FindSourceEntityAnyStateAsync(entityId, CancellationToken.None);
            Assert.NotNull(found);
            Assert.False(found.IsActive);

            found.Activate();
            await store.SaveSourceEntityAsync(found, CancellationToken.None);
            await using (var check = sql.CreateContext())
            {
                Assert.NotNull(await new CollectionStore(check, new TestClock(DateTime.UtcNow))
                    .FindSourceEntityAsync(entityId, CancellationToken.None));
            }

            found.Deactivate();
            await store.SaveSourceEntityAsync(found, CancellationToken.None);
        }

        await using var read = sql.CreateContext();
        Assert.False(await read.SourceEntities.AsNoTracking().Where(e => e.Id == entityId).Select(e => e.IsActive).SingleAsync());
        Assert.Null(await new CollectionStore(read, new TestClock(DateTime.UtcNow)).FindSourceEntityAnyStateAsync(-1, CancellationToken.None));
    }
}
