// src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.OtherVersions.cs
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// fx-readers-on-another-version: after a move "from month" the months of a year stand on several versions of the template, and the journal names a column
/// by the id it had where the change was written. The approved month reads the same column by the id of its own version.
/// </content>
internal static partial class ApprovedReadsMark
{
    /// <summary>The changed columns that are one column with another id in another version.</summary>
    /// <param name="Common">The id all of them are compared under, for each id that is not it.</param>
    /// <param name="Own">The id in the version of an approved month, by that version and the common id; only where it is another one.</param>
    private sealed record SameColumns(IReadOnlyDictionary<int, int> Common, IReadOnlyDictionary<(int Version, int Column), int> Own)
    {
        /// <summary>
        /// The changed columns, by the common id, that stood in a table with rows of its own in each month in every version that changed them
        /// (<see cref="KeepsRowsByMonth"/>); what is not known is not in it.
        /// </summary>
        public HashSet<int> ByMonth { get; init; } = new HashSet<int>();

        /// <summary>All months stand on one version.</summary>
        public static readonly SameColumns None = new(new Dictionary<int, int>(), new Dictionary<(int Version, int Column), int>());

        /// <summary>The common id of a column of the journal.</summary>
        /// <param name="column">Its id there.</param>
        public int Of(int column) => Common.GetValueOrDefault(column, column);

        /// <summary>The id in a version; the common one itself if the version has no counterpart, and then it is no column of it.</summary>
        /// <param name="versionId">Template version of the approved month.</param>
        /// <param name="column">The common id.</param>
        public int In(int versionId, int column) => Own.GetValueOrDefault((versionId, column), column);
    }

    /// <summary>
    /// Finds the changed columns in the versions of the approved months, by the rule of the calculation itself (<see cref="VersionCounterpart"/>). A change
    /// of the versions of the approved months alone, when there is one, asks nothing. Otherwise: one command for the versions of the columns, however many
    /// there are, and the kept renames; the versions themselves are kept in memory.
    /// </summary>
    private static async Task<SameColumns> SameColumnsAsync(
        EcrDbContext db, long documentId, Dictionary<int, VersionReads> versions, IEnumerable<int> changed, IMetadataCache? metadata,
        IColumnRenameMap? columnRenames, CancellationToken ct)
    {
        if (metadata is null)
        {
            return SameColumns.None;
        }

        var ids = changed.Where(c => c != 0).ToHashSet();
        var columns = versions
            .SelectMany(v => v.Value.Columns.Where(c => ids.Contains(c.Id)).Select(c => (c.Id, c.TableDefId, Version: v.Key)))
            .ToList();
        var layouts = versions.Values.SelectMany(v => v.Tables).DistinctBy(t => t.Id).ToDictionary(t => t.Id, t => t.LayoutKind);
        var others = ids.Except(columns.Select(c => c.Id)).ToList();
        if (others.Count > 0)
        {
            var found = await (
                    from c in db.ColumnDefs.AsNoTracking()
                    where others.Contains(c.Id)
                    join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    select new { c.Id, c.TableDefId, s.TemplateVersionId, t.LayoutKind })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            columns.AddRange(found.Select(c => (c.Id, c.TableDefId, c.TemplateVersionId)));
            foreach (var column in found)
            {
                layouts[column.TableDefId] = column.LayoutKind;
            }
        }

        HashSet<int> ByMonth(IReadOnlyDictionary<int, int> common)
            => [.. columns.GroupBy(c => common.GetValueOrDefault(c.Id, c.Id))
                .Where(c => c.All(x => layouts.GetValueOrDefault(x.TableDefId) == Domain.Enums.TableLayoutKind.Static)).Select(c => c.Key)];

        var tables = columns.GroupBy(c => (c.Version, c.TableDefId)).ToList();
        if (!tables.Exists(t => versions.Keys.Any(v => v != t.Key.Version)))
        {
            return SameColumns.None with { ByMonth = ByMonth(SameColumns.None.Common) };
        }

        var renames = await VersionCounterpart.RenamesAsync(columnRenames, documentId, ct).ConfigureAwait(false);
        var pairs = new List<(int Column, int Version, int Own)>();
        foreach (var table in tables)
        {
            var from = await metadata.GetAsync(table.Key.Version, ct).ConfigureAwait(false);
            foreach (var versionId in versions.Keys.Where(v => v != table.Key.Version))
            {
                var to = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
                if (VersionCounterpart.Of(from, table.Key.TableDefId, to, renames) is { } counterpart)
                {
                    pairs.AddRange(table
                        .Where(c => counterpart.Columns.ContainsKey(c.Id))
                        .Select(c => (c.Id, versionId, counterpart.Columns[c.Id])));
                }
            }
        }

        // The lowest id is the common one: the first version of the year, where a year keeps the rows of all months.
        var common = pairs.SelectMany(p => new[] { p.Column, p.Own }).Distinct().ToDictionary(c => c, c => c);
        for (var moved = true; moved;)
        {
            moved = false;
            foreach (var (column, _, own) in pairs.Where(p => common[p.Column] != common[p.Own]))
            {
                common[column] = common[own] = Math.Min(common[column], common[own]);
                moved = true;
            }
        }

        var ofVersions = new Dictionary<(int Version, int Column), int>();
        foreach (var (column, versionId, own) in pairs)
        {
            ofVersions[(versionId, common[column])] = own;
        }

        foreach (var (id, _, versionId) in columns.Where(c => versions.ContainsKey(c.Version) && common.ContainsKey(c.Id)))
        {
            ofVersions[(versionId, common[id])] = id;
        }

        return new SameColumns(common.Where(c => c.Key != c.Value).ToDictionary(c => c.Key, c => c.Value), ofVersions) { ByMonth = ByMonth(common) };
    }
}
