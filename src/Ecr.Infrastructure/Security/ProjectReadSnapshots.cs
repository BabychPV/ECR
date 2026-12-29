using System.Runtime.CompilerServices;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;

namespace Ecr.Infrastructure.Security;

/// <summary>Знімок-обʼєднання багатоверсійного проєкту (RPT-STABLE Part B) — один на набір ЕКЗЕМПЛЯРІВ знімків.</summary>
/// <remarks>
/// ⛔ P-6 (аудит 2026-11-10): <c>MetadataCache</c> віддає той самий екземпляр знімка, доки ревізія не змінилась; нова
/// ревізія — новий екземпляр, тож кеш за посиланнями не потребує інвалідації: обʼєднання зі старим екземпляром просто
/// перестає збігатися і будується наново. Обʼєднання лише читається (це шлях прав — S6, D-443): записувати в його
/// словники не можна, вони спільні між запитами.
/// </remarks>
internal static class ProjectReadSnapshots
{
    /// <summary>What the moves of a project renamed.</summary>
    /// <param name="Key">Differs whenever the renames do.</param>
    /// <param name="Tables">As <see cref="ColumnPathMapper.RenamesOfTablesAsync"/> gives it.</param>
    /// <param name="Columns">As <see cref="ColumnPathMapper.RenamesOfColumnsAsync"/> gives it.</param>
    internal sealed record Renames(string Key, IReadOnlyList<ColumnPathMapper.RenamedRow> Tables, IReadOnlyList<ColumnPathMapper.RenamedRow> Columns);

    private sealed record Merged(TemplateVersionSnapshot[] Others, TemplateVersionSnapshot Snapshot);

    /// <summary>
    /// The joined snapshots of one current version. A project has one at most for this current version, and projects with the same months and no renames share it: a move or a new
    /// timeline replaces what the project had, and what no project has any more is let go.
    /// </summary>
    private sealed class OfVersion
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<int, string> _keyOfProject = [];
        private readonly Dictionary<string, Merged> _byKey = new(StringComparer.Ordinal);

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _byKey.Count;
                }
            }
        }

        public Merged? Take(int projectId, string key, IReadOnlyList<TemplateVersionSnapshot> others)
        {
            lock (_lock)
            {
                if (!_byKey.TryGetValue(key, out var known) || known.Others.Length != others.Count
                    || !known.Others.Zip(others).All(p => ReferenceEquals(p.First, p.Second)))
                {
                    return null;
                }

                Point(projectId, key);
                return known;
            }
        }

        public void Put(int projectId, string key, Merged merged)
        {
            lock (_lock)
            {
                _byKey[key] = merged;
                Point(projectId, key);
            }
        }

        private void Point(int projectId, string key)
        {
            if (_keyOfProject.TryGetValue(projectId, out var before) && before == key)
            {
                return;
            }

            _keyOfProject[projectId] = key;
            if (before is not null && !_keyOfProject.ContainsValue(before))
            {
                _byKey.Remove(before);
            }
        }
    }

    private static readonly ConditionalWeakTable<TemplateVersionSnapshot, OfVersion> Cache = new();

    /// <summary>How many joined snapshots are kept for a current version.</summary>
    /// <param name="current">Snapshot of that version.</param>
    internal static int CountOf(TemplateVersionSnapshot current) => Cache.TryGetValue(current, out var kept) ? kept.Count : 0;

    /// <summary>Поточна версія проєкту разом з іншими його версіями: аркуші всіх, колонки й рядки — поточна перемагає.</summary>
    /// <param name="projectId">Project that asks.</param>
    /// <param name="current">Знімок поточної версії проєкту.</param>
    /// <param name="others">Знімки решти версій проєкту в сталому порядку (за Id версії).</param>
    /// <param name="versionsByMonth">From which month each version stands in the project; projects with other months have a snapshot of their own.</param>
    /// <param name="renames">What the moves of the project renamed; <c>null</c> - nothing.</param>
    public static TemplateVersionSnapshot Merge(
        int projectId, TemplateVersionSnapshot current, IReadOnlyList<TemplateVersionSnapshot> others, IReadOnlyList<TimelineEntry>? versionsByMonth = null,
        Renames? renames = null)
    {
        versionsByMonth ??= [];
        if (Find(projectId, current, others, versionsByMonth, renames?.Key) is { } known)
        {
            return known;
        }

        var sheets = new List<SheetDef>(current.Sheets);
        var columns = new Dictionary<int, ColumnDef>(current.ColumnsById);
        var rows = new Dictionary<(int TableDefId, string RowKey), RowDef>(current.RowsByKey);
        foreach (var other in others)
        {
            sheets.AddRange(other.Sheets);
            foreach (var column in other.ColumnsById)
            {
                columns.TryAdd(column.Key, column.Value);
            }

            foreach (var row in other.RowsByKey)
            {
                rows.TryAdd(row.Key, row.Value);
            }
        }

        var tables = sheets.SelectMany(s => s.Tables).ToList();
        var merged = current with
        {
            Sheets = sheets, ColumnsById = columns, RowsByKey = rows, VersionsByMonth = versionsByMonth,
            RenamedTables = Lineages(tables.Select(t => t.Id), renames?.Tables),
            RenamedColumns = Lineages(tables.SelectMany(t => t.Columns).Select(c => c.Id), renames?.Columns),
        };
        Cache.GetValue(current, _ => new OfVersion()).Put(projectId, KeyOf(others, versionsByMonth, renames?.Key), new Merged([.. others], merged));
        return merged;
    }

    /// <summary>The joined snapshot if there is one already.</summary>
    /// <param name="projectId">As in <see cref="Merge"/>.</param>
    /// <param name="current">As in <see cref="Merge"/>.</param>
    /// <param name="others">As in <see cref="Merge"/>.</param>
    /// <param name="versionsByMonth">As in <see cref="Merge"/>.</param>
    /// <param name="renames"><see cref="Renames.Key"/>; <c>null</c> - nothing was renamed.</param>
    public static TemplateVersionSnapshot? Find(
        int projectId, TemplateVersionSnapshot current, IReadOnlyList<TemplateVersionSnapshot> others, IReadOnlyList<TimelineEntry> versionsByMonth,
        string? renames)
        => Cache.TryGetValue(current, out var kept) ? kept.Take(projectId, KeyOf(others, versionsByMonth, renames), others)?.Snapshot : null;

    private static string KeyOf(IReadOnlyList<TemplateVersionSnapshot> others, IReadOnlyList<TimelineEntry> versionsByMonth, string? renames)
        => string.Join(',', others.Select(o => o.TemplateVersionId))
           + "|" + string.Join(',', versionsByMonth.Select(v => FormattableString.Invariant($"{v.FromPeriodKey}:{v.TemplateVersionId}")))
           + "|" + renames;

    private static Dictionary<int, IReadOnlyList<int>> Lineages(IEnumerable<int> ids, IReadOnlyList<ColumnPathMapper.RenamedRow>? renames)
    {
        if (renames is not { Count: > 0 })
        {
            return [];
        }

        var moves = ColumnPathMapper.Moves(renames);
        return ids.Where(moves.Knows).ToDictionary(id => id, id => (IReadOnlyList<int>)[.. moves.Of(id).Linked.Union(moves.Of(id).Doubtful)]);
    }
}
