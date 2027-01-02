using Ecr.Application.Catalogue;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Flert;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Catalogue;

/// <summary>
/// Reads the definitions for <see cref="ISystemCatalogueStore"/>: seven commands for the list, four for the details of any number of things.
/// Nothing is asked by a code: permits by their types, gas by the roles of its registries.
/// </summary>
public sealed class SystemCatalogueStore(EcrDbContext db, IUnitCatalog units, SystemCatalogueCache kept, IClock clock) : ISystemCatalogueStore
{
    /// <summary>Definitions of one kind at most.</summary>
    public const int MaxPerKind = 10_000;

    private const string IndexKey = "index";
    private static readonly (string Role, string Level, string Grain)[] GasLevels =
    [
        (FlertCompositionSchema.StreamRole, "flow", CatalogueGrains.GasFlow),
        (FlertCompositionSchema.CaseRole, "variant", CatalogueGrains.GasVariant),
        (FlertCompositionSchema.CompositionRole, "component", CatalogueGrains.GasComponent),
    ];

    /// <inheritdoc />
    public async Task<CatalogueIndex> IndexAsync(CancellationToken ct) => (await KeptAsync(ct).ConfigureAwait(false)).Index;

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, CatalogueDetail>> DetailsAsync(IReadOnlyCollection<CatalogueEntry> entries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var result = new Dictionary<string, CatalogueDetail>(StringComparer.OrdinalIgnoreCase);
        var unread = new List<CatalogueEntry>();
        foreach (var entry in entries)
        {
            if (kept.Get<CatalogueDetail>(Key(entry)) is { } detail)
            {
                result[entry.Item.Address] = detail;
            }
            else
            {
                unread.Add(entry);
            }
        }

        if (unread.Count == 0)
        {
            return result;
        }

        var index = await KeptAsync(ct).ConfigureAwait(false);
        var addresses = index.ByRegistry;
        var unitCodes = (await units.GetAsync(ct).ConfigureAwait(false)).Units.Values.GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First().Code);
        string? Unit(int? id) => id is { } unit ? unitCodes.GetValueOrDefault(unit) : null;
        string? Address(int? registry) => registry is { } id ? addresses.GetValueOrDefault(id) : null;
        var read = unread.ToDictionary(e => e, _ => (Fields: new List<CatalogueFieldDto>(), Links: new List<CatalogueLinkDto>()));
        ILookup<int, CatalogueEntry> Of(params string[] kinds) => unread.Where(e => kinds.Contains(e.Item.Kind)).ToLookup(e => e.DefinitionId);

        // All four are asked every time, also for no things of the kind: the price is the same whatever is asked together.
        var tables = Of(CatalogueKinds.Table);
        var tableIds = tables.Select(t => t.Key).ToList();
        foreach (var column in await db.ColumnDefs.AsNoTracking()
                     .Where(c => tableIds.Contains(c.TableDefId) && !c.IsDeleted)
                     .OrderBy(c => c.TableDefId).ThenBy(c => c.Ordinal).ThenBy(c => c.Id)
                     .Select(c => new { c.TableDefId, c.Code, c.HeaderL10n, c.DataType, c.UnitId, c.IsBusinessKey, c.IsMonthColumn, c.MonthNumber, c.LookupRegistryDefId })
                     .ToListAsync(ct).ConfigureAwait(false))
        {
            var to = Address(column.LookupRegistryDefId);
            foreach (var entry in tables[column.TableDefId])
            {
                read[entry].Fields.Add(new CatalogueFieldDto(
                    column.Code, CatalogueNames.Of(column.HeaderL10n, column.Code), column.DataType.ToString(), Unit(column.UnitId),
                    column.IsBusinessKey, column.IsMonthColumn ? column.MonthNumber : null, to, null, null, null));
                if (to is not null)
                {
                    read[entry].Links.Add(new CatalogueLinkDto(to, false, column.Code));
                }
            }
        }

        var registries = Of(CatalogueKinds.Registry, CatalogueKinds.Permit, CatalogueKinds.PermitTable, CatalogueKinds.Gas);
        var registryIds = registries.Select(r => r.Key).ToList();
        foreach (var field in await db.RegistryFieldDefs.AsNoTracking()
                     .Where(f => f.RetiredAt == null
                                 && (registryIds.Contains(f.RegistryDefId)
                                     || (f.RelationKind == RegistryRelationKind.Composition && f.RefRegistryDefId != null
                                         && registryIds.Contains(f.RefRegistryDefId.Value))))
                     .OrderBy(f => f.RegistryDefId).ThenBy(f => f.Ordinal).ThenBy(f => f.Id)
                     .Select(f => new { f.RegistryDefId, f.Code, f.NameL10n, f.DataType, f.UnitId, f.IsKey, f.RefRegistryDefId, f.RelationKind })
                     .ToListAsync(ct).ConfigureAwait(false))
        {
            var to = Address(field.RefRegistryDefId);
            foreach (var entry in registries[field.RegistryDefId])
            {
                read[entry].Fields.Add(new CatalogueFieldDto(
                    field.Code, CatalogueNames.Of(field.NameL10n, field.Code), field.DataType.ToString(), Unit(field.UnitId), field.IsKey, null, to, null, null, null));
                if (to is not null)
                {
                    read[entry].Links.Add(new CatalogueLinkDto(to, false, field.Code));
                }
            }

            // The rows of the other registry are parts of this entry: one here, many there.
            if (field is { RelationKind: RegistryRelationKind.Composition, RefRegistryDefId: { } owner } && Address(field.RegistryDefId) is { } parts)
            {
                foreach (var entry in registries[owner])
                {
                    read[entry].Links.Add(new CatalogueLinkDto(parts, true, field.Code));
                }
            }
        }

        var calculations = Of(CatalogueKinds.Pi);
        var calculationIds = calculations.Select(c => c.Key).ToList();
        PiCalculation? Pi(int id) => index.Calculations.GetValueOrDefault(id);
        int? VersionOf(int id) => Pi(id)?.MethodologyId is { } methodology && index.LiveVersions.TryGetValue(methodology, out var live) ? live : null;
        var versions = Of(CatalogueKinds.MethodologyResult);
        var versionIds = versions.Select(v => v.Key).Union(calculationIds.Select(VersionOf).OfType<int>()).ToList();
        var resultUnits = new Dictionary<(int Version, string Code), string?>();
        foreach (var output in await db.MethodologyOutputs.AsNoTracking()
                     .Where(o => versionIds.Contains(o.MethodologyVersionId))
                     .OrderBy(o => o.MethodologyVersionId).ThenBy(o => o.Ordinal).ThenBy(o => o.Id)
                     .Select(o => new { o.MethodologyVersionId, o.Code, o.UnitId, o.IsPerSubstance })
                     .ToListAsync(ct).ConfigureAwait(false))
        {
            resultUnits[(output.MethodologyVersionId, output.Code.ToUpperInvariant())] = Unit(output.UnitId);
            foreach (var entry in versions[output.MethodologyVersionId])
            {
                read[entry].Fields.Add(new CatalogueFieldDto(
                    output.Code, CatalogueNames.Of(null, output.Code), nameof(CellDataType.Decimal), Unit(output.UnitId), false, null, null, null, null,
                    output.IsPerSubstance));
            }
        }

        foreach (var column in await db.CalcSubjectViewColumns.AsNoTracking()
                     .Where(c => calculationIds.Contains(c.CalcSubjectId) && c.IsVisible)
                     .OrderBy(c => c.CalcSubjectId).ThenBy(c => c.Ordinal)
                     .Select(c => new { c.CalcSubjectId, c.Kind, c.SourceName, c.ColumnName, c.DataType })
                     .ToListAsync(ct).ConfigureAwait(false))
        {
            var isKey = column.Kind == CalcSubjectViewColumnKind.Input
                        && Pi(column.CalcSubjectId)?.KeyColumns.Split(';', StringSplitOptions.TrimEntries)
                            .Contains(column.SourceName, StringComparer.OrdinalIgnoreCase) == true;
            var unit = column.Kind == CalcSubjectViewColumnKind.Output && VersionOf(column.CalcSubjectId) is { } version
                ? resultUnits.GetValueOrDefault((version, column.SourceName.ToUpperInvariant()))
                : null;
            var role = column.Kind switch
            {
                CalcSubjectViewColumnKind.Input => CatalogueFieldRoles.Input,
                CalcSubjectViewColumnKind.Output => CatalogueFieldRoles.MethodologyResult,
                CalcSubjectViewColumnKind.Permit => CatalogueFieldRoles.Permit,
                _ => CatalogueFieldRoles.Service,
            };
            foreach (var entry in calculations[column.CalcSubjectId])
            {
                read[entry].Fields.Add(new CatalogueFieldDto(
                    column.ColumnName, CatalogueNames.Of(null, column.ColumnName), column.DataType, unit, isKey, null, null, role, column.SourceName, null));
            }
        }

        foreach (var (entry, (fields, links)) in read)
        {
            var detail = new CatalogueDetail(fields, links);
            kept.Set(Key(entry), detail, fields.Count + links.Count);
            result[entry.Item.Address] = detail;
        }

        return result;
    }

    /// <summary>With the definition in it: a newly published version of the same address has other fields.</summary>
    private static string Key(CatalogueEntry entry) => FormattableString.Invariant($"detail:{entry.DefinitionId}:{entry.Item.Address}");

    private static readonly CatalogueUseDto Join = new(CatalogueUses.Join, null, null);

    private static CatalogueUseDto Yes(string? insert) => new(CatalogueUses.Yes, insert, null);

    private static CatalogueUseDto NotYet(string reason) => new(CatalogueUses.NotYet, null, reason);

    private async Task<Kept> KeptAsync(CancellationToken ct)
    {
        if (kept.Get<Kept>(IndexKey) is { } known)
        {
            return known;
        }

        await kept.Reading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (kept.Get<Kept>(IndexKey) is { } meanwhile)
            {
                return meanwhile;
            }

            var read = await ReadAsync(ct).ConfigureAwait(false);
            kept.Set(IndexKey, read, read.Index.Entries.Count);
            return read;
        }
        finally
        {
            kept.Reading.Release();
        }
    }

    private async Task<Kept> ReadAsync(CancellationToken ct)
    {
        var entries = new Dictionary<string, CatalogueEntry>(StringComparer.OrdinalIgnoreCase);
        var byRegistry = new Dictionary<int, string>();
        var incomplete = false;
        void Add(string address, string kind, string code, CatalogueNames names, CatalogueNames? owner, string grain, string time, int id, string? registry, CatalogueUseDto script,
            CatalogueUseDto dataset, params int[] registries)
            => entries.TryAdd(
                address, new CatalogueEntry(new CatalogueItemDto(address, kind, code, names, owner, grain, time, registry, script, dataset), id, registries));
        async Task<List<T>> UpToLimitAsync<T>(IQueryable<T> query)
        {
            var rows = await query.Take(MaxPerKind + 1).ToListAsync(ct).ConfigureAwait(false);
            incomplete |= rows.Count > MaxPerKind;
            return rows;
        }

        // The live version of a template is the last published one, as in MethodologyStore.LiveTablesAsync.
        var published = db.TemplateVersions.AsNoTracking().Where(v => v.Status == TemplateVersionStatus.Published);
        var tables = await UpToLimitAsync(
                     from table in db.TableDefs.AsNoTracking()
                     join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                     join version in published on sheet.TemplateVersionId equals version.Id
                     join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
                     where !table.IsDeleted && !sheet.IsDeleted
                           && !published.Any(n => n.TemplateId == version.TemplateId
                                                  && (n.PublishedAt > version.PublishedAt || (n.PublishedAt == version.PublishedAt && n.Id > version.Id)))
                     orderby table.Id
                     select new { table.Id, table.Code, table.NameL10n, table.LayoutKind, Sheet = sheet.Code, Template = template.Code, Owner = template.NameL10n })
                     .ConfigureAwait(false);
        var single = tables.CountBy(t => (t.Template, t.Code)).Where(c => c.Value == 1).Select(c => c.Key).ToHashSet();
        foreach (var t in tables)
        {
            Add($"template/{t.Template}/{t.Sheet}/{t.Code}", CatalogueKinds.Table, t.Code, CatalogueNames.Of(t.NameL10n, t.Code),
                CatalogueNames.Of(t.Owner, t.Template), CatalogueGrains.TableRow,
                t.LayoutKind == TableLayoutKind.Static ? CatalogueTimes.None : CatalogueTimes.Month, t.Id, null,
                single.Contains((t.Template, t.Code)) ? Yes($"rows from {t.Template}.{t.Code};") : NotYet(CatalogueUseReasons.CodeNotSingle), Yes(null));
        }

        var registries = await UpToLimitAsync(
            db.RegistryDefs.AsNoTracking().Where(r => r.IsActive).OrderBy(r => r.Id)
                .Select(r => new
                {
                    r.Id, r.Code, r.NameL10n, r.IsTemporal, r.SystemRole,
                    Owner = db.RegistryFieldDefs
                        .Where(f => f.RegistryDefId == r.Id && f.RelationKind == RegistryRelationKind.Composition && f.RefRegistryDefId != null)
                        .OrderBy(f => f.Id).Select(f => f.RefRegistryDefId).FirstOrDefault(),
                })).ConfigureAwait(false);
        var byId = registries.ToDictionary(r => r.Id);
        var types = await UpToLimitAsync(
            db.PermitTypeDefs.AsNoTracking().OrderBy(t => t.Id)
                .Select(t => new { t.Id, t.Code, t.NameL10n, t.HeaderRegistryDefId, t.Status })).ConfigureAwait(false);
        var permitTables = await UpToLimitAsync(
            db.PermitTypeTables.AsNoTracking().OrderBy(t => t.PermitTypeDefId).ThenBy(t => t.Ordinal)
                .Select(t => new { t.PermitTypeDefId, t.Code, t.NameL10n, t.RegistryDefId })).ConfigureAwait(false);
        // Hidden from the list of registries too (ListRegistriesHandler): lists of one type of permit and groups of permits.
        var helpers = await db.PermitFieldMetas.AsNoTracking()
            .Where(m => m.ListScope == PermitListScope.TypeOnly && m.ListRegistryDefId != null).Select(m => m.ListRegistryDefId!.Value)
            .Union(db.PermitGroups.AsNoTracking().Select(g => g.RegistryDefId))
            .ToListAsync(ct).ConfigureAwait(false);
        var behind = types.Select(t => t.HeaderRegistryDefId).Concat(permitTables.Select(t => t.RegistryDefId)).Concat(helpers).ToHashSet();
        foreach (var type in types.Where(t => t.Status == PermitTypeStatus.Published))
        {
            var names = CatalogueNames.Of(type.NameL10n, type.Code);
            var address = $"permit/{type.Code}";
            Add(address, CatalogueKinds.Permit, type.Code, names, null, CatalogueGrains.Permit, CatalogueTimes.InForce,
                type.HeaderRegistryDefId, byId.GetValueOrDefault(type.HeaderRegistryDefId)?.Code, NotYet(CatalogueUseReasons.NoReader), Join, type.HeaderRegistryDefId);
            byRegistry[type.HeaderRegistryDefId] = address;
            foreach (var table in permitTables.Where(t => t.PermitTypeDefId == type.Id))
            {
                var own = $"{address}/{table.Code}";
                Add(own, CatalogueKinds.PermitTable, table.Code, CatalogueNames.Of(table.NameL10n, table.Code), names,
                    CatalogueGrains.PermitTableRow, CatalogueTimes.InForce, table.RegistryDefId,
                    byId.GetValueOrDefault(table.RegistryDefId)?.Code, NotYet(CatalogueUseReasons.NoReader), Join, table.RegistryDefId, type.HeaderRegistryDefId);
                byRegistry[table.RegistryDefId] = own;
            }
        }

        (bool IsTemporal, int? Owner)? Known(int id) => byId.TryGetValue(id, out var r) ? (r.IsTemporal, r.Owner) : null;
        foreach (var r in registries.Where(r => !behind.Contains(r.Id)))
        {
            var names = CatalogueNames.Of(r.NameL10n, r.Code);
            var (role, level, grain) = GasLevels.FirstOrDefault(g => string.Equals(g.Role, r.SystemRole, StringComparison.Ordinal));
            var address = role is null ? $"registry/{r.Code}" : $"gas/{level}";
            Add(address, role is null ? CatalogueKinds.Registry : CatalogueKinds.Gas, r.Code, names, null, role is null ? CatalogueGrains.Entry : grain,
                role is not null || ListRegistriesHandler.RequiresAsOf(r.Id, Known) ? CatalogueTimes.InForce : CatalogueTimes.None, r.Id, r.Code,
                Yes($"REGCOUNT(\"{r.Code}\", true)"), Join, r.Id);
            byRegistry[r.Id] = address;
        }

        var calculations = new Dictionary<int, PiCalculation>();
        foreach (var c in await UpToLimitAsync(
                     db.CalcSubjects.AsNoTracking().Where(s => s.ShadowOfId == null && s.IsActive && s.DeletedAt == null).OrderBy(s => s.Id)
                         .Select(s => new
                         {
                             s.Id, s.Code, s.Name, s.Grain, s.RowKeyColumns, s.MethodologyId,
                             FirstInput = db.CalcSubjectViewColumns
                                 .Where(v => v.CalcSubjectId == s.Id && v.Kind == CalcSubjectViewColumnKind.Input && v.IsVisible
                                             && v.DataType != CalcSubjectValueTypes.Text
                                             && !(";" + s.RowKeyColumns.Replace("; ", ";").Replace(" ;", ";") + ";").Contains(";" + v.SourceName + ";"))
                                 .OrderBy(v => v.Ordinal).Select(v => v.SourceName).FirstOrDefault(),
                             Others = db.CalcSubjectMethodologyRules.Any(r => r.CalcSubjectId == s.Id && r.MethodologyId != s.MethodologyId),
                         })).ConfigureAwait(false))
        {
            calculations[c.Id] = new PiCalculation(c.RowKeyColumns, c.Others ? null : c.MethodologyId);
            Add($"pi/{c.Code}", CatalogueKinds.Pi, c.Code, new CatalogueNames(c.Name, c.Name, c.Name), null,
                c.Grain switch { CalcSubjectGrain.Event => CatalogueGrains.PiEvent, CalcSubjectGrain.Day => CatalogueGrains.PiDay, _ => CatalogueGrains.PiMonth },
                CatalogueTimes.Month, c.Id, null,
                c.Grain == CalcSubjectGrain.Event ? NotYet(CatalogueUseReasons.EventEnd)
                    : c.FirstInput is { } input && input.IndexOfAny(['"', '\\']) < 0
                    ? new CatalogueUseDto(CatalogueUses.Yes, $"STREAMVALUE(\"{c.Code}\", \"{input}\", period.End)", CatalogueUseReasons.NewestOfAnyKey)
                    : NotYet(CatalogueUseReasons.NoInput),
                Yes(null));
        }

        var today = DateOnly.FromDateTime(clock.UtcNow);
        // The version in force today; with none in force the next one.
        var ready = db.MethodologyVersions.AsNoTracking().Where(v => v.Status == TemplateVersionStatus.Published && v.EffectiveFrom != null);
        var live = new Dictionary<int, int>();
        foreach (var m in await UpToLimitAsync(
                     from version in ready
                     join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
                     where methodology.IsActive && db.MethodologyOutputs.Any(o => o.MethodologyVersionId == version.Id)
                           && !ready.Any(n => n.MethodologyId == version.MethodologyId
                                              && ((n.EffectiveFrom == version.EffectiveFrom && n.Id > version.Id)
                                                  || (version.EffectiveFrom <= today && n.EffectiveFrom <= today && n.EffectiveFrom > version.EffectiveFrom)
                                                  || (version.EffectiveFrom > today && n.EffectiveFrom < version.EffectiveFrom)))
                     orderby version.Id
                     select new
                     {
                         version.Id, version.MethodologyId, methodology.Code, methodology.NameL10n,
                         PerSubstance = db.MethodologyOutputs.Any(o => o.MethodologyVersionId == version.Id && o.IsPerSubstance),
                     }).ConfigureAwait(false))
        {
            live[m.MethodologyId] = m.Id;
            Add($"result/{m.Code}", CatalogueKinds.MethodologyResult, m.Code, CatalogueNames.Of(m.NameL10n, m.Code), null,
                m.PerSubstance ? CatalogueGrains.SubstanceResult : CatalogueGrains.MethodologyResult, CatalogueTimes.Month, m.Id,
                null, NotYet(CatalogueUseReasons.NoReader), NotYet(CatalogueUseReasons.NoReader));
        }

        return new Kept(new CatalogueIndex(entries, incomplete), byRegistry, calculations, live);
    }

    private sealed record Kept(
        CatalogueIndex Index, IReadOnlyDictionary<int, string> ByRegistry, IReadOnlyDictionary<int, PiCalculation> Calculations,
        IReadOnlyDictionary<int, int> LiveVersions);

    /// <summary>Key columns of a calculation, and its methodology when it is the only one.</summary>
    private sealed record PiCalculation(string KeyColumns, int? MethodologyId);
}
