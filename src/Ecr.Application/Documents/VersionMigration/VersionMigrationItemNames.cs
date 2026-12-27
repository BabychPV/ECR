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
    /// <summary>
    /// Stands for the name of a registry, or of an entry of one, that the reader may not see. A word of the code, as <c>optional</c> or <c>none</c>:
    /// the client says it in the language of the reader. The id and the code are not told either.
    /// </summary>
    public const string NoAccess = "{noAccess}";

    /// <summary>The same items with names. Reads the units and the registries once each, and only when an item needs them.</summary>
    /// <param name="items">Items of the report.</param>
    /// <param name="units">Units; <c>null</c> - they stay as they are.</param>
    /// <param name="registries">Registries.</param>
    /// <param name="isHidden">Whether the reader may not see the registry with this id.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyList<VersionMigrationItem>> ResolveAsync(
        IReadOnlyList<VersionMigrationItem> items, IUnitCatalog? units, IRegistryStore registries, Func<int, bool> isHidden, string language,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(registries);
        ArgumentNullException.ThrowIfNull(isHidden);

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

                if (isHidden(id))
                {
                    named[(nameof(ColumnDef.LookupRegistryDefId), value)] = NoAccess;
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

    /// <summary>
    /// The report of the maps of header fields for one reader: without the ids of the entries of a registry he may not see. The entries of a group of
    /// registries belong to its members, so one hidden member leaves out them all. The numbers stay, and the report says that the list is not whole.
    /// </summary>
    /// <param name="report">Report by header field.</param>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="groups">Members of the groups, asked for afresh: another node may have changed them; <c>null</c> - there are no groups.</param>
    /// <param name="isHidden">Whether the reader may not see the registry with this id.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyList<LookupRemapReportItem>> LookupReportForAsync(
        IReadOnlyList<LookupRemapReportItem> report, TemplateVersionSnapshot from, TemplateVersionSnapshot to,
        Permits.Groups.IPermitGroupResolver? groups, Func<int, bool> isHidden, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(isHidden);

        if (groups is not null && report.Any(i => i.UnmappedEntryIds.Count > 0 || i.TargetNotUsable.Count > 0))
        {
            await groups.EnsureFreshAsync(ct).ConfigureAwait(false);
        }

        return [.. report.Select(Seen)];

        LookupRemapReportItem Seen(LookupRemapReportItem item)
        {
            if (item.UnmappedEntryIds.Count > 0 && IsHiddenIn(from, item.Target.Code))
            {
                item = item with { UnmappedEntryIds = [], UnmappedTruncated = true };
            }

            return item.TargetNotUsable.Count > 0 && IsHiddenIn(to, item.Target.Code)
                ? item with { TargetNotUsable = [], TargetNotUsablePart = new(0, item.TargetNotUsablePart?.Total ?? item.TargetNotUsable.Count) }
                : item;
        }

        // A field that isn't found has no registry to ask about: its entries are not told.
        bool IsHiddenIn(TemplateVersionSnapshot version, string code)
            => version.HeaderFields.FirstOrDefault(f => !f.IsDeleted && string.Equals(f.Code, code, StringComparison.Ordinal))
                ?.LookupRegistryDefId is not { } registry
               || isHidden(registry) || groups?.MemberRegistryIds(registry).Any(isHidden) == true;
    }

    private static List<string> ValuesOf(IReadOnlyList<VersionMigrationItem> items, string field)
        => [.. items.Where(i => i.Field == field).SelectMany(i => new[] { i.OldValue, i.NewValue }).OfType<string>().Distinct(StringComparer.Ordinal)];

    private static int? IdOf(string value)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
}
