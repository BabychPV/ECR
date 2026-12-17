// tests/Ecr.Infrastructure.Tests/Persistence/SourceTrashLookupTests.cs
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// L-рев'ю #1300 (після раунду 2): друга лінія сторожа кошика — пошук цілі в сховищах, через які йдуть ВСІ створення й
/// прив'язки з ідентифікатором у тілі (мапа поля, подій, вікна рядків, розклад, вхід потоку — <c>FindSourceEntityAsync</c>;
/// сутність на з'єднанні й перевірка з'єднання — <c>IDataSourceStore.FindAsync</c>; потік на сутності —
/// <c>FindViewAsync</c>), не бачить об'єкта в кошику, навіть якщо <c>IsActive</c> лишився 1.
/// </summary>
/// <remarks>Мутація: прибрати <c>DeletedAt == null</c> у <c>FindViewAsync</c> — червоніє цей тест.</remarks>
[Collection("SqlServer")]
public sealed class SourceTrashLookupTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Обʼєкт_у_кошику_не_знаходиться_як_ціль_створення_чи_привʼязки(bool trashed)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        int sourceId;
        int entityId;
        await using (var db = Context())
        {
            var source = new DataSource(EcrCode.Create("TL_" + tag), Name("src"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            await db.SaveChangesAsync();
            var entity = new SourceEntity(source.Id, "TLV_" + tag, RegistrySourceKind.External);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            (sourceId, entityId) = (source.Id, entity.Id);
            if (trashed)
            {
                // Лише позначка кошика — IsActive навмисно лишається 1: сторож не має спиратися на «вимкнено».
                await db.DataSources.Where(s => s.Id == sourceId).ExecuteUpdateAsync(u => u.SetProperty(s => s.DeletedAt, Now));
                await db.SourceEntities.Where(e => e.Id == entityId).ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, Now));
            }
        }

        await using var check = Context();
        var collection = new CollectionStore(check, new FixedClock(Now));
        Assert.Equal(!trashed, await collection.FindSourceEntityAsync(entityId, default) is not null);
        Assert.Equal(!trashed, await collection.FindSourceEntityAnyStateAsync(entityId, default) is not null);
        Assert.Equal(!trashed, await new DataSourceStore(check).FindAsync(sourceId, default) is not null);
        Assert.Equal(!trashed, await new CalcSubjectStreamAdminStore(check, null!).FindViewAsync(sourceId, entityId, default) is not null);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed class FixedClock(DateTime now) : Domain.Abstractions.IClock
    {
        public DateTime UtcNow { get; } = now;
    }
}
