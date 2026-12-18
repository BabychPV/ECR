using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>✎ D-603: прив'язка комірки до PI для тестів — джерело, сутність, «сирий» мапінг і прив'язка через EF.</summary>
/// <remarks>
/// ⚠ Сутність джерела НЕАКТИВНА навмисно (див. <c>MaterializePeriodBoundsTests</c>): активна без завершеного збору робить
/// <c>SourcesHealthCheck</c> жовтим для наступних прогонів спільної бази.
/// </remarks>
internal static class CellSourceBindingTestKit
{
    /// <summary>Перший користувач бази (сід) — автор прив'язки.</summary>
    public static Task<int> AnyUserIdAsync(EcrDbContext db)
        => db.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

    /// <summary>Мапінг тега без адресата (<c>TargetRowKey NULL</c>, легально за D-118) на колонку документа.</summary>
    public static async Task<int> RawFieldMapAsync(EcrDbContext db, int columnDefId)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var source = new DataSource(
            EcrCode.Create($"PIB{tag}"), Name("D-603"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();

        var entity = new SourceEntity(source.Id, $"PibEnt{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();

        var map = EntityFieldMap.ToColumn(entity.Id, $"Flare_{tag}", columnDefId);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync();
        return map.Id;
    }

    /// <summary>Створює й зберігає прив'язку комірки (колонка, рядок) документа.</summary>
    public static async Task<CellSourceBinding> BindAsync(
        EcrDbContext db, TestDocument doc, int columnDefId, string rowKey, CellWindowSpec? window = null)
    {
        var mapId = await RawFieldMapAsync(db, columnDefId);
        var binding = CellSourceBinding.Create(
            mapId, doc.TableDefId, columnDefId, rowKey, AggregationKind.TimeWeightedAvg, isStep: false,
            window ?? CellWindowSpec.CalendarMonth, allowManualOverride: true,
            await AnyUserIdAsync(db), new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc));
        db.CellSourceBindings.Add(binding);
        await db.SaveChangesAsync();
        return binding;
    }

    /// <summary>Ключ рядка документа за його Id.</summary>
    public static Task<string> RowKeyAsync(EcrDbContext db, TestDocument doc, int rowIndex)
        => db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.Id == doc.RowIds[rowIndex])
            .Select(r => r.RowKeyValue)
            .SingleAsync();

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
