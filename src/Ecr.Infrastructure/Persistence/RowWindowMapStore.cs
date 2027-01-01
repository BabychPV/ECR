using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IRowWindowMapStore"/> над <see cref="EcrDbContext"/> (HSE301 A1).</summary>
/// <param name="db">Context.</param>
/// <param name="clock">Clock; none - the system one.</param>
public sealed class RowWindowMapStore(EcrDbContext db, IClock? clock = null) : IRowWindowMapStore
{
    private readonly IClock _clock = clock ?? new SystemClock();

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, ColumnDef>> FindColumnsAsync(
        IReadOnlyCollection<int> ids, CancellationToken ct)
        => await db.ColumnDefs
            .AsNoTracking()
            .Where(c => ids.Contains(c.Id) && !c.IsDeleted)
            .ToDictionaryAsync(c => c.Id, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<TableDef?> FindTableAsync(int id, CancellationToken ct)
        => db.TableDefs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && !t.IsDeleted, ct);

    /// <inheritdoc />
    public Task<RowWindowMap?> FindMapAsync(int id, CancellationToken ct)
        => db.RowWindowMaps.Include(m => m.Sources).FirstOrDefaultAsync(m => m.Id == id, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RowWindowMap>> ListMapsAsync(int? tableDefId, int? sourceEntityId, CancellationToken ct)
        => await db.RowWindowMaps
            .AsNoTracking()
            .Include(m => m.Sources)
            .Where(m => tableDefId == null || m.TableDefId == tableDefId)
            .Where(m => sourceEntityId == null || m.Sources.Any(s => s.SourceEntityId == sourceEntityId))
            .OrderBy(m => m.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<bool> TargetTakenAsync(int tableDefId, int targetColumnDefId, CancellationToken ct)
        => db.RowWindowMaps.AnyAsync(m => m.TableDefId == tableDefId && m.TargetColumnDefId == targetColumnDefId, ct);

    /// <inheritdoc />
    public async Task<RowWindowMap> AddMapAsync(RowWindowMap map, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(map);

        db.RowWindowMaps.Add(map);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (SqlConflict.ViolatesIndex(ex, "'UQ_RowWindowMap_Target'"))
        {
            // ⛔ B158 c7. Перевірка обробника (`TargetTakenAsync`) читає без блокування: два одночасні `POST
            // /row-window-maps` на ту саму колонку-ціль проходять її обидва, і другого відбиває `UQ_RowWindowMap_Target` —
            // повз одиницю роботи, тож без цієї гілки голий 500. Та сама відмова (з кодом колонки), що й у перевірки.
            var targetColumn = await db.ColumnDefs.AsNoTracking()
                .Where(c => c.Id == map.TargetColumnDefId)
                .Select(c => c.Code)
                .FirstAsync(ct)
                .ConfigureAwait(false);

            throw Application.Sources.CreateRowWindowMapHandler.TargetTaken(targetColumn);
        }

        return map;
    }

    /// <inheritdoc />
    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    /// <inheritdoc />
    public void ReleaseSources(RowWindowMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        db.RemoveRange(map.Sources);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RowWindowFetchRequest>> OpenInstancesAsync(
        int tableDefId, long? afterTableInstanceId, int limit, CancellationToken ct)
    {
        // Ідентичність починається з 1: «після 0» — перша сторінка (Z6-02: keyset замість однієї стелі).
        var after = afterTableInstanceId ?? 0;

        // Стан — того періоду проєкту документа, якому належить екземпляр: Scheduled ще нема що рахувати,
        // закритий не змінюється (так само відсіює й сама задача підтягування).
        // ⛔ B2 (знахідка 16): екземпляр періоду «до X» перенесеного «з місяця» проєкту — на таблиці СТАРОЇ версії (та сама
        // таблиця іншої версії, версія прив'язки в шкалі проєкту починається пізніше за період); підтягування за ним
        // перекладає колонки на його версію (RowWindowFetchJob).
        var correspondences = Jobs.MappingTargetResolver.Correspondences(db);
        var opened = db.OpenForDocument(_clock.UtcNow); // F425: a closed month may be open for this document only
        var instances = await (
                from t in db.TableInstances.AsNoTracking().OriginalOnly() // RS (Q5): лише оригінал аркуша
                join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
                join p in db.Periods.AsNoTracking()
                    on new { d.ProjectId, t.PeriodKeyValue } equals new { p.ProjectId, p.PeriodKeyValue }
                where (t.TableDefId == tableDefId
                       || correspondences.Any(k => k.MapTableDefId == tableDefId
                                                   && k.TableDefId == t.TableDefId
                                                   && db.ProjectTemplateVersions.Any(v => v.ProjectId == d.ProjectId
                                                                                          && v.TemplateVersionId == k.MapVersionId
                                                                                          && v.FromPeriodKey > t.PeriodKeyValue)))
                      && t.Id > after
                      && (p.State == PeriodState.Open || p.State == PeriodState.Grace
                          || opened.Any(x => x.DocumentId == d.Id && x.PeriodKeyValue == t.PeriodKeyValue))
                orderby t.Id
                select new { t.Id, t.PeriodKeyValue })
            .Take(limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. instances.Select(i => new RowWindowFetchRequest(i.Id, i.PeriodKeyValue))];
    }

    /// <inheritdoc />
    public async Task<int> SupersedeFoldedValuesAsync(
        int rowWindowMapId, IReadOnlyList<RowWindowFetchRequest> instances, int sourceEntityId, string sourceField, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceField);

        if (instances.Count == 0)
        {
            return 0;
        }

        var ids = instances.Select(i => i.TableInstanceId).Distinct().ToList();
        var periods = instances.Select(i => i.PeriodKey).Distinct().ToList();

        // Запитом, а не через трекер — як і зняття чинного в RowWindowFetchJob (L3-03); ключ партиції в умові.
        return await db.RowWindowValues
            .Where(v => v.IsCurrent
                        && v.RowWindowMapId == rowWindowMapId
                        && periods.Contains(v.PeriodKey)
                        && ids.Contains(v.TableInstanceId)
                        && v.SourceEntityId == sourceEntityId
                        && v.SourceField == sourceField
                        && (v.Status == RowWindowValueStatus.Fetched || v.Status == RowWindowValueStatus.Partial))
            .ExecuteUpdateAsync(set => set.SetProperty(v => v.IsCurrent, false), ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<int> CountValuesAsync(int mapId, CancellationToken ct)
        => db.RowWindowValues.CountAsync(v => v.RowWindowMapId == mapId, ct);

    /// <inheritdoc />
    public async Task RemoveMapAsync(RowWindowMap map, CancellationToken ct)
    {
        ReleaseSources(map);
        db.RowWindowMaps.Remove(map);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
