// src/Ecr.Application/Permits/AirLimits/AirLimitsReferenceReader.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Nae;

namespace Ecr.Application.Permits.AirLimits;

/// <summary>
/// "Where used" of a registry entry (NAE plan N2/N3): the permits whose source rows point at an NAE node, or whose substance rows
/// point at a substance entry, with permit number, type, validity and the number of substance rows.
/// </summary>
public sealed class AirLimitsReferenceReader(AirLimitsSettingsAccessor accessor) : IRegistryEntryReferenceReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryEntryReferenceDto>> ListAsync(int registryDefId, long entryId, CancellationToken ct)
    {
        var data = accessor.Data;
        var result = new List<RegistryEntryReferenceDto>();
        foreach (var type in await data.TypesAsync(ct).ConfigureAwait(false))
        {
            _ = await data.SelectAsync(type.Code, ct).ConfigureAwait(false);
            try
            {
                result.AddRange(await ListAsync(data, await data.TablesAsync(ct).ConfigureAwait(false), registryDefId, entryId, ct).ConfigureAwait(false));
            }
            catch (BusinessRuleException ex) when (ex.Details?.GetValueOrDefault("messageKey") as string == AirLimitsKeys.NotProvisioned)
            {
                // No NAE tree: nothing can point at the entry. A missing role is not hidden: "no references" would then be a guess.
            }
        }

        _ = await data.SelectAsync(null, ct).ConfigureAwait(false);
        return [.. result.OrderBy(r => r.PermitNumber, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.PermitId)];
    }

    private static async Task<IReadOnlyList<RegistryEntryReferenceDto>> ListAsync(
        AirLimitsData data, AirTables tables, int registryDefId, long entryId, CancellationToken ct)
    {
        Dictionary<long, AirRow> sources;
        Dictionary<long, AirRow>? substanceRows = null;

        if (registryDefId == tables.Nae.Id)
        {
            var ids = await data.EntriesPointingAtAsync(tables.Sources, AirLimitsSchema.Nae, [entryId], ct).ConfigureAwait(false);
            sources = await data.ReadAsync(tables.Sources, ids, ct).ConfigureAwait(false);
        }
        else if (tables.SubstanceRegistry is { } registry && registryDefId == registry.Id)
        {
            var childIds = await data.EntriesPointingAtAsync(tables.Substances, AirLimitsSchema.Substance, [entryId], ct).ConfigureAwait(false);
            substanceRows = await data.ReadAsync(tables.Substances, childIds, ct).ConfigureAwait(false);
            var sourceIds = substanceRows.Values.Select(r => r.Ref(AirLimitsSchema.Source)).OfType<long>().Distinct().ToList();
            sources = await data.ReadAsync(tables.Sources, await data.LiveAsync(tables.Sources, sourceIds, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        else
        {
            return [];
        }

        var permitField = PermitHeaderFields.PermitFieldCode;
        var permitIds = sources.Values.Select(s => s.Ref(permitField)).OfType<long>().Distinct().ToList();
        var permits = await data.ReadAsync(tables.Header, await data.LiveAsync(tables.Header, permitIds, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

        // Substance rows per source (for an NAE node: all rows of the source; for a substance: the rows that name it).
        Dictionary<long, int> counts;
        if (substanceRows is not null)
        {
            counts = substanceRows.Values
                .Select(r => r.Ref(AirLimitsSchema.Source)).OfType<long>()
                .GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
        }
        else
        {
            var childIds = await data.EntriesPointingAtAsync(tables.Substances, AirLimitsSchema.Source, [.. sources.Keys], ct).ConfigureAwait(false);
            var children = await data.ReadAsync(tables.Substances, childIds, ct).ConfigureAwait(false);
            counts = children.Values.Select(r => r.Ref(AirLimitsSchema.Source)).OfType<long>()
                .GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
        }

        return
        [
            .. sources.Values
                .Where(s => s.Ref(permitField) is { } p && permits.ContainsKey(p))
                .GroupBy(s => s.Ref(permitField)!.Value)
                .Select(g =>
                {
                    var permit = permits[g.Key];
                    return new RegistryEntryReferenceDto(
                        "permit",
                        g.Key,
                        tables.PermitNumber(permit) ?? permit.Entry.Code,
                        tables.TypeCode,
                        permit.Entry.ValidFrom,
                        permit.Entry.ValidTo,
                        g.Sum(s => counts.GetValueOrDefault(s.Entry.Id)));
                })
                .OrderBy(r => r.PermitNumber, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.PermitId),
        ];
    }
}
