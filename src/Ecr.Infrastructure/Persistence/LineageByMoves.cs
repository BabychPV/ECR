// src/Ecr.Infrastructure/Persistence/LineageByMoves.cs
namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// F183: which columns (or tables) of the other versions of a template are the one asked for, when moves of the project have renamed some.
/// </summary>
/// <remarks>
/// A code is no key once it is used again, and the order of the moves is not kept beside the renames. A kept pair says between which two versions a move
/// went, and in which direction. So:
/// <list type="number">
/// <item>Between two versions joined by a pair of the project the pair decides; without one the same code, unless a pair of that move gave the code to
/// another column. This is followed both ways through all joined versions.</item>
/// <item>A version no pair touches is joined by the codes the column is known by. If it is newer than the renaming moves, the code they ended with goes
/// first; if it is older, the one they began with, and where that end has no such code, the other is asked: the moves may have gone to older versions.
/// ⚠ Not so for a newer one: the end of the moves does not have the code because they gave it up, so the column under it is only possible (rule 5).</item>
/// <item>An obsolete global pair does not say whose move it was: where the same code stands on the other side too, both are possible.</item>
/// <item>⛔ Where two columns remain, both are named and marked as doubtful: nobody may decide by a doubtful one that a number of a person can go.</item>
/// <item>⛔ A column under one of these codes that is not linked is another one only when the pairs of the project prove it: followed from both, they lead
/// to two columns of one version. Every other one is doubtful, together with the columns it is paired with. So a number a person typed is rather held
/// once too often than lost. ⚠ The renames cannot tell of a return: 1A became 2B, and a move back without a rename took 2B to 1B.</item>
/// </list>
/// </remarks>
internal sealed class LineageByMoves
{
    private readonly Dictionary<int, LineageNode> _nodes;
    private readonly Dictionary<(int VersionId, string Path), int> _byPath;
    private readonly ILookup<string, LineageNode> _ofPath;
    private readonly Dictionary<int, HashSet<int>> _partners = [];
    private readonly Dictionary<int, HashSet<int>> _possible = [];
    private readonly Dictionary<int, HashSet<int>> _joined = [];
    private readonly Dictionary<int, HashSet<int>> _next = [];
    private readonly Dictionary<int, HashSet<int>> _paired = [];
    private readonly HashSet<int> _left = [];
    private readonly HashSet<int> _entered = [];

    /// <summary>The versions joined by pairs, group by group, and each version without a pair as a group of its own; by template.</summary>
    private readonly Dictionary<int, List<Group>> _groups;

    /// <param name="nodes">All columns, in all versions, under the paths the pairs mention.</param>
    /// <param name="pairs">The pairs of the project, old and new column, and the obsolete global ones.</param>
    public LineageByMoves(IEnumerable<LineageNode> nodes, IEnumerable<(int From, int To, bool IsGlobal)> pairs)
    {
        _nodes = nodes.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First());
        _byPath = _nodes.Values.GroupBy(n => (n.VersionId, Key(n))).ToDictionary(g => g.Key, g => g.Min(n => n.Id));
        _ofPath = _nodes.Values.ToLookup(Key, StringComparer.Ordinal);
        foreach (var (from, to, isGlobal) in pairs)
        {
            if (!_nodes.TryGetValue(from, out var older) || !_nodes.TryGetValue(to, out var newer) || older.VersionId == newer.VersionId)
            {
                continue;
            }

            Put(isGlobal ? _possible : _partners, from, to);
            Put(isGlobal ? _possible : _partners, to, from);
            Put(_next, from, to);
            Put(_joined, older.VersionId, newer.VersionId);
            Put(_joined, newer.VersionId, older.VersionId);
            _left.Add(older.VersionId);
            _entered.Add(newer.VersionId);
        }

        _groups = _nodes.Values.GroupBy(n => n.TemplateId).ToDictionary(t => t.Key, t => GroupsOf([.. t.Select(n => n.VersionId).Distinct().Order()]));
    }

    /// <summary>The pairs say something about this column: its path is one of theirs.</summary>
    /// <param name="id">Column.</param>
    public bool Knows(int id) => _nodes.ContainsKey(id);

    /// <summary>All columns that stand under one of the paths of these, whichever column they are.</summary>
    /// <param name="ids">Columns.</param>
    public List<int> UnderTheSamePaths(IEnumerable<int> ids)
    {
        var paths = ids.Where(_nodes.ContainsKey).Select(id => Key(_nodes[id])).ToHashSet(StringComparer.Ordinal);
        return [.. paths.SelectMany(p => _ofPath[p]).Select(n => n.Id)];
    }

    /// <summary>The former and later ids of a column.</summary>
    /// <param name="id">Column; the pairs know it (<see cref="Knows"/>).</param>
    public Lineage Of(int id)
    {
        var asked = _nodes[id];
        var found = new Dictionary<int, HashSet<int>> { [asked.VersionId] = [id] };
        var doubtfulVersions = new HashSet<int>();
        var doubtful = new HashSet<int>();
        var groups = _groups[asked.TemplateId];
        var own = groups.Single(g => g.Versions.Contains(asked.VersionId));
        Follow(own);

        // The groups of renaming moves next, the newest first: each hangs on what is known already.
        var renamed = groups.Where(g => g.IsJoined && g != own).OrderByDescending(g => g.Versions[^1]).ToList();
        for (var again = true; again;)
        {
            again = false;
            foreach (var group in renamed.Where(g => !g.Versions.Any(found.ContainsKey)).ToList())
            {
                var older = !own.IsJoined && own.Versions[0] < group.Versions[0];
                var newer = !own.IsJoined && own.Versions[0] > group.Versions[^1];
                var hung = older ? [] : Hang(Known(g => g.Roots), group.Sinks);
                if (older || (!own.IsJoined && !newer) || (own.IsJoined && hung.Count == 0))
                {
                    hung.UnionWith(Hang(Known(g => g.Sinks), group.Roots));
                }

                if (older && hung.Count == 0)
                {
                    hung = Hang(Known(g => g.Roots), group.Sinks);
                }

                if (hung.Count == 0)
                {
                    continue;
                }

                foreach (var column in hung)
                {
                    Put(found, _nodes[column].VersionId, column);
                }

                again = true;
                Follow(group);
            }
        }

        // Then the versions no renaming move touched.
        var known = groups.Where(g => g.IsJoined && g.Versions.Any(found.ContainsKey)).ToList();
        foreach (var version in groups.Where(g => !g.IsJoined && g != own).Select(g => g.Versions[0]))
        {
            var candidates = At(version, found.Values.SelectMany(c => c));
            IEnumerable<int> nearest = known.Count == 0 ? new[] { id }
                : version > known.Max(g => g.Versions[^1]) ? ColumnsAt(known.MaxBy(g => g.Versions[^1])!.Sinks)
                : version < known.Min(g => g.Versions[0]) ? ColumnsAt(known.MinBy(g => g.Versions[0])!.Roots)
                : found.Values.SelectMany(c => c);
            var likely = At(version, nearest);
            likely = likely.Count > 0 ? likely : candidates;
            doubtful.UnionWith(likely.Count > 1 ? candidates : candidates.Except(likely));
            if (likely.Count > 0)
            {
                found[version] = likely;
            }
        }

        doubtful.UnionWith(found.Where(f => f.Value.Count > 1 || doubtfulVersions.Contains(f.Key)).SelectMany(f => f.Value));
        var linked = found.Values.SelectMany(c => c).ToHashSet();
        AddUnproven();
        doubtful.Remove(id);
        return new Lineage([.. linked.Order()], [.. doubtful.Order()]);

        // Rule 5, until no code is new.
        void AddUnproven()
        {
            var proven = Paired(id).ToLookup(c => _nodes[c].VersionId);
            for (var before = -1; before < doubtful.Count;)
            {
                before = doubtful.Count;
                doubtful.UnionWith(UnderTheSamePaths(linked.Concat(doubtful))
                    .Where(c => !linked.Contains(c) && !doubtful.Contains(c))
                    .Select(Paired)
                    .Where(p => !p.Any(c => proven[_nodes[c].VersionId] is var there && there.Any() && !there.Contains(c)))
                    .SelectMany(p => p)
                    .Where(c => !linked.Contains(c))
                    .ToList());
            }
        }

        // Rule 1, through all versions of a group.
        void Follow(Group group)
        {
            var next = new Queue<int>(group.Versions.Where(found.ContainsKey));
            while (next.TryDequeue(out var from))
            {
                foreach (var to in _joined.GetValueOrDefault(from) ?? [])
                {
                    if (to == asked.VersionId)
                    {
                        continue;
                    }

                    var grown = false;
                    foreach (var column in found[from].SelectMany(c => Step(c, to)).ToList())
                    {
                        grown |= Put(found, to, column);
                    }

                    if (grown)
                    {
                        next.Enqueue(to);
                    }
                }
            }

            // Two ways to one version that say different things: nothing of the group is certain.
            if (group.Versions.Any(v => found.TryGetValue(v, out var there) && there.Count > 1))
            {
                doubtfulVersions.UnionWith(group.Versions);
            }
        }

        IEnumerable<int> Known(Func<Group, IReadOnlyList<int>> ends)
            => ColumnsAt(groups.Where(g => g.Versions.Any(found.ContainsKey)).SelectMany(ends));

        IEnumerable<int> ColumnsAt(IEnumerable<int> versions) => versions.SelectMany(v => found.GetValueOrDefault(v) ?? []);

        HashSet<int> Hang(IEnumerable<int> columns, IReadOnlyList<int> versions)
        {
            var from = columns.ToList();
            return [.. versions.SelectMany(v => At(v, from))];
        }
    }

    /// <summary>
    /// The same as chains, each column in one of them at most and one column of a version in a chain: old to new and new to old, in the
    /// order of the renames; a version none of them touched may stand anywhere. For those who translate a column and cannot use two answers.
    /// </summary>
    /// <remarks>
    /// The columns the pairs name choose first. ⚠ Where an obsolete global pair leaves a doubt nothing is linked, and the code decides as before.
    /// </remarks>
    public (Dictionary<int, int> Forward, Dictionary<int, int> Backward) Chains()
    {
        var forward = new Dictionary<int, int>();
        var backward = new Dictionary<int, int>();
        var lineages = _nodes.Keys.ToDictionary(id => id, Of);
        var taken = new HashSet<int>();
        foreach (var seed in _nodes.Values
                     .OrderByDescending(n => _partners.ContainsKey(n.Id)).ThenByDescending(n => n.VersionId).ThenBy(n => n.Id).Select(n => n.Id))
        {
            if (!taken.Add(seed))
            {
                continue;
            }

            var chain = lineages[seed].Linked.Except(lineages[seed].Doubtful)
                .Where(id => id == seed || (Agrees(id, seed) && taken.Add(id)))
                .OrderBy(id => _nodes[id].VersionId)
                .ToList();
            var moved = Moved(chain);
            chain = [.. chain.OrderBy(id => moved[id])];
            foreach (var (older, newer) in chain.Zip(chain.Skip(1)))
            {
                forward[older] = newer;
                backward[newer] = older;
            }
        }

        return (forward, backward);

        // How many moves led to each column of a chain. A circle of moves has no first one; the number of rounds ends it.
        Dictionary<int, int> Moved(List<int> chain)
        {
            var moves = chain.ToDictionary(id => id, _ => 0);
            for (var round = 1; round < chain.Count; round++)
            {
                foreach (var id in chain)
                {
                    foreach (var to in (_next.GetValueOrDefault(id) ?? []).Where(moves.ContainsKey))
                    {
                        moves[to] = Math.Max(moves[to], Math.Min(moves[id] + 1, chain.Count));
                    }
                }
            }

            return moves;
        }

        bool Agrees(int id, int with)
            => lineages[id].Linked.Contains(with)
               && (!lineages[id].Doubtful.Contains(with) || !(_possible.ContainsKey(id) || _possible.ContainsKey(with)));
    }

    /// <summary>The column and all it is joined with by pairs of the project, from move to move.</summary>
    private HashSet<int> Paired(int id)
    {
        if (!_paired.TryGetValue(id, out var all))
        {
            all = [id];
            var next = new Queue<int>(all);
            while (next.TryDequeue(out var from))
            {
                foreach (var to in (_partners.GetValueOrDefault(from) ?? []).Where(all.Add))
                {
                    next.Enqueue(to);
                }
            }

            foreach (var column in all)
            {
                _paired[column] = all;
            }
        }

        return all;
    }

    /// <summary>The column of a version a move has joined with that of <paramref name="column"/>: the pair, else the code nobody else got.</summary>
    private HashSet<int> Step(int column, int to)
    {
        var pairs = In(_partners, column, to);
        if (pairs.Count > 0)
        {
            return pairs;
        }

        pairs = In(_possible, column, to);
        if (_byPath.TryGetValue((to, Key(_nodes[column])), out var same) && In(_partners, same, _nodes[column].VersionId).Count == 0)
        {
            pairs.Add(same);
        }

        return pairs;
    }

    private HashSet<int> In(Dictionary<int, HashSet<int>> partners, int column, int version)
        => [.. (partners.GetValueOrDefault(column) ?? []).Where(p => _nodes[p].VersionId == version)];

    private HashSet<int> At(int version, IEnumerable<int> columns)
        => [.. columns.Select(c => _byPath.TryGetValue((version, Key(_nodes[c])), out var there) ? there : 0).Where(there => there != 0)];

    private List<Group> GroupsOf(List<int> versions)
    {
        var groups = new List<Group>();
        var seen = new HashSet<int>();
        foreach (var version in versions)
        {
            if (!seen.Add(version))
            {
                continue;
            }

            var members = new List<int> { version };
            for (var i = 0; i < members.Count; i++)
            {
                members.AddRange((_joined.GetValueOrDefault(members[i]) ?? []).Where(seen.Add));
            }

            members.Sort();
            groups.Add(new Group(
                members, Ends(members, v => _left.Contains(v) && !_entered.Contains(v)), Ends(members, v => _entered.Contains(v) && !_left.Contains(v))));
        }

        return groups;
    }

    /// <summary>Where the moves of a group began or ended; when they went in a circle nobody knows, and every version may be it.</summary>
    private static List<int> Ends(List<int> members, Func<int, bool> isEnd)
        => members.Where(isEnd).ToList() is { Count: > 0 } ends ? ends : members;

    /// <summary>The codes are compared as the database does it.</summary>
    private static string Key(LineageNode node) => FormattableString.Invariant($"{node.TemplateId}/{node.Path.ToUpperInvariant()}");

    private static bool Put(Dictionary<int, HashSet<int>> to, int key, int value)
    {
        if (!to.TryGetValue(key, out var values))
        {
            to[key] = values = [];
        }

        return values.Add(value);
    }

    /// <param name="Versions">By id.</param>
    /// <param name="Roots">Versions the moves only left.</param>
    /// <param name="Sinks">Versions the moves only entered.</param>
    private sealed record Group(IReadOnlyList<int> Versions, IReadOnlyList<int> Roots, IReadOnlyList<int> Sinks)
    {
        public bool IsJoined => Versions.Count > 1;
    }
}

/// <summary>A column or table of a template version.</summary>
/// <param name="Id">Column or table.</param>
/// <param name="VersionId">Its version.</param>
/// <param name="TemplateId">The template of the version.</param>
/// <param name="Path">The codes of the sheet, the table and the column.</param>
internal sealed record LineageNode(int Id, int VersionId, int TemplateId, string Path);

/// <summary>The ids of one column (or table) in the versions of its template.</summary>
/// <param name="Linked">The ids, itself among them; where two are equally likely, both.</param>
/// <param name="Doubtful">Those of them that are not certain, and those that are only possible and not in <paramref name="Linked"/>.</param>
internal sealed record Lineage(IReadOnlyList<int> Linked, IReadOnlyList<int> Doubtful);
