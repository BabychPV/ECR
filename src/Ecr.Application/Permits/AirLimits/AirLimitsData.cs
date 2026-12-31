// src/Ecr.Application/Permits/AirLimits/AirLimitsData.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Nae;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;

namespace Ecr.Application.Permits.AirLimits;

/// <summary>A registry row read with its values by field code.</summary>
/// <param name="Entry">The entry.</param>
/// <param name="Values">Values by the name of the field in the application (<see cref="AirLimitsSchema.KeyOf"/>).</param>
/// <param name="Version">System version of the row (what <c>GET …/rows</c> gives as <c>version</c>); <c>null</c> — unknown.</param>
internal sealed record AirRow(RegistryEntry Entry, IReadOnlyDictionary<string, RegistryRowValue> Values, RegistryRowStamp? Version = null)
{
    /// <summary>The version as the generic batch write takes it (<c>baseVersion</c>); <c>null</c> — unknown.</summary>
    public string? VersionToken => Version is { } v ? Registries.Rows.RegistryRowVersion.Encode(v) : null;

    /// <summary>
    /// Value of a field in its JSON form for the card: number (Int / Decimal), text, ISO date, bool, or the lookup target id.
    /// </summary>
    /// <param name="field">The field.</param>
    public object? Value(RegistryFieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (!Values.TryGetValue(AirLimitsSchema.KeyOf(field), out var v))
        {
            return null;
        }

        return field.DataType switch
        {
            Domain.Enums.CellDataType.Int or Domain.Enums.CellDataType.Decimal => v.Numeric,
            Domain.Enums.CellDataType.Date => v.Date is { } d ? d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null,
            Domain.Enums.CellDataType.Bool => v.Bool,
            Domain.Enums.CellDataType.Lookup => v.RefEntryId,
            _ => v.Text ?? v.Numeric?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Text value of a field.</summary>
    public string? Text(string code) => Values.TryGetValue(code, out var v) ? v.Text : null;

    /// <summary>Number of a field.</summary>
    public decimal? Number(string code) => Values.TryGetValue(code, out var v) ? v.Numeric : null;

    /// <summary>Lookup target of a field.</summary>
    public long? Ref(string code) => Values.TryGetValue(code, out var v) ? v.RefEntryId : null;
}

/// <summary>The registries of the air-limits permit, resolved once per request.</summary>
internal sealed class AirTables
{
    /// <summary>Code of the permit type the tables belong to.</summary>
    public required string TypeCode { get; init; }

    /// <summary>Sources table.</summary>
    public required RegistryDef Sources { get; init; }

    /// <summary>Substances table.</summary>
    public required RegistryDef Substances { get; init; }

    /// <summary>Permit header.</summary>
    public required RegistryDef Header { get; init; }

    /// <summary>NAE tree.</summary>
    public required RegistryDef Nae { get; init; }

    /// <summary>Substance registry; <c>null</c> when it does not exist.</summary>
    public RegistryDef? SubstanceRegistry { get; init; }

    /// <summary>Permit number of a header row (field of role <see cref="PermitFieldRoles.Number"/>); <c>null</c> - empty.</summary>
    /// <param name="permit">Row of <see cref="Header"/>.</param>
    public string? PermitNumber(AirRow permit)
    {
        ArgumentNullException.ThrowIfNull(permit);
        return PermitHeaderRoles.Of(Header).Find(PermitFieldRoles.Number) is { } field ? permit.Text(AirLimitsSchema.KeyOf(field)) : null;
    }

    /// <summary>Id of the field with a role.</summary>
    /// <param name="def">Registry.</param>
    /// <param name="role">Role (<see cref="Registries.RegistryFieldRoles"/>).</param>
    /// <exception cref="BusinessRuleException"><c>ECR-REG-0422 fieldRoleMissing</c>: which registry, which role, where to set it.</exception>
    public static int FieldOfRole(RegistryDef def, string role)
    {
        ArgumentNullException.ThrowIfNull(def);
        return Registries.RegistryFieldRoles.Find(def, role)?.Id ?? throw RoleMissing(def, role);
    }

    private static BusinessRuleException RoleMissing(RegistryDef def, string role)
        => new(
            "ECR-REG-0422",
            $"Registry {def.Code} has no field with the role {role}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REG-0422.fieldRoleMissing",
                ["registryCode"] = def.Code,
                ["role"] = role,
            });

    /// <summary>Id of a field by its name in the application.</summary>
    public static int Field(RegistryDef def, string key) => FieldDef(def, key).Id;

    /// <summary>Values with the codes the fields have in this table - what the registry writer takes.</summary>
    /// <param name="def">Table registry.</param>
    /// <param name="values">Values by <see cref="AirLimitsSchema.KeyOf"/>.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-REG-0422 fieldRoleMissing</c>: a value without a column is refused, never dropped.</exception>
    public static Dictionary<string, object?> Stored(RegistryDef def, IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var stored = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (value is not null || AirLimitsSchema.FieldOf(def, key) is not null)
            {
                stored[FieldDef(def, key).Code] = value;
            }
        }

        return stored;
    }

    private static RegistryFieldDef FieldDef(RegistryDef def, string key)
        => AirLimitsSchema.FieldOf(def, key) ?? throw RoleMissing(def, AirLimitsSchema.ColumnRoles.GetValueOrDefault(key, key));
}

/// <summary>A permit type with emission tables.</summary>
/// <param name="Code">Type code.</param>
/// <param name="HeaderRegistryDefId">Header registry.</param>
/// <param name="SourcesRegistryDefId">Table of sources.</param>
/// <param name="SubstancesRegistryDefId">Table of substances.</param>
internal sealed record AirType(string Code, int HeaderRegistryDefId, int SourcesRegistryDefId, int SubstancesRegistryDefId);

/// <summary>Reads the air-limits registries through the existing registry ports (no SQL of its own).</summary>
internal sealed class AirLimitsData(
    IPermitTypeStore permits, IRegistryStore registries, IRegistryRowsQuery rows, AirLimitsSettings settings)
{
    private const int Chunk = 400;

    // One import reads the same big lists many times; they are cached per request and dropped after every write (Invalidate).
    private readonly Dictionary<int, IReadOnlyList<RegistryEntry>> _entries = [];
    private readonly Dictionary<int, IReadOnlyList<RegistryRowValue>> _fieldValues = [];

    /// <summary>Drops the cached lists: call after any write.</summary>
    public void Invalidate()
    {
        _entries.Clear();
        _fieldValues.Clear();
    }

    private async Task<IReadOnlyList<RegistryEntry>> EntriesAsync(RegistryDef def, CancellationToken ct)
    {
        if (!_entries.TryGetValue(def.Id, out var list))
        {
            list = await rows.ListEntriesAsync(def.Id, null, ct).ConfigureAwait(false);
            _entries[def.Id] = list;
        }

        return list;
    }

    private async Task<IReadOnlyList<RegistryRowValue>> FieldValuesAsync(int fieldId, CancellationToken ct)
    {
        if (!_fieldValues.TryGetValue(fieldId, out var list))
        {
            list = await rows.ListFieldValuesAsync([fieldId], null, ct).ConfigureAwait(false);
            _fieldValues[fieldId] = list;
        }

        return list;
    }

    // Type of the permit this request works with; null - no permit named: the first type with emission tables.
    private string? _typeCode;

    /// <summary>
    /// Published permit types with both emission tables, found by the role of the table. Two reads whatever the number of types.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<AirType>> TypesAsync(CancellationToken ct)
    {
        var tables = (await permits.ListAllTablesAsync(ct).ConfigureAwait(false)).ToLookup(t => (t.PermitTypeDefId, t.SystemRole));
        var types = new List<AirType>();
        foreach (var type in (await permits.ListSummariesAsync(ct).ConfigureAwait(false)).OrderBy(t => t.Id))
        {
            if (type.Status == Domain.Enums.PermitTypeStatus.Published
                && tables[(type.Id, AirLimitsSchema.SourcesRole)].FirstOrDefault() is { } sources
                && tables[(type.Id, AirLimitsSchema.SubstancesRole)].FirstOrDefault() is { } substances)
            {
                types.Add(new AirType(type.Code, type.HeaderRegistryDefId, sources.RegistryDefId, substances.RegistryDefId));
            }
        }

        return types;
    }

    /// <summary>Every later read of this request is about this permit type.</summary>
    /// <param name="typeCode">Type of the permit; <c>null</c> - not known.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> - the type has no emission tables.</returns>
    public async Task<bool> SelectAsync(string? typeCode, CancellationToken ct)
    {
        if (typeCode is not null && (await TypesAsync(ct).ConfigureAwait(false)).All(t => t.Code != typeCode))
        {
            return false;
        }

        _typeCode = typeCode;
        return true;
    }

    /// <summary>
    /// Registries of the selected type (<see cref="SelectAsync"/>), else of the first one; <c>422 airNotProvisioned</c> when no type
    /// with emission tables is published yet.
    /// </summary>
    public async Task<AirTables> TablesAsync(CancellationToken ct)
    {
        var type = (await TypesAsync(ct).ConfigureAwait(false)).FirstOrDefault(t => _typeCode is null || t.Code == _typeCode);
        var sources = type is null ? null : await registries.FindDefinitionByIdAsync(type.SourcesRegistryDefId, ct).ConfigureAwait(false);
        var substances = type is null ? null : await registries.FindDefinitionByIdAsync(type.SubstancesRegistryDefId, ct).ConfigureAwait(false);
        var header = type is null ? null : await registries.FindDefinitionByIdAsync(type.HeaderRegistryDefId, ct).ConfigureAwait(false);
        var nae = await registries.FindDefinitionAsync(settings.NaeRegistryCode, ct).ConfigureAwait(false);

        if (type is null || sources is null || substances is null || header is null || nae is null)
        {
            throw new BusinessRuleException(
                "ECR-IMP-0422",
                "The Air Limits Import permit type is not provisioned (or the NAE tree does not exist).",
                new Dictionary<string, object?> { ["messageKey"] = AirLimitsKeys.NotProvisioned });
        }

        return new AirTables
        {
            TypeCode = type.Code,
            Sources = sources,
            Substances = substances,
            Header = header,
            Nae = nae,
            SubstanceRegistry = await registries.FindDefinitionAsync(settings.SubstanceRegistryCode, ct).ConfigureAwait(false),
        };
    }

    /// <summary>Ids of the live entries of a table whose lookup field points at <paramref name="targets"/> (any of them).</summary>
    public async Task<HashSet<long>> EntriesPointingAtAsync(
        RegistryDef def, string fieldCode, IReadOnlyCollection<long> targets, CancellationToken ct)
    {
        if (targets.Count == 0)
        {
            return [];
        }

        var wanted = targets as ISet<long> ?? targets.ToHashSet();
        var values = await FieldValuesAsync(AirTables.Field(def, fieldCode), ct).ConfigureAwait(false);
        var hit = values.Where(v => v.RefEntryId is { } r && wanted.Contains(r)).Select(v => v.RegistryEntryId).ToHashSet();
        return await LiveAsync(def, hit, ct).ConfigureAwait(false);
    }

    /// <summary>Entries of <paramref name="ids"/> that are not deleted.</summary>
    public async Task<HashSet<long>> LiveAsync(RegistryDef def, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var live = (await EntriesAsync(def, ct).ConfigureAwait(false)).Where(e => !e.IsDeleted).Select(e => e.Id).ToHashSet();
        return [.. ids.Where(live.Contains)];
    }

    /// <summary>Reads entries with all their values.</summary>
    public async Task<Dictionary<long, AirRow>> ReadAsync(RegistryDef def, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var result = new Dictionary<long, AirRow>();
        if (ids.Count == 0)
        {
            return result;
        }

        var idSet = ids as ISet<long> ?? ids.ToHashSet();
        var entries = (await EntriesAsync(def, ct).ConfigureAwait(false)).Where(e => idSet.Contains(e.Id)).ToDictionary(e => e.Id);
        var codeById = def.Fields.ToDictionary(f => f.Id, AirLimitsSchema.KeyOf);

        foreach (var chunk in ids.Where(entries.ContainsKey).Chunk(Chunk))
        {
            var slice = await rows.ReadRowsAsync(chunk, null, ct).ConfigureAwait(false);
            foreach (var group in slice.Values.GroupBy(v => v.RegistryEntryId))
            {
                var values = group.Where(v => codeById.ContainsKey(v.RegistryFieldDefId))
                    .ToDictionary(v => codeById[v.RegistryFieldDefId], v => v, StringComparer.OrdinalIgnoreCase);
                result[group.Key] = new AirRow(slice.OfVersion(entries[group.Key]), values, VersionOf(slice, group.Key));
            }

            foreach (var id in chunk.Where(c => !result.ContainsKey(c) && entries.ContainsKey(c)))
            {
                result[id] = new AirRow(slice.OfVersion(entries[id]), new Dictionary<string, RegistryRowValue>(), VersionOf(slice, id));
            }
        }

        return result;
    }

    private static RegistryRowStamp? VersionOf(RegistryRowsSlice slice, long id)
        => slice.Versions.TryGetValue(id, out var v) ? v : null;

    /// <summary>
    /// NAE tree nodes of the given codes inside a region and area: normalised code → entry id (the first live one). ✎ AIR-ON-AIR:
    /// <c>null</c> region or area = any (scope value not in the NAE tree, or an area matched by region only).
    /// </summary>
    public async Task<Dictionary<string, long>> NaeByCodeAsync(
        AirTables tables, IReadOnlyCollection<string> codes, string? region, string? area, CancellationToken ct)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (codes.Count == 0)
        {
            return result;
        }

        var wanted = codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var codeField = AirTables.FieldOfRole(tables.Nae, Registries.RegistryFieldRoles.NaeCode);
        var codeValues = (await FieldValuesAsync(codeField, ct).ConfigureAwait(false))
            .Where(v => v.Text is not null && wanted.Contains(NaeCodeNormalizer.Normalize(v.Text) ?? v.Text))
            .ToList();
        var live = await LiveAsync(tables.Nae, codeValues.Select(v => v.RegistryEntryId).ToList(), ct).ConfigureAwait(false);

        var scoped = await ReadAsync(tables.Nae, live, ct).ConfigureAwait(false);
        foreach (var row in scoped.Values.OrderBy(r => r.Entry.Id))
        {
            var rowRegion = AirLimitsSchema.NormalizeScope(row.Text(NaeTreeSchema.RegionField), "");
            var rowArea = AirLimitsSchema.NormalizeScope(row.Text(NaeTreeSchema.AreaField), AirLimitsSchema.NoArea);
            if ((region is not null && rowRegion != region) || (area is not null && rowArea != area))
            {
                continue;
            }

            var code = NaeCodeNormalizer.Normalize(row.Text(AirLimitsSchema.KeyOf(tables.Nae.Fields.First(f => f.Id == codeField))));
            if (code is not null)
            {
                result.TryAdd(code, row.Entry.Id);
            }
        }

        return result;
    }

    /// <summary>Substances of the registry: normalised code → entry id (the first live one).</summary>
    public async Task<Dictionary<string, long>> SubstancesByCodeAsync(
        AirTables tables, IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (tables.SubstanceRegistry is not { } registry || codes.Count == 0)
        {
            return result;
        }

        var field = AirTables.FieldOfRole(registry, Registries.RegistryFieldRoles.SubstanceCode);
        var wanted = codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var values = (await FieldValuesAsync(field, ct).ConfigureAwait(false))
            .Select(v => (v.RegistryEntryId, Code: NaeCodeNormalizer.Normalize(v.Text ?? v.Numeric?.ToString(System.Globalization.CultureInfo.InvariantCulture))))
            .Where(v => v.Code is not null && wanted.Contains(v.Code))
            .ToList();
        var live = await LiveAsync(registry, values.Select(v => v.RegistryEntryId).ToList(), ct).ConfigureAwait(false);

        foreach (var (id, code) in values.OrderBy(v => v.RegistryEntryId).Where(v => live.Contains(v.RegistryEntryId)))
        {
            result.TryAdd(code!, id);
        }

        return result;
    }

    /// <summary>Normalised code of a substance entry.</summary>
    public async Task<Dictionary<long, string>> SubstanceCodesAsync(
        AirTables tables, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var result = new Dictionary<long, string>();
        if (tables.SubstanceRegistry is not { } registry || ids.Count == 0)
        {
            return result;
        }

        var field = AirTables.FieldOfRole(registry, Registries.RegistryFieldRoles.SubstanceCode);
        var idSet = ids as ISet<long> ?? ids.ToHashSet();
        foreach (var v in await FieldValuesAsync(field, ct).ConfigureAwait(false))
        {
            if (idSet.Contains(v.RegistryEntryId)
                && NaeCodeNormalizer.Normalize(v.Text ?? v.Numeric?.ToString(System.Globalization.CultureInfo.InvariantCulture)) is { } code)
            {
                result[v.RegistryEntryId] = code;
            }
        }

        return result;
    }

    /// <summary>Normalised NAE code of tree nodes.</summary>
    public async Task<Dictionary<long, string>> NaeCodesAsync(AirTables tables, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var result = new Dictionary<long, string>();
        if (ids.Count == 0)
        {
            return result;
        }

        var field = AirTables.FieldOfRole(tables.Nae, Registries.RegistryFieldRoles.NaeCode);
        var idSet = ids as ISet<long> ?? ids.ToHashSet();
        foreach (var v in await FieldValuesAsync(field, ct).ConfigureAwait(false))
        {
            if (idSet.Contains(v.RegistryEntryId) && NaeCodeNormalizer.Normalize(v.Text) is { } code)
            {
                result[v.RegistryEntryId] = code;
            }
        }

        return result;
    }
}

/// <summary>Message keys of the air-limits import (catalog rows in <c>09-seed.sql</c>, section NAE:n3-air).</summary>
public static class AirLimitsKeys
{
    /// <summary>The type is not provisioned.</summary>
    public const string NotProvisioned = "err.ECR-IMP-0422.airNotProvisioned";

    /// <summary>
    /// ✎ D-569 (P-1123-1, «Цех»): a field of the specification that is stored into a column ADDED to the table reads no file column
    /// (not found, taken by another field, its header not in the file) — an error: the apply would leave the column empty.
    /// </summary>
    public const string AddedColumnUnread = "err.ECR-IMP-0422.airAddedColumnUnread";

    /// <summary>The region is missing.</summary>
    public const string ScopeInvalid = "err.ECR-IMP-0422.airScopeInvalid";

    /// <summary>The permit is not an air-limits permit.</summary>
    public const string NotAirPermit = "err.ECR-IMP-0422.airNotAirPermit";

    /// <summary>The node chosen for a new NAE cannot hold it.</summary>
    public const string CreateUnderInvalid = "err.ECR-IMP-0422.airCreateUnderInvalid";

    /// <summary>The registry writer refused a row.</summary>
    public const string WriteRejected = "err.ECR-IMP-0422.airWriteRejected";

    /// <summary>The profile code is unknown.</summary>
    public const string ProfileUnknown = "err.ECR-IMP-0422.airProfileUnknown";

    /// <summary>The profile changed since it was read.</summary>
    public const string ProfileChanged = "err.ECR-REG-0409.profileChanged";

    /// <summary>A new profile (no token) under a code that is taken.</summary>
    public const string ProfileCodeTaken = "err.ECR-REG-0409.profileCodeTaken";

    /// <summary>The built-in profile is not overwritten from the wizard.</summary>
    public const string ProfileBuiltIn = "err.ECR-REG-0409.profileBuiltIn";

    /// <summary>The upload is missing.</summary>
    public const string RequestInvalid = "err.ECR-IMP-0422.airRequestInvalid";
}
