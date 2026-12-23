using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>months-by-data: two columns claim the same month of the same name, so nobody can say where the value belongs.</summary>
/// <param name="First">Path of the first column (<c>SHEET.TABLE.COLUMN</c>).</param>
/// <param name="Second">Path of the second column.</param>
/// <param name="Name">The name both claim.</param>
/// <param name="Month">Month 1..12.</param>
public sealed record VersionMigrationMonthLinkConflict(string First, string Second, string Name, int Month);

public sealed partial record VersionMigrationPlan
{
    /// <summary>months-by-data: pairs of columns that claim the same month of the same name (refusal <c>monthLinkConflict</c>).</summary>
    public IReadOnlyList<VersionMigrationMonthLinkConflict> MonthLinkConflicts { get; init; } = [];
}

/// <summary>Planner, part months-by-data: which new month column holds the same data as the old one.</summary>
/// <remarks>
/// ⛔ Not the rule of the calculation (<see cref="Domain.Services.MonthColumnNames"/>). There a link says under which name a methodology
/// reads a column, and a linked column is never taken by its code. Here the code is the identity of the data: a new column linked to the
/// old name and month wins, and without one the column with the matching code is taken, whatever it is linked to (the plan notes it).
/// </remarks>
public static partial class VersionMigrationPlanner
{
    /// <summary>Kind of a report item: month columns taken by their code, while the new version links them to another name.</summary>
    public const string TakenByCodeKind = "TakenByCode";

    /// <summary>Kind of a report item: two columns claim the same month of the same name.</summary>
    public const string MonthLinkConflictKind = "MonthLinkConflict";

    private const string MonthLinkField = "MonthLink";

    /// <summary>Month links of both versions and what the comparison of the tables found out about them.</summary>
    private sealed class MonthLinkOutcome(TemplateVersionSnapshot source, TemplateVersionSnapshot target)
    {
        public TemplateVersionSnapshot Source { get; } = source;

        public TemplateVersionSnapshot Target { get; } = target;

        public List<VersionMigrationMonthLinkConflict> Conflicts { get; } = [];
    }

    private sealed record LinkedMonth(string Name, int Month, ColumnDef Column);

    private static List<LinkedMonth> LinksOf(TemplateVersionSnapshot version, TableDef table)
    {
        if (version.MonthInputAliases.Count == 0)
        {
            return [];
        }

        var columns = Live(table.Columns).ToDictionary(c => c.Id);
        return
        [
            .. Enumerable.Range(1, 12).SelectMany(month => version.MonthInputAliasesFor(table.Id, month)
                .Where(a => columns.ContainsKey(a.ColumnDefId))
                .Select(a => new LinkedMonth(a.Alias, month, columns[a.ColumnDefId]))),
        ];
    }

    private static bool SameName(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>Names of the data of an old column: its links, else the name in its code, else the code.</summary>
    private static List<string> NamesOfData(MonthLinkOutcome links, List<LinkedMonth> sourceLinks, ColumnDef column)
    {
        var own = sourceLinks.Where(l => l.Column.Id == column.Id).Select(l => l.Name).ToList();
        return own.Count > 0
            ? own
            : [(column is { IsMonthColumn: true, MonthNumber: { } month } ? links.Source.MonthCodes.NameOf(column.Code, month) : null) ?? column.Code];
    }

    /// <summary>
    /// The one new column linked to one of the names in the month; <c>null</c> when there is none. Two of them for one name are a
    /// conflict if there are values to move.
    /// </summary>
    private static ColumnDef? LinkedTarget(
        MonthLinkOutcome links, string tablePath, List<LinkedMonth> targetLinks, List<string> names, ColumnDef column, int month, long values)
    {
        var candidates = new List<ColumnDef>();
        foreach (var name in names)
        {
            var claimants = targetLinks.Where(l => l.Month == month && SameName(l.Name, name)).Select(l => l.Column).DistinctBy(c => c.Id).ToList();
            if (claimants.Count > 1 && values > 0)
            {
                AddConflict(links, $"{tablePath}.{claimants[0].Code}", $"{tablePath}.{claimants[1].Code}", name, month);
            }

            candidates.AddRange(claimants);
        }

        return candidates.Find(c => string.Equals(c.Code, column.Code, StringComparison.Ordinal)) ?? candidates.FirstOrDefault();
    }

    /// <summary>The conflicts as items of the report, so that the preview names both columns.</summary>
    private static IEnumerable<VersionMigrationItem> ConflictItems(MonthLinkOutcome links)
        => links.Conflicts.Select(c => new VersionMigrationItem(
            c.First, MonthLinkConflictKind, ChangeClass.Breaking, 0,
            string.Create(CultureInfo.InvariantCulture, $"{c.Name} ({c.Month:00})"), c.First, c.Second));

    private static void AddConflict(MonthLinkOutcome links, string first, string second, string name, int month)
    {
        var conflict = new VersionMigrationMonthLinkConflict(first, second, name, month);
        if (!links.Conflicts.Contains(conflict))
        {
            links.Conflicts.Add(conflict);
        }
    }

    /// <summary>
    /// Old month columns whose data lies in a new column with another code: both are linked to the same month of the same name. An old
    /// column without links is looked for by the name in its code, and only when the new version has no column with its code.
    /// </summary>
    private static Dictionary<int, ColumnDef> PairByLink(
        MonthLinkOutcome links, string tablePath, TableDef from, TableDef to, List<LinkedMonth> sourceLinks, List<LinkedMonth> targetLinks,
        IReadOnlyDictionary<int, long> valuesByColumn, IReadOnlyList<VersionMigrationColumnRename>? columnRenames)
    {
        var pairs = new Dictionary<int, ColumnDef>();
        if (targetLinks.Count == 0)
        {
            return pairs;
        }

        var sourceByCode = Live(from.Columns).ToDictionary(c => c.Code, StringComparer.Ordinal);
        var targetCodes = Live(to.Columns).Select(c => c.Code).ToHashSet(StringComparer.Ordinal);
        var linked = sourceLinks.Select(l => l.Column.Id).ToHashSet();
        foreach (var column in Live(from.Columns).Where(c => c is { IsMonthColumn: true, MonthNumber: not null }))
        {
            // The map of renames is the word of a person and decides before.
            if ((!linked.Contains(column.Id) && targetCodes.Contains(column.Code))
                || columnRenames?.Any(r => string.Equals(r.FromColumnCode, column.Code, StringComparison.Ordinal)) == true)
            {
                continue;
            }

            var found = LinkedTarget(
                links, tablePath, targetLinks, NamesOfData(links, sourceLinks, column), column, column.MonthNumber!.Value,
                Count(valuesByColumn, column.Id));
            if (found is not null && !string.Equals(found.Code, column.Code, StringComparison.Ordinal))
            {
                pairs[column.Id] = found;
            }
        }

        // One new column takes the values of one old column. A pair that is dropped goes back to its own code, which may be claimed too:
        // the check starts again until nothing is dropped.
        while (DropClaimedTwice())
        {
        }

        return pairs;

        bool DropClaimedTwice()
        {
            // The one with values goes first.
            var taken = new Dictionary<int, ColumnDef>();
            foreach (var column in Live(from.Columns).Where(c => pairs.ContainsKey(c.Id)).OrderByDescending(c => Count(valuesByColumn, c.Id) > 0))
            {
                var found = pairs[column.Id];
                var other = taken.GetValueOrDefault(found.Id)
                            ?? (sourceByCode.TryGetValue(found.Code, out var byCode) && !pairs.ContainsKey(byCode.Id) ? byCode : null);
                if (other is null)
                {
                    taken[found.Id] = column;
                    continue;
                }

                pairs.Remove(column.Id);
                if (Count(valuesByColumn, column.Id) > 0)
                {
                    var names = NamesOfData(links, sourceLinks, column);
                    AddConflict(
                        links, $"{tablePath}.{column.Code}", $"{tablePath}.{other.Code}",
                        names.Find(n => targetLinks.Exists(l => l.Column.Id == found.Id && SameName(l.Name, n))) ?? names[0],
                        column.MonthNumber!.Value);
                }

                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Notes of the plan: month columns taken by their code although the new version links them to another name only. One item for all
    /// months of a family; it stops nobody.
    /// </summary>
    private static void NoteTakenByCode(
        List<VersionMigrationItem> items, string tablePath, List<LinkedMonth> targetLinks,
        List<(List<string> Names, ColumnDef Target, long Values)> takenByCode)
    {
        var namesOfTarget = targetLinks.ToLookup(l => l.Column.Id, l => l.Name);
        var families = takenByCode
            .Where(t => namesOfTarget[t.Target.Id].Any()
                        && !namesOfTarget[t.Target.Id].Any(n => t.Names.Exists(own => SameName(own, n))))
            .GroupBy(t => (Own: string.Join(", ", t.Names), Linked: string.Join(", ", namesOfTarget[t.Target.Id].Order(StringComparer.Ordinal))))
            .Where(g => g.Any(t => t.Values > 0));
        foreach (var family in families)
        {
            var codes = family.OrderBy(t => t.Target.MonthNumber).Select(t => t.Target.Code).ToList();
            var path = codes.Count == 1 ? codes[0] : string.Create(CultureInfo.InvariantCulture, $"{codes[0]}..{codes[^1]}");
            items.Add(new(
                $"{tablePath}.{path}", TakenByCodeKind, ChangeClass.Presentation, family.Sum(t => t.Values), MonthLinkField,
                family.Key.Own, family.Key.Linked));
        }
    }
}
