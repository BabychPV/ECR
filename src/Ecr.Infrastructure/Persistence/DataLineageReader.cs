using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// PI-FLOW-B (<c>D-600</c>): <see cref="IDataLineageReader"/> над <c>ext.*</c>, <c>cfg.*</c> і <c>calc.MethodologyReadField</c>.
/// </summary>
/// <remarks>
/// ⚠ Призупинені мапінги (<c>EntityFieldMap.IsActive = 0</c>) у родоводі лишаються: вони пояснюють уже зібрані дані.
/// Сутності — лише активні (вимкнена сутність нічого не збирає й у каталозі джерела не показується).
/// </remarks>
public sealed class DataLineageReader(EcrDbContext db, Microsoft.Extensions.Caching.Memory.IMemoryCache? memory = null) : IDataLineageReader
{
    private const string CollectLinksKey = "data-lineage:collect-links";

    /// <summary>✎ fx-low-followups-1312 (огляд #1101 MED): сутності й джерела — раз на виклик, а не на кожну адресу й методологію.</summary>
    private sealed record Catalog(Dictionary<int, EntityRow> Entities, Dictionary<int, string> Sources);

    private sealed record EntityRow(int Id, int DataSourceId, SourceEntityKind Kind, string? OwnerCode, string Code, int? RegistryDefId);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ fx-low-followups-1312 (огляд #1092 LOW): ~6 запитів на кожен GET графа — тепер знімок у спільному кеші процесу на вікно
    /// ревізії графа (<c>CacheLifetimes.DefaultRevision</c>, 5 с — та сама межа несвіжості, що в самого графа).
    /// </remarks>
    public async Task<CollectionLinks> ReadCollectLinksAsync(CancellationToken ct)
    {
        if (memory is null)
        {
            return await LoadCollectLinksAsync(ct).ConfigureAwait(false);
        }

        if (memory.TryGetValue(CollectLinksKey, out var cached) && cached is CollectionLinks hit)
        {
            return hit;
        }

        var links = await LoadCollectLinksAsync(ct).ConfigureAwait(false);
        Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(memory, CollectLinksKey, links, Ecr.Infrastructure.Caching.CacheLifetimes.DefaultRevision);
        return links;
    }

    private async Task<CollectionLinks> LoadCollectLinksAsync(CancellationToken ct)
    {
        var entities = await EntitiesAsync(ct).ConfigureAwait(false);
        var sourceIds = entities.Select(e => e.DataSourceId).Distinct().ToList();
        var sources = await db.DataSources.AsNoTracking()
            .Where(s => sourceIds.Contains(s.Id))
            .Select(s => new CollectionSourceNode(s.Id, s.Code))
            .ToListAsync(ct).ConfigureAwait(false);

        var links = new List<CollectLink>();

        links.AddRange(await (
            from m in db.EntityFieldMaps.AsNoTracking()
            join e in db.SourceEntities.AsNoTracking() on m.SourceEntityId equals e.Id
            join c in db.ColumnDefs.AsNoTracking() on m.TargetColumnDefId equals (int?)c.Id
            join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
            join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
            join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
            join tp in db.Templates.AsNoTracking() on v.TemplateId equals tp.Id
            where e.IsActive
            select new CollectLink(e.Id, CollectTarget.Template, tp.Id, tp.Code, "entityFieldMap", m.Id, t.Code + "." + c.Code + " ← " + m.SourceField))
            .ToListAsync(ct).ConfigureAwait(false));

        links.AddRange(await (
            from m in db.SourceEventMaps.AsNoTracking()
            join e in db.SourceEntities.AsNoTracking() on m.SourceEntityId equals e.Id
            join t in db.TableDefs.AsNoTracking() on m.TableDefId equals t.Id
            join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
            join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
            join tp in db.Templates.AsNoTracking() on v.TemplateId equals tp.Id
            where e.IsActive
            select new CollectLink(e.Id, CollectTarget.Template, tp.Id, tp.Code, "sourceEventMap", m.Id, t.Code))
            .ToListAsync(ct).ConfigureAwait(false));

        links.AddRange(await (
            from m in db.EntityFieldMaps.AsNoTracking()
            join e in db.SourceEntities.AsNoTracking() on m.SourceEntityId equals e.Id
            join f in db.RegistryFieldDefs.AsNoTracking() on m.TargetRegistryFieldDefId equals (int?)f.Id
            join r in db.RegistryDefs.AsNoTracking() on f.RegistryDefId equals r.Id
            where e.IsActive
            select new CollectLink(e.Id, CollectTarget.Registry, r.Id, r.Code, "entityFieldMap", m.Id, f.Code + " ← " + m.SourceField))
            .ToListAsync(ct).ConfigureAwait(false));

        var registryIds = entities.Where(e => e.RegistryDefId is not null).Select(e => e.RegistryDefId!.Value).Distinct().ToList();
        var registries = await db.RegistryDefs.AsNoTracking()
            .Where(r => registryIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => r.Code, ct).ConfigureAwait(false);
        links.AddRange(entities
            .Where(e => e.RegistryDefId is int id && registries.ContainsKey(id))
            .Select(e => new CollectLink(e.Id, CollectTarget.Registry, e.RegistryDefId!.Value, registries[e.RegistryDefId.Value], "registrySync", e.Id, null)));

        return new CollectionLinks(
            sources,
            [.. entities.Select(e => new CollectionEntityNode(e.Id, e.DataSourceId, e.Kind, e.OwnerCode, e.Code))],
            links);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LineageColumn>> ReadColumnsAsync(IReadOnlyList<LineageColumnAddress> addresses, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        var result = new List<LineageColumn>(addresses.Count);
        var catalog = new Catalog(
            (await EntitiesAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id),
            await db.DataSources.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.Code, ct).ConfigureAwait(false));

        foreach (var a in addresses)
        {
            var columns = await (
                from c in db.ColumnDefs.AsNoTracking()
                join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                join tp in db.Templates.AsNoTracking() on v.TemplateId equals tp.Id
                where tp.Code == a.TemplateCode && s.Code == a.SheetCode && t.Code == a.TableCode && c.Code == a.ColumnCode
                select c.Id)
                .ToListAsync(ct).ConfigureAwait(false);

            if (columns.Count == 0)
            {
                result.Add(new LineageColumn(a, false, [], []));
                continue;
            }

            // The address names a column by its codes of one version; before a move of some project, or after it, it may have had others.
            var lineage = (await new ColumnPathMapper(db).LineageInDoubtAsync(columns, documentId: null, ct).ConfigureAwait(false)).ByColumn;
            columns = [.. columns.Union(lineage.Values.SelectMany(l => l.Linked))];

            var collectors = await CollectorsAsync(columns, catalog, ct).ConfigureAwait(false);
            result.Add(new LineageColumn(
                a,
                true,
                collectors.Values.SelectMany(x => x).DistinctBy(x => (x.EntityId, x.SourceField)).ToList(),
                await WritersAsync(columns, catalog, ct).ConfigureAwait(false)));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<MethodologyInputSources> ReadMethodologyInputsAsync(int methodologyId, int versionId, CancellationToken ct)
    {
        var catalog = new Catalog(
            (await EntitiesAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id),
            await db.DataSources.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.Code, ct).ConfigureAwait(false));

        var fields = await db.MethodologyReadFields.AsNoTracking()
            .Where(r => r.MethodologyVersionId == versionId && r.FieldCode != "")
            .Select(r => r.FieldCode)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var tables = await db.CalculationBindings.AsNoTracking()
            .Where(b => b.MethodologyId == methodologyId)
            .Select(b => b.TableDefId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var inputColumns = fields.Count == 0 || tables.Count == 0
            ? []
            : await db.ColumnDefs.AsNoTracking()
                .Where(c => tables.Contains(c.TableDefId) && fields.Contains(c.Code))
                .Select(c => new { c.Id, c.Code })
                .ToListAsync(ct).ConfigureAwait(false);
        var collectors = inputColumns.Count == 0
            ? []
            : await CollectorsAsync([.. inputColumns.Select(c => c.Id)], catalog, ct).ConfigureAwait(false);

        var inputs = fields.Order(StringComparer.OrdinalIgnoreCase).Select(f => new LineageInput(
            f,
            [.. inputColumns.Where(c => string.Equals(c.Code, f, StringComparison.OrdinalIgnoreCase))
                .SelectMany(c => collectors.GetValueOrDefault(c.Id) ?? [])
                .DistinctBy(x => (x.EntityId, x.SourceField))])).ToList();

        var streams = await db.CalcSubjects.AsNoTracking()
            .Where(c => c.MethodologyId == methodologyId && c.DeletedAt == null)
            .OrderBy(c => c.Code)
            .Select(c => new { c.Id, c.Code, c.DataSourceId, c.SourceEntityId })
            .ToListAsync(ct).ConfigureAwait(false);

        return new MethodologyInputSources(
            inputs,
            [.. streams.Select(c =>
            {
                LineageCollector? source = null;
                if (c.SourceEntityId is { } entityId && catalog.Entities.TryGetValue(entityId, out var e))
                {
                    source = new LineageCollector(
                        e.DataSourceId, catalog.Sources.GetValueOrDefault(e.DataSourceId) ?? string.Empty, e.Id, e.Kind, e.OwnerCode, e.Code, string.Empty);
                }

                return new LineageStream(c.Id, c.Code, source, catalog.Sources.GetValueOrDefault(c.DataSourceId) ?? string.Empty);
            })]);
    }

    private async Task<List<LineageMethodology>> WritersAsync(List<int> columns, Catalog catalog, CancellationToken ct)
    {
        var bindings = await (
            from b in db.CalculationBindings.AsNoTracking()
            join m in db.Methodologies.AsNoTracking() on b.MethodologyId equals m.Id
            where columns.Contains(b.ColumnDefId)
            select new { m.Id, m.Code, b.OutputCode, b.TableDefId })
            .ToListAsync(ct).ConfigureAwait(false);

        var writers = new List<LineageMethodology>();
        foreach (var group in bindings.GroupBy(b => (b.Id, b.Code, b.OutputCode)).OrderBy(g => g.Key.Code, StringComparer.OrdinalIgnoreCase))
        {
            var methodologyId = group.Key.Id;
            var fields = await (
                from r in db.MethodologyReadFields.AsNoTracking()
                join v in db.MethodologyVersions.AsNoTracking() on r.MethodologyVersionId equals v.Id
                where v.MethodologyId == methodologyId && v.Status == TemplateVersionStatus.Published && r.FieldCode != ""
                select r.FieldCode)
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false);

            var tables = group.Select(b => b.TableDefId).Distinct().ToList();
            var inputColumns = fields.Count == 0
                ? []
                : await db.ColumnDefs.AsNoTracking()
                    .Where(c => tables.Contains(c.TableDefId) && fields.Contains(c.Code))
                    .Select(c => new { c.Id, c.Code })
                    .ToListAsync(ct).ConfigureAwait(false);
            var collectors = inputColumns.Count == 0
                ? []
                : await CollectorsAsync([.. inputColumns.Select(c => c.Id)], catalog, ct).ConfigureAwait(false);

            writers.Add(new LineageMethodology(
                methodologyId,
                group.Key.Code,
                group.Key.OutputCode,
                [.. fields.Order(StringComparer.OrdinalIgnoreCase).Select(f => new LineageInput(
                    f,
                    [.. inputColumns.Where(c => string.Equals(c.Code, f, StringComparison.OrdinalIgnoreCase))
                        .SelectMany(c => collectors.GetValueOrDefault(c.Id) ?? [])
                        .DistinctBy(x => (x.EntityId, x.SourceField))]))]));
        }

        return writers;
    }

    /// <summary>Хто збирає колонки: мапінги полів і мапи подій; ключ — колонка.</summary>
    private async Task<Dictionary<int, List<LineageCollector>>> CollectorsAsync(List<int> columns, Catalog catalog, CancellationToken ct)
    {
        var entities = catalog.Entities;
        var sources = catalog.Sources;

        var maps = await db.EntityFieldMaps.AsNoTracking()
            .Where(m => m.TargetColumnDefId != null && columns.Contains(m.TargetColumnDefId.Value))
            .Select(m => new { Column = m.TargetColumnDefId!.Value, m.SourceEntityId, Field = m.SourceField })
            .ToListAsync(ct).ConfigureAwait(false);
        var events = await (
            from f in db.SourceEventFieldMaps.AsNoTracking()
            join m in db.SourceEventMaps.AsNoTracking() on f.SourceEventMapId equals m.Id
            where columns.Contains(f.TargetColumnDefId)
            select new { Column = f.TargetColumnDefId, m.SourceEntityId, Field = f.SourceAttribute })
            .ToListAsync(ct).ConfigureAwait(false);

        return maps.Concat(events)
            .Where(x => entities.ContainsKey(x.SourceEntityId))
            .GroupBy(x => x.Column)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x =>
                {
                    var e = entities[x.SourceEntityId];
                    return new LineageCollector(e.DataSourceId, sources.GetValueOrDefault(e.DataSourceId) ?? string.Empty, e.Id, e.Kind, e.OwnerCode, e.Code, x.Field);
                }).ToList());
    }

    private Task<List<EntityRow>> EntitiesAsync(CancellationToken ct)
        => (from e in db.SourceEntities.AsNoTracking()
            join o in db.SourceEntities.AsNoTracking() on e.OwnerEntityId equals (int?)o.Id into owners
            from o in owners.DefaultIfEmpty()
            where e.IsActive
            select new EntityRow(e.Id, e.DataSourceId, e.Kind, o == null ? null : o.Code, e.Code, e.RegistryDefId))
            .ToListAsync(ct);
}
