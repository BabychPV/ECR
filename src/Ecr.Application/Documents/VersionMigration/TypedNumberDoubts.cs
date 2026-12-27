// src/Ecr.Application/Documents/VersionMigration/TypedNumberDoubts.cs
namespace Ecr.Application.Documents.VersionMigration;

/// <summary>A column of a version of the template.</summary>
/// <param name="Id">Column.</param>
/// <param name="VersionId">Its version.</param>
/// <param name="Path">The codes <c>SHEET.TABLE.COLUMN</c>.</param>
/// <param name="Code">The code of the column alone.</param>
public sealed record ColumnOfVersion(int Id, int VersionId, string Path, string Code);

/// <summary>A kept rename.</summary>
/// <param name="FromId">Column before the move.</param>
/// <param name="ToId">Column after it.</param>
/// <param name="IsGlobal">An obsolete one: nobody knows whose move it was.</param>
public sealed record KeptRename(int FromId, int ToId, bool IsGlobal);

/// <summary>What is kept about the columns of a template and the moves of a project.</summary>
/// <param name="Columns">Every column, in all versions, under a path that matters.</param>
/// <param name="Renames">The renames that apply to the project.</param>
public sealed record ColumnHistory(IReadOnlyList<ColumnOfVersion> Columns, IReadOnlyList<KeptRename> Renames);

/// <summary>Where an entry of the journal belongs before the move, and whether it can still be told after it.</summary>
/// <param name="EntryColumnId">The column the entry names: that of the version it was written on.</param>
/// <param name="SourceColumnId">The column of the source version its number may stand in.</param>
/// <param name="TargetColumnId">Where the move puts that number; <c>null</c> - another column for each month.</param>
/// <param name="InDoubt">After the move the kept data does not say that the entry is one of the target column.</param>
public sealed record TypedNumberEntry(int EntryColumnId, int SourceColumnId, int? TargetColumnId, bool InDoubt);

/// <summary>A cell that a source fills by the binding of a version of the template (<c>ext.CellSourceBinding</c>).</summary>
/// <param name="VersionId">The version.</param>
/// <param name="ColumnDefId">Its column.</param>
/// <param name="RowKey">Row.</param>
/// <param name="BindingId">The binding.</param>
/// <param name="TableDefId">Table of the column.</param>
public sealed record CellBindingOfVersion(int VersionId, int ColumnDefId, string RowKey, int BindingId = 0, int TableDefId = 0);

/// <summary>A cell the target version connects to a source and the source version does not.</summary>
/// <param name="SourceColumnId">The column of the source version its number stands in.</param>
/// <param name="RowKey">Row.</param>
/// <param name="Month">Only in this month; <c>null</c> - in every one.</param>
public sealed record NewlyBoundCell(int SourceColumnId, string RowKey, int? Month);

/// <summary>
/// F183: after which moves a number a person typed can no longer be told from one of the source. The journal keeps the column of the version the number
/// was typed on; which one that is today is only known from the codes and the kept renames. They do not keep the order of the moves.
/// </summary>
/// <remarks>
/// An entry is certain when its own column is the target column, when a rename joins the two directly, or when the codes and renames lead from its column
/// to the target column and nowhere to two columns of one version. Everything else is in doubt: rather one name too many than a number lost without a
/// word. This only names columns; it writes nothing and does not depend on how the load of the source decides.
/// </remarks>
public static class TypedNumberDoubts
{
    /// <summary>
    /// The load of the source finds an entry again after its column was renamed (F183). ⛔ <c>false</c> on a build where it knows an entry only by the
    /// code of its column: then every renamed column with a number of a person is named.
    /// </summary>
    public static bool EntriesFollowRenames => true;

    /// <summary>The entries that matter for the columns in doubt; empty when nothing is.</summary>
    /// <param name="history">The kept data, without this move.</param>
    /// <param name="renames">The renames of this move.</param>
    /// <param name="moved">Source column to target column, as the move takes them.</param>
    /// <param name="byMonth">Source columns whose months go to a column each. The move keeps the pairs, so the load finds their entries again (F188).</param>
    /// <param name="sourceVersionId">The version the project is on.</param>
    /// <param name="targetVersionId">The version it moves to.</param>
    /// <param name="followed"><see cref="EntriesFollowRenames"/>.</param>
    /// <param name="bound">Source columns whose entries matter although nothing is in doubt: the target version connects cells of them to a source.</param>
    public static IReadOnlyList<TypedNumberEntry> Find(
        ColumnHistory history, IReadOnlyList<(int From, int To)> renames, IReadOnlyDictionary<int, int> moved, IReadOnlySet<int> byMonth,
        int sourceVersionId, int targetVersionId, bool followed, IReadOnlySet<int>? bound = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(renames);
        ArgumentNullException.ThrowIfNull(moved);
        ArgumentNullException.ThrowIfNull(byMonth);
        var graph = new Graph(history, renames);
        var renamedVersions = graph.RenamedVersions.Append(sourceVersionId).Append(targetVersionId).ToHashSet();
        var found = new List<TypedNumberEntry>();
        foreach (var entry in graph.Columns)
        {
            var known = graph.From(entry, everyCode: false);
            var (sources, lost) = SourcesOf(entry, known);
            var single = !lost
                         && !known.GroupBy(c => c.VersionId).Any(v => v.Count() > 1 && (v.Key == entry.VersionId || renamedVersions.Contains(v.Key)));
            foreach (var source in sources)
            {
                if (byMonth.Contains(source.Id))
                {
                    var certain = sources.Count == 1 && (source == entry || (!lost && graph.AreJoined(entry, source)) || (single && known.Contains(source)));
                    found.Add(new TypedNumberEntry(entry.Id, source.Id, null, InDoubt: !certain || !followed));
                }
                else if (moved.TryGetValue(source.Id, out var id) && graph.Find(id) is { } target)
                {
                    var certain = sources.Count == 1
                                  && (target == entry || (!lost && graph.AreJoined(entry, target)) || (single && known.Contains(target)));
                    var told = followed || string.Equals(entry.Code, target.Code, StringComparison.OrdinalIgnoreCase);
                    found.Add(new TypedNumberEntry(entry.Id, source.Id, id, InDoubt: !certain || !told));
                }
            }
        }

        var inDoubt = found.Where(e => e.InDoubt).Select(e => e.SourceColumnId).ToHashSet();
        return [.. found.Where(e => inDoubt.Contains(e.SourceColumnId) || bound?.Contains(e.SourceColumnId) == true)];

        // Where the number of an entry stands now. An entry of today's version names the column itself.
        (List<ColumnOfVersion> Sources, bool Lost) SourcesOf(ColumnOfVersion entry, HashSet<ColumnOfVersion> known)
        {
            if (entry.VersionId == sourceVersionId)
            {
                return ([entry], false);
            }

            var sources = known.Where(c => c.VersionId == sourceVersionId).ToHashSet();

            // Typed on a newer version: the project has come back, and it may have done so by the code.
            if (entry.VersionId > sourceVersionId && graph.UnderTheCodeOf(entry, sourceVersionId) is { } same)
            {
                sources.Add(same);
            }

            return sources.Count > 0
                ? ([.. sources], false)
                : ([.. graph.From(entry, everyCode: true).Where(c => c.VersionId == sourceVersionId)], true);
        }
    }

    /// <summary>The cells of the source version that only the target version connects to a source.</summary>
    /// <param name="bindings">The active bindings of both versions.</param>
    /// <param name="plan">Pairs of columns.</param>
    /// <param name="targetVersionId">The version the project moves to.</param>
    public static IReadOnlyList<NewlyBoundCell> NewlyBound(
        IReadOnlyList<CellBindingOfVersion> bindings, VersionMigrationPlan plan, int targetVersionId)
    {
        return [.. NewlyBoundPairs(bindings, plan, targetVersionId).Select(p => p.Cell).Distinct()];
    }

    /// <summary>The bindings of the target version that fill cells no source filled before the move.</summary>
    /// <param name="bindings">The active bindings of both versions.</param>
    /// <param name="plan">Pairs of columns.</param>
    /// <param name="targetVersionId">The version the project moves to.</param>
    public static IReadOnlyList<CellBindingOfVersion> NewBindings(
        IReadOnlyList<CellBindingOfVersion> bindings, VersionMigrationPlan plan, int targetVersionId)
        => [.. NewlyBoundPairs(bindings, plan, targetVersionId).Select(p => p.Binding).Distinct()];

    private static IEnumerable<(CellBindingOfVersion Binding, NewlyBoundCell Cell)> NewlyBoundPairs(
        IReadOnlyList<CellBindingOfVersion> bindings, VersionMigrationPlan plan, int targetVersionId)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(plan);
        var before = bindings.Where(b => b.VersionId != targetVersionId).Select(b => (b.ColumnDefId, b.RowKey.ToUpperInvariant())).ToHashSet();
        var sources = plan.Columns.Select(c => (c.TargetColumnDefId, c.SourceColumnDefId, Month: (int?)null))
            .Concat(plan.MonthColumns.Select(c => (c.TargetColumnDefId, c.SourceColumnDefId, Month: (int?)c.MonthNumber)))
            .ToLookup(c => c.TargetColumnDefId);
        return bindings.Where(b => b.VersionId == targetVersionId)
            .SelectMany(b => sources[b.ColumnDefId].Select(s => (Binding: b, Cell: new NewlyBoundCell(s.SourceColumnDefId, b.RowKey, s.Month))))
            .Where(p => !before.Contains((p.Cell.SourceColumnId, p.Cell.RowKey.ToUpperInvariant())));
    }

    /// <summary>The columns of all versions, joined by renames and by equal codes.</summary>
    private sealed class Graph
    {
        private readonly Dictionary<int, ColumnOfVersion> _columns;
        private readonly Dictionary<string, List<ColumnOfVersion>> _byPath;
        private readonly Dictionary<int, HashSet<ColumnOfVersion>> _joined = [];
        private readonly Dictionary<int, HashSet<ColumnOfVersion>> _own = [];

        public Graph(ColumnHistory history, IReadOnlyList<(int From, int To)> renames)
        {
            _columns = history.Columns.DistinctBy(c => c.Id).ToDictionary(c => c.Id);

            // The codes are compared as the database does it.
            _byPath = _columns.Values.GroupBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            foreach (var (from, to, isGlobal) in history.Renames
                         .Select(r => (r.FromId, r.ToId, r.IsGlobal)).Concat(renames.Select(r => (r.From, r.To, false))))
            {
                if (Find(from) is not { } older || Find(to) is not { } newer || older.VersionId == newer.VersionId)
                {
                    continue;
                }

                Join(_joined, older, newer);
                RenamedVersions.Add(older.VersionId);
                RenamedVersions.Add(newer.VersionId);
                if (!isGlobal)
                {
                    Join(_own, older, newer);
                }
            }

            static void Join(Dictionary<int, HashSet<ColumnOfVersion>> joined, ColumnOfVersion one, ColumnOfVersion other)
            {
                Put(joined, one.Id, other);
                Put(joined, other.Id, one);
            }

            static void Put(Dictionary<int, HashSet<ColumnOfVersion>> joined, int id, ColumnOfVersion other)
            {
                if (!joined.TryGetValue(id, out var known))
                {
                    joined[id] = known = [];
                }

                known.Add(other);
            }
        }

        public IEnumerable<ColumnOfVersion> Columns => _columns.Values;

        public HashSet<int> RenamedVersions { get; } = [];

        public ColumnOfVersion? Find(int id) => _columns.GetValueOrDefault(id);

        public bool AreJoined(ColumnOfVersion one, ColumnOfVersion other) => _joined.TryGetValue(one.Id, out var joined) && joined.Contains(other);

        public ColumnOfVersion? UnderTheCodeOf(ColumnOfVersion column, int versionId) => _byPath[column.Path].Find(c => c.VersionId == versionId);

        /// <summary>Every column that may be this one.</summary>
        /// <param name="column">Column.</param>
        /// <param name="everyCode">Also where a rename in between says that the code went to another column.</param>
        public HashSet<ColumnOfVersion> From(ColumnOfVersion column, bool everyCode)
        {
            var all = new HashSet<ColumnOfVersion> { column };
            var next = new Queue<ColumnOfVersion>(all);
            while (next.TryDequeue(out var one))
            {
                foreach (var other in (_joined.GetValueOrDefault(one.Id) ?? [])
                         .Concat(_byPath[one.Path].Where(c => c.VersionId != one.VersionId && (everyCode || KeepsTheCode(one, c)))))
                {
                    if (all.Add(other))
                    {
                        next.Enqueue(other);
                    }
                }
            }

            return all;
        }

        /// <summary>
        /// Two columns under one code in two versions are one, unless a rename of the project between these versions took the code from the older one or
        /// gave it to the newer one.
        /// </summary>
        private bool KeepsTheCode(ColumnOfVersion one, ColumnOfVersion other)
        {
            var (older, newer) = one.VersionId < other.VersionId ? (one, other) : (other, one);
            return !(_own.GetValueOrDefault(older.Id) ?? []).Any(c => c.VersionId > older.VersionId && c.VersionId <= newer.VersionId && c != newer)
                   && !(_own.GetValueOrDefault(newer.Id) ?? []).Any(c => c.VersionId < newer.VersionId && c.VersionId >= older.VersionId && c != older);
        }
    }
}
