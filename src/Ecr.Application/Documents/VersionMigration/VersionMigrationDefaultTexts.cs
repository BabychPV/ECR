using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Units;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>
/// Changed default values of a row, for a person: "column: was → becomes" of each changed column, in the language of the reader. The plan has
/// them as they are stored, one JSON text of codes for the row.
/// </summary>
public static class VersionMigrationDefaultTexts
{
    /// <summary>Property of such an item. Its <c>NewValue</c> is the whole text, <c>OldValue</c> is empty.</summary>
    public const string RowDefaultsField = "RowDefaults";

    /// <summary>Not more columns than this in one text; the rest is a number.</summary>
    public const int MaxColumns = 5;

    /// <summary>A longer name or value is cut.</summary>
    public const int MaxLength = 60;

    private const string Nothing = "—";

    private sealed record Change(ColumnDef? From, ColumnDef? To, string Code, string? Before, string? After);

    /// <summary>The same items; those of a row with changed defaults have the text. One query for each registry the values come from.</summary>
    /// <param name="items">Items of the report.</param>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="plan">Pairs of tables, columns and rows.</param>
    /// <param name="units">Units; <c>null</c> - a unit stays as it is.</param>
    /// <param name="registries">Registries.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyList<VersionMigrationItem>> ResolveAsync(
        IReadOnlyList<VersionMigrationItem> items, TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan,
        IUnitCatalog? units, IRegistryStore registries, string language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(registries);

        // The path of a row is "sheet.table#row"; a column has no "#".
        var paths = items.Where(IsOfRow).Select(i => i.Path).ToHashSet(StringComparer.Ordinal);
        if (paths.Count == 0)
        {
            return items;
        }

        var changes = ChangesOf(paths, from, to, plan);
        var shown = changes.Values.SelectMany(c => c.Take(MaxColumns)).ToList();
        var entries = await EntryNamesAsync(shown, registries, language, ct).ConfigureAwait(false);
        var unitsByCode = units is not null && shown.Exists(c => (c.To ?? c.From)?.DataType == CellDataType.Unit)
            ? (await units.GetAsync(ct).ConfigureAwait(false)).Units
            : null;

        return
        [
            .. items.Select(i => IsOfRow(i) && changes.TryGetValue(i.Path, out var row) && row.Count > 0
                ? i with { Field = RowDefaultsField, OldValue = null, NewValue = Text(row) }
                : i),
        ];

        string Text(List<Change> row)
        {
            var text = string.Join("; ", row.Take(MaxColumns).Select(c =>
                $"{Short(ColumnName(c, language))}: {Value(c.From, c.Before)} → {Value(c.To, c.After)}"));
            return row.Count > MaxColumns ? string.Create(CultureInfo.InvariantCulture, $"{text}; … (+{row.Count - MaxColumns})") : text;
        }

        string Value(ColumnDef? column, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return Nothing;
            }

            var text = value.Trim();
            var name = column switch
            {
                { DataType: CellDataType.Lookup, LookupRegistryDefId: { } registry } => entries.GetValueOrDefault((registry, text)),
                { DataType: CellDataType.Unit } => unitsByCode?.GetValueOrDefault(text) is { } unit ? UnitSymbolText.Of(unit).Get(language) : null,
                _ => null,
            };
            return Short(string.IsNullOrWhiteSpace(name) ? text : name);
        }
    }

    private static bool IsOfRow(VersionMigrationItem item)
        => item.Field == nameof(ColumnDef.DefaultValue) && item.Path.Contains('#', StringComparison.Ordinal);

    private static Dictionary<string, List<Change>> ChangesOf(
        HashSet<string> paths, TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan)
    {
        var targetTables = to.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id);
        var targetColumnOf = plan.Columns.DistinctBy(c => c.SourceColumnDefId).ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId);
        var result = new Dictionary<string, List<Change>>(StringComparer.Ordinal);
        foreach (var sheet in from.Sheets.Where(s => !s.IsDeleted))
        {
            foreach (var table in sheet.Tables.Where(t => !t.IsDeleted))
            {
                if (!plan.Tables.TryGetValue(table.Id, out var targetId) || !targetTables.TryGetValue(targetId, out var target))
                {
                    continue;
                }

                foreach (var row in table.Rows.Where(r => !r.IsDeleted && paths.Contains($"{sheet.Code}.{table.Code}#{r.RowKeyValue}")))
                {
                    if (plan.Rows.TryGetValue(row.Id, out var targetRowId) && target.Rows.FirstOrDefault(r => r.Id == targetRowId) is { } next)
                    {
                        result[$"{sheet.Code}.{table.Code}#{row.RowKeyValue}"] = ChangesOf(table, target, row, next, targetColumnOf);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The columns whose default in this row was changed. Without a value of its own a row has the default of its column, and an empty value
    /// takes that one away, so what the cell shows is compared. A column with a new code is one line, not two.
    /// </summary>
    private static List<Change> ChangesOf(TableDef from, TableDef to, RowDef row, RowDef next, Dictionary<int, int> targetColumnOf)
    {
        var before = from.Columns.Where(c => !c.IsDeleted).ToDictionary(c => c.Code, StringComparer.Ordinal);
        var after = to.Columns.Where(c => !c.IsDeleted).ToDictionary(c => c.Code, StringComparer.Ordinal);
        var afterById = after.Values.ToDictionary(c => c.Id);
        var sourceOf = before.Values
            .Where(c => targetColumnOf.TryGetValue(c.Id, out var id) && afterById.ContainsKey(id))
            .DistinctBy(c => targetColumnOf[c.Id])
            .ToDictionary(c => targetColumnOf[c.Id]);

        var changes = new List<Change>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var code in row.CellDefaults.Keys)
        {
            var source = before.GetValueOrDefault(code);
            var target = source is null
                ? after.GetValueOrDefault(code)
                : targetColumnOf.TryGetValue(source.Id, out var id) ? afterById.GetValueOrDefault(id) : null;
            Add(source, target, code);
        }

        foreach (var code in next.CellDefaults.Keys)
        {
            var target = after.GetValueOrDefault(code);
            Add(target is null ? null : sourceOf.GetValueOrDefault(target.Id), target, code);
        }

        // A value that only repeats the default of the column changes nothing a person sees; with nothing else to say it is still named.
        var visible = changes.FindAll(c => !Same(c.Before, c.After));
        return [.. (visible.Count > 0 ? visible : changes).OrderBy(c => (c.To ?? c.From)?.Ordinal ?? int.MaxValue).ThenBy(c => c.Code, StringComparer.Ordinal)];

        void Add(ColumnDef? source, ColumnDef? target, string code)
        {
            var own = row.CellDefaults.GetValueOrDefault(source?.Code ?? code);
            var ownNext = next.CellDefaults.GetValueOrDefault(target?.Code ?? code);
            if (seen.Add(target?.Code ?? code) && !string.Equals(own, ownNext, StringComparison.Ordinal))
            {
                changes.Add(new Change(source, target, code, own ?? source?.DefaultValue, ownNext ?? target?.DefaultValue));
            }
        }

        static bool Same(string? left, string? right)
            => string.Equals((left ?? string.Empty).Trim(), (right ?? string.Empty).Trim(), StringComparison.Ordinal);
    }

    private static async Task<Dictionary<(int Registry, string Code), string?>> EntryNamesAsync(
        List<Change> changes, IRegistryStore registries, string language, CancellationToken ct)
    {
        var wanted = changes.SelectMany(c => new[] { (Column: c.From, Text: c.Before), (Column: c.To, Text: c.After) })
            .Where(v => v.Column is { DataType: CellDataType.Lookup, LookupRegistryDefId: not null } && !string.IsNullOrWhiteSpace(v.Text))
            .Select(v => (Registry: v.Column!.LookupRegistryDefId!.Value, Code: v.Text!.Trim()))
            .Distinct()
            .GroupBy(v => v.Registry, v => v.Code);
        var names = new Dictionary<(int Registry, string Code), string?>();
        foreach (var registry in wanted)
        {
            foreach (var entry in await registries.FindEntriesByCodesAsync(registry.Key, [.. registry], ct).ConfigureAwait(false))
            {
                names[(registry.Key, entry.Code)] = entry.DisplayL10n.Get(language);
            }
        }

        return names;
    }

    private static string ColumnName(Change change, string language)
        => (change.To ?? change.From)?.HeaderL10n.Get(language) is { } name && !string.IsNullOrWhiteSpace(name) ? name : change.Code;

    /// <summary>One line, not longer than <see cref="MaxLength"/>.</summary>
    private static string Short(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= MaxLength ? line : $"{line[..(MaxLength - 1)].TrimEnd()}…";
    }
}
