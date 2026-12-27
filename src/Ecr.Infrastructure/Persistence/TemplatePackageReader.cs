// src/Ecr.Infrastructure/Persistence/TemplatePackageReader.cs
using Ecr.Application.Ports;
using Ecr.Application.Templates.Package;
using Ecr.Domain.Entities.Configuration;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Граф версії шаблону з залежностями для пакета <c>ecr-template-package</c> (експорт,
/// DESIGN-TEMPLATE-PACKAGE-2026-12-02 §3).
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Лише <c>AsNoTracking</c>: експорт нічого не змінює, а відстеження тисяч записів довідників коштувало б пам'яті без
/// жодної користі. Структура — тим самим <c>Include</c> + <c>AsSplitQuery</c>, що й <c>TemplateVersionStore.CloneAsync</c>
/// (аудит §6.3: сестринські колекції без розбиття дають декартів добуток).
/// </para>
/// <para>
/// ⛔ Довідники — ЗАМИКАННЯ: колонки й поля шапки → їхні довідники; типи й групи дозволів → їхні реєстри й реєстри
/// переліків; далі поля-посилання довідників (<c>RefRegistryDefId</c>) до нерухомої точки. Без замикання пакет мав би
/// посилання на довідник, якого в ньому немає.
/// </para>
/// <para>
/// ⛔ Реєстри типів дозволів і груп (шапка, таблиці, прихований реєстр групи) вивантажуються БЕЗ записів: їхні записи —
/// це самі дозволи, а вони не переносяться (рішення 12 людини). Реєстри переліків полів дозволів — із записами.
/// </para>
/// <para>
/// ⚠ Типи дозволів, «на які посилається шаблон»: (1) реєстр шапки чи таблиці типу — ціль колонки-списку чи поля шапки;
/// (2) група дозволів, чий прихований реєстр — така ціль (разом із типами її складу); (3) тип, до якого прив'язано аркуш
/// версії (<c>PermitSheetBinding</c>; самі прив'язки не переносяться — рішення 3, але тип для них потрібен на місці).
/// </para>
/// </remarks>
public sealed class TemplatePackageReader(EcrDbContext db) : ITemplatePackageReader, ITemplateImportStateReader
{
    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Наявні довідники, типи й групи читаються ТИМ САМИМ шляхом і мапером, що й експорт (без замикання — лише коди з
    /// пакета), тож план порівнює дві однакові форми. Вміст версій — лише тих, що потрібні плану: опублікованих і
    /// застарілих (вплив на SSRS) та чернетки з тим самим номером (повторний імпорт — <c>unchanged</c>).
    /// </remarks>
    public async Task<Application.Templates.Package.Import.TemplateImportState> ReadAsync(
        TemplatePackageDto package, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);

        var template = await db.Templates.AsNoTracking()
            .Where(t => t.Code == package.Template.Code)
            .Select(t => new { t.Id })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        var versions = new List<Application.Templates.Package.Import.TemplateImportExistingVersion>();
        if (template is not null)
        {
            var rows = await db.TemplateVersions.AsNoTracking()
                .Where(v => v.TemplateId == template.Id)
                .OrderBy(v => v.Id)
                .Select(v => new { v.Id, v.Version, v.Status })
                .ToListAsync(ct).ConfigureAwait(false);

            foreach (var row in rows)
            {
                TemplatePackageVersionDto? content = null;
                if (row.Status is Domain.Enums.TemplateVersionStatus.Published or Domain.Enums.TemplateVersionStatus.Deprecated
                    || (row.Status == Domain.Enums.TemplateVersionStatus.Draft
                        && string.Equals(row.Version, package.TemplateVersion.Version, StringComparison.Ordinal)))
                {
                    var includeDependencies = row.Status == Domain.Enums.TemplateVersionStatus.Draft;
                    var source = await ReadAsync(row.Id, ct, includeDependencies).ConfigureAwait(false);
                    content = source is null ? null : TemplatePackageMapper.Map(source, DateTime.UnixEpoch, null).TemplateVersion;
                }

                versions.Add(new Application.Templates.Package.Import.TemplateImportExistingVersion(row.Version, row.Status, content));
            }
        }

        var permitCodes = package.Dependencies.PermitTypes.Select(p => p.Code).ToList();
        var permitDefs = await db.PermitTypeDefs.AsNoTracking()
            .Where(p => permitCodes.Contains(p.Code))
            .ToListAsync(ct).ConfigureAwait(false);
        var permitIds = permitDefs.Select(p => p.Id).ToList();
        var permitTables = (await db.PermitTypeTables.AsNoTracking()
                .Where(t => permitIds.Contains(t.PermitTypeDefId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(t => t.PermitTypeDefId);
        var permitFields = (await db.PermitFieldMetas.AsNoTracking()
                .Where(f => permitIds.Contains(f.PermitTypeDefId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(f => f.PermitTypeDefId);
        List<TemplatePackagePermitTypeSource> permitTypes =
            [.. permitDefs.Select(p => new TemplatePackagePermitTypeSource(p, [.. permitTables[p.Id]], [.. permitFields[p.Id]]))];

        var groupCodes = package.Dependencies.PermitGroups.Select(g => g.Code).ToList();
        var groups = await db.PermitGroups.AsNoTracking()
            .Include(g => g.Members)
            .Where(g => groupCodes.Contains(g.Code))
            .ToListAsync(ct).ConfigureAwait(false);

        // ⚠ Типи груп пакета, яких у пакеті немає, теж потрібні плану (опубліковані чи ні): склад групи.
        var memberTypeIds = groups.SelectMany(g => g.Members).Select(m => m.PermitTypeDefId).Where(id => !permitIds.Contains(id)).Distinct().ToList();
        if (memberTypeIds.Count > 0)
        {
            permitTypes.AddRange((await db.PermitTypeDefs.AsNoTracking().Where(p => memberTypeIds.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false))
                .Select(p => new TemplatePackagePermitTypeSource(p, [], [])));
        }

        // ⛔ Реєстри наявних типів і груп — ЦІЛКОМ (не лише ті, що в пакеті): доповнення типу порівнює й зливає повний
        // опублікований склад, а не його частину.
        var registryCodes = package.Dependencies.Registries.Select(r => r.Code).ToList();
        var registryIds = (await db.RegistryDefs.AsNoTracking()
                .Where(r => registryCodes.Contains(r.Code))
                .Select(r => r.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        foreach (var permit in permitTypes.Where(p => permitIds.Contains(p.Definition.Id)))
        {
            registryIds.Add(permit.Definition.HeaderRegistryDefId);
            registryIds.UnionWith(permit.Tables.Select(t => t.RegistryDefId));
            registryIds.UnionWith(permit.Fields.Select(f => f.ListRegistryDefId).OfType<int>());
        }

        registryIds.UnionWith(groups.Select(g => g.RegistryDefId));
        var registries = await ReadRegistriesAsync(registryIds, closure: false, ct).ConfigureAwait(false);

        var unitIds = registries.SelectMany(r => r.Fields).Select(f => f.UnitId)
            .Concat(registries.SelectMany(r => r.Values).Select(v => v.ValueUnitId))
            .OfType<int>()
            .Distinct()
            .ToList();
        var units = await ReadUnitsAsync(unitIds, ct).ConfigureAwait(false);
        var entryKeys = await ReadForeignEntryKeysAsync(null, registries, ct).ConfigureAwait(false);
        var (dependencies, _) = TemplatePackageMapper.MapDependencies(registries, permitTypes, groups, units, entryKeys);

        var unitCodes = package.Dependencies.Units.Select(u => u.Code).ToList();
        var packageBindings = package.TemplateVersion.CalculationBindings ?? [];
        var methodologyCodes = package.Dependencies.Methodologies.Select(m => m.Code)
            .Concat(packageBindings.Select(b => b.Methodology))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var relationCodes = package.TemplateVersion.Relations.Select(r => r.Code).ToList();
        var methodologyOutputs = packageBindings.Count == 0
            ? null
            : await MethodologyOutputsAsync([.. packageBindings.Select(b => b.Methodology).Distinct(StringComparer.Ordinal)], ct)
                .ConfigureAwait(false);

        return new Application.Templates.Package.Import.TemplateImportState(
            template is not null,
            versions,
            dependencies.Registries,
            dependencies.PermitTypes,
            dependencies.PermitGroups,
            [.. (await db.Units.AsNoTracking().Where(u => unitCodes.Contains(u.Code)).Select(u => u.Code)
                .ToListAsync(ct).ConfigureAwait(false)).Order(StringComparer.Ordinal)],
            [.. (await db.Methodologies.AsNoTracking().Where(m => methodologyCodes.Contains(m.Code)).Select(m => m.Code)
                .ToListAsync(ct).ConfigureAwait(false)).Order(StringComparer.Ordinal)],
            [.. (await db.TableRelations.AsNoTracking().Where(r => relationCodes.Contains(r.Code)).Select(r => r.Code)
                .ToListAsync(ct).ConfigureAwait(false)).Order(StringComparer.Ordinal)],
            [.. permitDefs.Where(p => p.DraftJson != null && p.Status == Domain.Enums.PermitTypeStatus.Published)
                .Select(p => p.Code).Order(StringComparer.Ordinal)],
            methodologyOutputs);
    }

    /// <summary>
    /// Коди, до яких можна прив'язати колонку, по кожній наявній методології (D-588): виходи й видимі формули УСІХ її версій —
    /// те саме правило, що в ручному записі прив'язки (<see cref="Application.Calculations.CalculationBindingRules"/>).
    /// </summary>
    private async Task<List<Application.Templates.Package.Import.TemplateImportMethodologyOutputs>> MethodologyOutputsAsync(
        List<string> codes, CancellationToken ct)
    {
        var methodologies = await db.Methodologies.AsNoTracking()
            .Where(m => codes.Contains(m.Code))
            .Select(m => new { m.Id, m.Code })
            .ToListAsync(ct).ConfigureAwait(false);
        var ids = methodologies.Select(m => m.Id).ToList();
        var versions = await db.MethodologyVersions.AsNoTracking()
            .Where(v => ids.Contains(v.MethodologyId))
            .Select(v => new { v.Id, v.MethodologyId })
            .ToListAsync(ct).ConfigureAwait(false);
        var versionIds = versions.Select(v => v.Id).ToList();
        var outputs = (await db.MethodologyOutputs.AsNoTracking()
                .Where(o => versionIds.Contains(o.MethodologyVersionId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(o => o.MethodologyVersionId);
        var formulas = (await db.MethodologyFormulas.AsNoTracking()
                .Where(f => versionIds.Contains(f.MethodologyVersionId) && f.IsVisible)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(f => f.MethodologyVersionId);
        var versionsOf = versions.ToLookup(v => v.MethodologyId, v => v.Id);

        return [.. methodologies
            .OrderBy(m => m.Code, StringComparer.Ordinal)
            .Select(m => new Application.Templates.Package.Import.TemplateImportMethodologyOutputs(
                m.Code,
                [.. Application.Calculations.CalculationBindingRules
                    .DeclaredOutputCodes(
                        versionsOf[m.Id].SelectMany(v => outputs[v]),
                        versionsOf[m.Id].SelectMany(v => formulas[v]))
                    .Order(StringComparer.Ordinal)
                    .Distinct(StringComparer.OrdinalIgnoreCase)]))];
    }

    /// <inheritdoc />
    public async Task<TemplatePackageSource?> ReadAsync(
        int templateVersionId, CancellationToken ct, bool includeDependencies = true)
    {
        var version = await db.TemplateVersions
            .AsNoTracking()
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.Columns)
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.Rows)
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.Formulas)
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.ValidationRules)
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.HeaderGroups)
            .Include(v => v.HeaderFields)
            .AsSplitQuery()
            .FirstOrDefaultAsync(v => v.Id == templateVersionId, ct)
            .ConfigureAwait(false);

        if (version is null)
        {
            return null;
        }

        var template = await db.Templates.AsNoTracking()
            .SingleAsync(t => t.Id == version.TemplateId, ct).ConfigureAwait(false);

        var styles = await db.StyleDefs.AsNoTracking()
            .Where(s => s.TemplateVersionId == templateVersionId)
            .ToListAsync(ct).ConfigureAwait(false);
        var conditionalFormats = await db.ConditionalFormatRules.AsNoTracking()
            .Where(r => r.TemplateVersionId == templateVersionId)
            .ToListAsync(ct).ConfigureAwait(false);
        var groupRules = await db.SheetGroupRules.AsNoTracking()
            .Where(r => r.TemplateVersionId == templateVersionId)
            .ToListAsync(ct).ConfigureAwait(false);

        var tableIds = version.Sheets.SelectMany(s => s.Tables).Select(t => t.Id).ToList();
        var relations = await db.TableRelations.AsNoTracking()
            .Where(r => tableIds.Contains(r.SourceTableDefId))
            .ToListAsync(ct).ConfigureAwait(false);
        var aliases = await db.MonthInputAliases.AsNoTracking()
            .Where(a => tableIds.Contains(a.TableDefId))
            .ToListAsync(ct).ConfigureAwait(false);

        // ✎ D-588: прив'язки розрахунку таблиць версії переносяться (з кодом методології); самі методології — лише кодами,
        // окремим пакетом. Порядок у пакеті задає мапер, тут — лише стабільний для однакового графа.
        var bindings = (await (
                    from binding in db.CalculationBindings.AsNoTracking()
                    join methodology in db.Methodologies.AsNoTracking() on binding.MethodologyId equals methodology.Id
                    where tableIds.Contains(binding.TableDefId)
                    orderby binding.Id
                    select new { Binding = binding, methodology.Code })
                .ToListAsync(ct).ConfigureAwait(false))
            .Select(b => new TemplatePackageBindingSource(b.Binding, b.Code))
            .ToList();
        var methodologyCodes = bindings.Select(b => b.MethodologyCode).Distinct(StringComparer.Ordinal).ToList();

        var lookupRegistryIds = version.Sheets.Where(s => !s.IsDeleted)
            .SelectMany(s => s.Tables.Where(t => !t.IsDeleted))
            .SelectMany(t => t.Columns.Where(c => !c.IsDeleted))
            .Select(c => c.LookupRegistryDefId)
            .Concat(version.HeaderFields.Where(f => !f.IsDeleted).Select(f => f.LookupRegistryDefId))
            .OfType<int>()
            .ToHashSet();

        var (permitTypes, permitGroups) = includeDependencies
            ? await ReadPermitsAsync(templateVersionId, lookupRegistryIds, ct).ConfigureAwait(false)
            : ([], []);

        var registryIds = new HashSet<int>(lookupRegistryIds);
        foreach (var permit in permitTypes)
        {
            registryIds.Add(permit.Definition.HeaderRegistryDefId);
            registryIds.UnionWith(permit.Tables.Select(t => t.RegistryDefId));
            registryIds.UnionWith(permit.Fields.Select(f => f.ListRegistryDefId).OfType<int>());
        }

        registryIds.UnionWith(permitGroups.Select(g => g.RegistryDefId));

        var registries = includeDependencies
            ? await ReadRegistriesAsync(registryIds, closure: true, ct).ConfigureAwait(false)
            : [];

        // Лише одиниці, на які справді посилаються колонки версії й поля та значення довідників.
        var unitIds = version.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).Select(c => c.UnitId)
            .Concat(version.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Rows).Select(r => r.UnitId))
            .Concat(registries.SelectMany(r => r.Fields).Select(f => f.UnitId))
            .Concat(registries.SelectMany(r => r.Values).Select(v => v.ValueUnitId))
            .OfType<int>()
            .Distinct()
            .ToList();
        var units = await ReadUnitsAsync(unitIds, ct).ConfigureAwait(false);

        var entryKeys = await ReadForeignEntryKeysAsync(version, registries, ct).ConfigureAwait(false);

        return new TemplatePackageSource(
            template,
            version,
            styles,
            conditionalFormats,
            groupRules,
            relations,
            aliases,
            methodologyCodes,
            units,
            registries,
            entryKeys,
            permitTypes,
            permitGroups,
            bindings);
    }

    private async Task<(List<TemplatePackagePermitTypeSource> Types, List<PermitGroup> Groups)> ReadPermitsAsync(
        int templateVersionId, HashSet<int> lookupRegistryIds, CancellationToken ct)
    {
        var lookupIds = lookupRegistryIds.ToList();

        var groups = await db.PermitGroups.AsNoTracking()
            .Include(g => g.Members)
            .Where(g => lookupIds.Contains(g.RegistryDefId))
            .ToListAsync(ct).ConfigureAwait(false);

        var boundTypeIds = await db.PermitSheetBindings.AsNoTracking()
            .Where(b => b.TemplateVersionId == templateVersionId)
            .Select(b => b.PermitTypeDefId)
            .ToListAsync(ct).ConfigureAwait(false);

        var tableOwnerIds = await db.PermitTypeTables.AsNoTracking()
            .Where(t => lookupIds.Contains(t.RegistryDefId))
            .Select(t => t.PermitTypeDefId)
            .ToListAsync(ct).ConfigureAwait(false);

        var typeIds = boundTypeIds
            .Concat(tableOwnerIds)
            .Concat(groups.SelectMany(g => g.Members).Select(m => m.PermitTypeDefId))
            .ToHashSet();

        var types = await db.PermitTypeDefs.AsNoTracking()
            .Where(t => typeIds.Contains(t.Id) || lookupIds.Contains(t.HeaderRegistryDefId))
            .ToListAsync(ct).ConfigureAwait(false);

        var ids = types.Select(t => t.Id).ToList();
        var tables = await db.PermitTypeTables.AsNoTracking()
            .Where(t => ids.Contains(t.PermitTypeDefId))
            .ToListAsync(ct).ConfigureAwait(false);
        var fields = await db.PermitFieldMetas.AsNoTracking()
            .Where(f => ids.Contains(f.PermitTypeDefId))
            .ToListAsync(ct).ConfigureAwait(false);

        var tablesByType = tables.ToLookup(t => t.PermitTypeDefId);
        var fieldsByType = fields.ToLookup(f => f.PermitTypeDefId);

        return (
            [.. types.Select(t => new TemplatePackagePermitTypeSource(t, [.. tablesByType[t.Id]], [.. fieldsByType[t.Id]]))],
            groups);
    }

    private async Task<Dictionary<int, TemplatePackageUnitSource>> ReadUnitsAsync(List<int> unitIds, CancellationToken ct)
        => (await db.Units.AsNoTracking()
                .Where(u => unitIds.Contains(u.Id))
                .Select(u => new { u.Id, u.Code, u.SymbolL10n })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(u => u.Id, u => new TemplatePackageUnitSource(u.Code, u.SymbolL10n));

    private async Task<List<TemplatePackageRegistrySource>> ReadRegistriesAsync(
        HashSet<int> seed, bool closure, CancellationToken ct)
    {
        // Замикання за полями-посиланнями: довідник, на який посилається поле довідника, теж їде в пакеті.
        var all = new HashSet<int>(seed);
        var frontier = closure ? seed.ToList() : [];
        while (frontier.Count > 0)
        {
            var referenced = await db.RegistryFieldDefs.AsNoTracking()
                .Where(f => frontier.Contains(f.RegistryDefId) && f.RefRegistryDefId != null)
                .Select(f => f.RefRegistryDefId!.Value)
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false);

            frontier = [.. referenced.Where(all.Add)];
        }

        var ids = all.ToList();

        // Реєстри дозволів (шапка, таблиці типів, приховані реєстри груп) — БЕЗ записів: записи там — самі дозволи.
        var permitTypeHeaders = db.PermitTypeDefs.Select(t => t.HeaderRegistryDefId);
        var permitTypeTables = db.PermitTypeTables.Select(t => t.RegistryDefId);
        var permitGroupRegistries = db.PermitGroups.Select(g => g.RegistryDefId);
        var permitOwned = (await permitTypeHeaders
                .Concat(permitTypeTables)
                .Concat(permitGroupRegistries)
                .Where(id => ids.Contains(id))
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();

        var definitions = await db.RegistryDefs.AsNoTracking()
            .Where(r => ids.Contains(r.Id))
            .ToListAsync(ct).ConfigureAwait(false);
        var fields = (await db.RegistryFieldDefs.AsNoTracking()
                .Where(f => ids.Contains(f.RegistryDefId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(f => f.RegistryDefId);
        var levels = (await db.RegistryLevelDefs.AsNoTracking()
                .Where(l => ids.Contains(l.RegistryDefId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(l => l.RegistryDefId);
        var keys = await db.RegistryKeyDefs.AsNoTracking()
            .Where(k => ids.Contains(k.RegistryDefId))
            .ToListAsync(ct).ConfigureAwait(false);
        var keyIds = keys.Select(k => k.Id).ToList();
        var keyFields = (await db.RegistryKeyFields.AsNoTracking()
                .Where(k => keyIds.Contains(k.RegistryKeyDefId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(k => k.RegistryKeyDefId);
        var keysByRegistry = keys.ToLookup(k => k.RegistryDefId);
        var rules = (await db.RegistryRuleDefs.AsNoTracking()
                .Where(r => ids.Contains(r.RegistryDefId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(r => r.RegistryDefId);

        var withEntries = ids.Where(id => !permitOwned.Contains(id)).ToList();
        var entries = (await db.RegistryEntries.AsNoTracking()
                .Where(e => withEntries.Contains(e.RegistryDefId) && !e.IsDeleted)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(e => e.RegistryDefId);

        // ⚠ Значення — з'єднанням із записами, а не переліком Id: записів у довіднику бувають тисячі.
        var values = (await (
                    from value in db.RegistryValues.AsNoTracking()
                    join entry in db.RegistryEntries.AsNoTracking() on value.RegistryEntryId equals entry.Id
                    where withEntries.Contains(entry.RegistryDefId) && !entry.IsDeleted
                    select new { entry.RegistryDefId, Value = value })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(x => x.RegistryDefId, x => x.Value);

        return [.. definitions.Select(r => new TemplatePackageRegistrySource(
            r,
            [.. fields[r.Id]],
            [.. levels[r.Id]],
            [.. keysByRegistry[r.Id]],
            [.. keysByRegistry[r.Id].SelectMany(k => keyFields[k.Id])],
            [.. entries[r.Id]],
            [.. values[r.Id]],
            permitOwned.Contains(r.Id),
            [.. rules[r.Id]]))];
    }

    /// <summary>
    /// Коди записів, на які посилається граф, але яких немає серед вивантажених (видалені записи, записи реєстрів
    /// дозволів, записи поза замиканням): правило «рядок не рахується», батьки й посилання значень.
    /// </summary>
    private async Task<Dictionary<long, TemplatePackageEntryKey>> ReadForeignEntryKeysAsync(
        Domain.Entities.Configuration.TemplateVersion? version,
        List<TemplatePackageRegistrySource> registries,
        CancellationToken ct)
    {
        var loaded = registries.SelectMany(r => r.Entries).Select(e => e.Id).ToHashSet();

        var wanted = (version?.Sheets ?? []).Where(s => !s.IsDeleted)
            .SelectMany(s => s.Tables.Where(t => !t.IsDeleted))
            .SelectMany(t => t.RowExclusion?.CountedEntryIds ?? [])
            .Concat(registries.SelectMany(r => r.Entries).Select(e => e.ParentEntryId).OfType<long>())
            .Concat(registries.SelectMany(r => r.Values).Select(v => v.ValueRefEntryId).OfType<long>())
            .Where(id => !loaded.Contains(id))
            .Distinct()
            .ToList();

        var result = new Dictionary<long, TemplatePackageEntryKey>();
        foreach (var chunk in wanted.Chunk(2000))
        {
            var ids = chunk.ToList();
            var rows = await (
                    from entry in db.RegistryEntries.AsNoTracking()
                    join registry in db.RegistryDefs.AsNoTracking() on entry.RegistryDefId equals registry.Id
                    where ids.Contains(entry.Id)
                    select new { entry.Id, Registry = registry.Code, entry.Code })
                .ToListAsync(ct).ConfigureAwait(false);

            foreach (var row in rows)
            {
                result[row.Id] = new TemplatePackageEntryKey(row.Registry, row.Code);
            }
        }

        return result;
    }
}
