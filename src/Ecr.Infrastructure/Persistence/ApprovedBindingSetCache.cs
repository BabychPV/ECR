// src/Ecr.Infrastructure/Persistence/ApprovedBindingSetCache.cs
namespace Ecr.Infrastructure.Persistence;

/// <summary>One binding of an approved set, without the versions of its methodology.</summary>
/// <remarks>The versions are read anew: a methodology may get one more, and it may have calculated the approved month.</remarks>
internal sealed record ApprovedSetItem(
    int SetId, int BindingId, int TableDefId, int ColumnDefId, int MethodologyId, string OutputCode, string MatchJson);

/// <summary>
/// Approved sets in the memory of the process. A set never changes, so nothing has to be invalidated; the size is limited: above
/// the limit the sets that were not asked for the longest go first. A database restored under a running process needs a restart, as
/// for the other memories of the application.
/// </summary>
/// <param name="maxItems">How many bindings are kept at most (<see cref="LimitKey"/>); 0 - none.</param>
public sealed class ApprovedBindingSetCache(int maxItems = ApprovedBindingSetCache.DefaultMaxItems)
{
    /// <summary>Setting of the limit.</summary>
    public const string LimitKey = "Calculations:ApprovedBindingsInMemory";

    /// <summary>The limit without the setting: about 40 MB at 200 bytes a binding.</summary>
    public const int DefaultMaxItems = 200_000;

    private readonly object _gate = new();
    private readonly Dictionary<int, LinkedListNode<(int SetId, IReadOnlyList<ApprovedSetItem> Items)>> _sets = [];

    // The set asked for last stands first.
    private readonly LinkedList<(int SetId, IReadOnlyList<ApprovedSetItem> Items)> _byUse = new();
    private int _items;

    /// <summary>How many bindings are kept now.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items;
            }
        }
    }

    internal bool TryGet(int setId, out IReadOnlyList<ApprovedSetItem> items)
    {
        lock (_gate)
        {
            if (_sets.TryGetValue(setId, out var known))
            {
                _byUse.Remove(known);
                _byUse.AddFirst(known);
                items = known.Value.Items;
                return true;
            }
        }

        items = [];
        return false;
    }

    internal void Add(int setId, IReadOnlyList<ApprovedSetItem> items)
    {
        var size = SizeOf(items);
        lock (_gate)
        {
            if (size > maxItems || _sets.ContainsKey(setId))
            {
                return;
            }

            while (_items + size > maxItems && _byUse.Last is { } oldest)
            {
                _byUse.RemoveLast();
                _sets.Remove(oldest.Value.SetId);
                _items -= SizeOf(oldest.Value.Items);
            }

            _sets[setId] = _byUse.AddFirst((setId, items));
            _items += size;
        }
    }

    /// <remarks>An empty set counts too: it takes a place.</remarks>
    private static int SizeOf(IReadOnlyList<ApprovedSetItem> items) => items.Count + 1;
}
