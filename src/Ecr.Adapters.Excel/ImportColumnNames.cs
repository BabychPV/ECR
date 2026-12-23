using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Adapters.Excel;

/// <summary>
/// fx-small-findings AC-2: the name of a column as the person sees it over the column in the table: its header with the header groups
/// above it. The import preview showed the code, which no template author has written for people.
/// </summary>
internal static class ImportColumnNames
{
    private const string Separator = " · ";

    /// <summary>Names of the columns of a table by code.</summary>
    /// <param name="table">Table.</param>
    /// <param name="canReadColumn">Whether the person sees the column: the name of a hidden one is not given.</param>
    /// <returns>Name; <c>null</c> - no such column, or it is hidden.</returns>
    public static Func<string, LocalizedText?> Of(TableDef table, Func<int, bool> canReadColumn)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(canReadColumn);

        var groups = table.HeaderGroups.ToDictionary(g => g.Id);
        var names = table.Columns
            .Where(c => !c.IsDeleted && canReadColumn(c.Id))
            .GroupBy(c => c.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => NameOf(g.First(), groups), StringComparer.Ordinal);

        return code => names.GetValueOrDefault(code);
    }

    private static LocalizedText NameOf(ColumnDef column, Dictionary<int, ColumnHeaderGroupDef> groups)
    {
        var parts = new List<LocalizedText> { column.HeaderL10n };
        var id = column.HeaderGroupId;
        while (id is { } current && groups.TryGetValue(current, out var group) && parts.Count <= ColumnHeaderGroupDef.MaxDepth)
        {
            parts.Insert(0, group.HeaderL10n);
            id = group.ParentGroupId;
        }

        return parts.Count == 1
            ? column.HeaderL10n
            : new LocalizedText(parts
                .SelectMany(p => p.Values.Keys)
                .Distinct(StringComparer.Ordinal)
                .ToDictionary(
                    language => language,
                    language => string.Join(Separator, parts.Select(p => p.Get(language)).Where(text => !string.IsNullOrWhiteSpace(text))),
                    StringComparer.Ordinal));
    }
}
