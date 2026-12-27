using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Units;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>
/// The items of the preview for a person: a unit by its symbol and a registry by its name, in the language of the reader. The plan itself
/// keeps the ids and codes: it is compared and written to the audit.
/// </summary>
public static class VersionMigrationItemNames
{
    /// <summary>The same items with names. Reads the units and the registries once each, and only when an item needs them.</summary>
    /// <param name="items">Items of the report.</param>
    /// <param name="units">Units; <c>null</c> - they stay as they are.</param>
    /// <param name="registries">Registries.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyList<VersionMigrationItem>> ResolveAsync(
        IReadOnlyList<VersionMigrationItem> items, IUnitCatalog? units, IRegistryStore registries, string language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(registries);

        var named = new Dictionary<(string Field, string Value), string>();
        if (units is not null && ValuesOf(items, nameof(ColumnDef.UnitId)) is { Count: > 0 } unitValues)
        {
            var catalog = (await units.GetAsync(ct).ConfigureAwait(false)).Units;
            var byId = catalog.Values.ToDictionary(u => u.Id);
            foreach (var value in unitValues)
            {
                // A declared relabel carries the code. A code never starts with a digit, so the two can't be mixed up.
                var unit = IdOf(value) is { } id ? byId.GetValueOrDefault(id) : catalog.GetValueOrDefault(value);
                if (unit is not null)
                {
                    named[(nameof(ColumnDef.UnitId), value)] = UnitSymbolText.Of(unit).Get(language) ?? unit.Code;
                }
            }
        }

        if (ValuesOf(items, nameof(ColumnDef.LookupRegistryDefId)) is { Count: > 0 } registryValues)
        {
            var active = (await registries.ListDefinitionsAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Id);
            foreach (var value in registryValues)
            {
                if (IdOf(value) is not { } id)
                {
                    continue;
                }

                // The list has only the registries in use; an old version may name one that was switched off since.
                var registry = active.GetValueOrDefault(id) ?? await registries.FindDefinitionByIdAsync(id, ct).ConfigureAwait(false);
                if (registry is not null)
                {
                    named[(nameof(ColumnDef.LookupRegistryDefId), value)] =
                        registry.NameL10n.Get(language) is { Length: > 0 } name ? name : registry.Code;
                }
            }
        }

        return named.Count == 0
            ? items
            : [.. items.Select(i => i.Field is null ? i : i with { OldValue = Name(i.Field, i.OldValue), NewValue = Name(i.Field, i.NewValue) })];

        string? Name(string field, string? value) => value is null ? null : named.GetValueOrDefault((field, value), value);
    }

    private static List<string> ValuesOf(IReadOnlyList<VersionMigrationItem> items, string field)
        => [.. items.Where(i => i.Field == field).SelectMany(i => new[] { i.OldValue, i.NewValue }).OfType<string>().Distinct(StringComparer.Ordinal)];

    private static int? IdOf(string value)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
}
