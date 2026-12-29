using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Units;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>
/// Changed default values for a person, in the language of the reader. Those of a row are "column: was → becomes" of each changed column: the plan
/// has them as they are stored, one JSON text of codes. That of a column keeps its two values: an entry of a registry by its name, a unit by its symbol.
/// A default whose column isn't found here is not told at all: the stored text may be the code of an entry the reader may not see.
/// </summary>
public static class VersionMigrationDefaultTexts
{
    /// <summary>Property of the item of a row. Its <c>NewValue</c> is the whole text, <c>OldValue</c> is empty.</summary>
    public const string RowDefaultsField = "RowDefaults";

    /// <summary>Not more columns than this in one text; the rest is a number.</summary>
    public const int MaxColumns = 5;

    /// <summary>A longer name or value is cut.</summary>
    public const int MaxLength = 60;

    private const string Nothing = "—";

    private sealed record Change(ColumnDef? From, ColumnDef? To, string Code, string? Before, string? After);

    /// <summary>The same items; those with changed defaults say them for a person. One query for each registry the values come from.</summary>
    /// <param name="items">Items of the report.</param>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="plan">Pairs of tables, columns and rows.</param>
    /// <param name="units">Units; <c>null</c> - a unit stays as it is.</param>
    /// <param name="registries">Registries.</param>
    /// <param name="groups">Members of the groups, asked for afresh: another node may have changed them; <c>null</c> - there are no groups.</param>
    /// <param name="isHidden">
    /// Whether the reader may not see the registry with this id: its entries are not named and not read. One hidden member hides those of its group.
    /// </param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyList<VersionMigrationItem>> ResolveAsync(
        IReadOnlyList<VersionMigrationItem> items, TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan,
        IUnitCatalog? units, IRegistryStore registries, Permits.Groups.IPermitGroupResolver? groups, Func<int, bool> isHidden, string language,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(registries);
        ArgumentNullException.ThrowIfNull(isHidden);

        var paths = items.Where(i => i.Field == nameof(ColumnDef.DefaultValue)).Select(i => i.Path).ToHashSet(StringComparer.Ordinal);
        if (paths.Count == 0)
        {
            return items;
        }

        var rows = RowsOf(paths, from, to, plan);
        var columns = ColumnsOf(paths, from, to, plan);
        List<(ColumnDef? Column, string? Text)> shown =
        [
            .. rows.Values.SelectMany(r => r.Take(MaxColumns)).SelectMany(c => new[] { (c.From, c.Before), (c.To, c.After) }),
            .. items.Where(i => i.Field == nameof(ColumnDef.DefaultValue) && columns.ContainsKey(i.Path))
                .SelectMany(i => new[] { (columns[i.Path].From, i.OldValue), (columns[i.Path].To, i.NewValue) }),
        ];
        if (groups is not null
            && shown.Exists(v => v.Column is { DataType: CellDataType.Lookup, LookupRegistryDefId: not null } && !string.IsNullOrWhiteSpace(v.Text)))
        {
            await groups.EnsureFreshAsync(ct).ConfigureAwait(false);
        }

        var entries = await EntryNamesAsync(shown, registries, IsHidden, language, ct).ConfigureAwait(false);
        var unitsById = units is not null && shown.Exists(v => v.Column?.DataType == CellDataType.Unit && !string.IsNullOrWhiteSpace(v.Text))
            ? (await units.GetAsync(ct).ConfigureAwait(false)).Units.Values.ToDictionary(u => u.Id)
            : null;

        return [.. items.Select(Said)];

        bool IsHidden(int registry) => isHidden(registry) || groups?.MemberRegistryIds(registry).Any(isHidden) == true;

        VersionMigrationItem Said(VersionMigrationItem item)
        {
            if (item.Field != nameof(ColumnDef.DefaultValue))
            {
                return item;
            }

            if (rows.TryGetValue(item.Path, out var row) && row.Count > 0)
            {
                return item with { Field = RowDefaultsField, OldValue = null, NewValue = Text(row) };
            }

            return columns.TryGetValue(item.Path, out var pair)
                ? item with
                {
                    OldValue = string.IsNullOrWhiteSpace(item.OldValue) ? item.OldValue : Value(pair.From, item.OldValue),
                    NewValue = string.IsNullOrWhiteSpace(item.NewValue) ? item.NewValue : Value(pair.To, item.NewValue),
                }
                : item with { Field = null, OldValue = null, NewValue = null };
        }

        string Text(List<Change> row)
        {
            var text = string.Join("; ", row.Take(MaxColumns).Select(c =>
                $"{Short(ColumnName(c, language))}: {Value(c.From, c.Before)} → {Value(c.To, c.After)}"));
            return row.Count > MaxColumns ? string.Create(CultureInfo.InvariantCulture, $"{text}; … (+{row.Count - MaxColumns})") : text;
        }

        string Value(ColumnDef? column, string? value)
        {
            if (column is null || string.IsNullOrWhiteSpace(value))
            {
                return Nothing;
            }

            var text = value.Trim();
            var name = column switch
            {
                { DataType: CellDataType.Lookup, LookupRegistryDefId: { } registry } =>
                    IsHidden(registry) ? VersionMigrationItemNames.NoAccess : entries.GetValueOrDefault((registry, text)),

                // A column of units keeps the id of the unit, as its cells do; a row can't have a default there (ValidateCellDefaultsAsync).
                { DataType: CellDataType.Unit } => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    && unitsById?.GetValueOrDefault(id) is { } unit ? UnitSymbolText.Of(unit).Get(language) : null,
                _ => null,
            };
            return Short(string.IsNullOrWhiteSpace(name) ? text : name);
        }
    }

    /// <summary>
    /// The column of the old and of the new version for each path of a column: a paired one has both, an added one only the new. The path of an added
    /// table stands for the column whose default the planner shows (<see cref="VersionMigrationPlanner.ShownDefault"/>).
    /// </summary>
    private static Dictionary<string, (ColumnDef? From, ColumnDef? To)> ColumnsOf(
        HashSet<string> paths, TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan)
    {
        var targetTables = to.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id);
        var targetOf = plan.Columns.DistinctBy(c => c.SourceColumnDefId).ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId);
        var result = new Dictionary<string, (ColumnDef? From, ColumnDef? To)>(StringComparer.Ordinal);
        foreach (var sheet in from.Sheets.Where(s => !s.IsDeleted))
        {
            foreach (var table in sheet.Tables.Where(t => !t.IsDeleted))
            {
                if (!plan.Tables.TryGetValue(table.Id, out var targetId) || !targetTables.TryGetValue(targetId, out var target))
                {
                    continue;
                }

                // The path has the code of the old version, that of an added column the code of the new one.
                foreach (var column in table.Columns.Where(c => !c.IsDeleted && targetOf.ContainsKey(c.Id)))
                {
                    Add(column.Code, column, target.Columns.FirstOrDefault(c => c.Id == targetOf[column.Id]));
                }

                foreach (var added in target.Columns.Where(c => !c.IsDeleted))
                {
                    Add(added.Code, null, added);
                }

                void Add(string code, ColumnDef? source, ColumnDef? next)
                {
                    var path = $"{sheet.Code}.{table.Code}.{code}";
                    if (paths.Contains(path))
                    {
                        result.TryAdd(path, (source, next));
                    }
                }
            }
        }

        var paired = plan.Tables.Values.ToHashSet();
        foreach (var sheet in to.Sheets.Where(s => !s.IsDeleted))
        {
            foreach (var table in sheet.Tables.Where(t => !t.IsDeleted && !paired.Contains(t.Id) && paths.Contains($"{sheet.Code}.{t.Code}")))
            {
                if (VersionMigrationPlanner.ShownDefault(table) is { } shown)
                {
                    result.TryAdd($"{sheet.Code}.{table.Code}", (null, shown.Column));
                }
            }
        }

        return result;
    }

    /// <summary>The changes of each row whose path, "sheet.table#row", is asked for.</summary>
    private static Dictionary<string, List<Change>> RowsOf(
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
    /// takes that one away, so what the cell shows is compared. A column with a new code is one line, not two. A value left under the code of a
    /// deleted column is shown in no cell: it counts as none.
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
            var own = source is null ? null : row.CellDefaults.GetValueOrDefault(source.Code);
            var ownNext = target is null ? null : next.CellDefaults.GetValueOrDefault(target.Code);
            var renamed = source is not null && target is not null && !string.Equals(source.Code, target.Code, StringComparison.Ordinal);
            if (seen.Add(target?.Code ?? code) && (renamed || !string.Equals(own, ownNext, StringComparison.Ordinal)))
            {
                changes.Add(new Change(source, target, code, own ?? source?.DefaultValue, ownNext ?? target?.DefaultValue));
            }
        }

        static bool Same(string? left, string? right)
            => string.Equals((left ?? string.Empty).Trim(), (right ?? string.Empty).Trim(), StringComparison.Ordinal);
    }

    private static async Task<Dictionary<(int Registry, string Code), string?>> EntryNamesAsync(
        List<(ColumnDef? Column, string? Text)> shown, IRegistryStore registries, Func<int, bool> isHidden, string language, CancellationToken ct)
    {
        var wanted = shown
            .Where(v => v.Column is { DataType: CellDataType.Lookup, LookupRegistryDefId: { } id } && !isHidden(id) && !string.IsNullOrWhiteSpace(v.Text))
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
