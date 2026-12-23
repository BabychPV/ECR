// src/Ecr.Infrastructure/Persistence/ApprovedBindingSetCache.cs
using System.Collections.Concurrent;

namespace Ecr.Infrastructure.Persistence;

/// <summary>One binding of an approved set, without the versions of its methodology.</summary>
/// <remarks>The versions are read anew: a methodology may get one more, and it may have calculated the approved month.</remarks>
internal sealed record ApprovedSetItem(
    int SetId, int BindingId, int TableDefId, int ColumnDefId, int MethodologyId, string OutputCode, string MatchJson);

/// <summary>
/// Approved sets in the memory of the process. A set never changes, so nothing has to be invalidated; the size is limited: above
/// <see cref="MaxItems"/> the cache is emptied and fills again from what is asked for.
/// </summary>
public sealed class ApprovedBindingSetCache
{
    /// <summary>How many bindings are kept at most (about 200 bytes each).</summary>
    public const int MaxItems = 100_000;

    private readonly ConcurrentDictionary<int, IReadOnlyList<ApprovedSetItem>> _sets = new();
    private int _items;

    /// <summary>How many bindings are kept now.</summary>
    public int Count => Volatile.Read(ref _items);

    internal bool TryGet(int setId, out IReadOnlyList<ApprovedSetItem> items)
    {
        if (_sets.TryGetValue(setId, out var known))
        {
            items = known;
            return true;
        }

        items = [];
        return false;
    }

    internal void Add(int setId, IReadOnlyList<ApprovedSetItem> items)
    {
        // An empty set counts too: it takes a place.
        var size = items.Count + 1;
        if (size > MaxItems)
        {
            return;
        }

        if (Volatile.Read(ref _items) + size > MaxItems)
        {
            _sets.Clear();
            Interlocked.Exchange(ref _items, 0);
        }

        if (_sets.TryAdd(setId, items))
        {
            Interlocked.Add(ref _items, size);
        }
    }
}
