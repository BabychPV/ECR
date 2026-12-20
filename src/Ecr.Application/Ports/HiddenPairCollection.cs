namespace Ecr.Application.Ports;

/// <summary>
/// Pairs "key, Id" of what is hidden from the reader, grouped by key (document or project): documents with IDENTICAL bounds share
/// one list of Ids.
/// </summary>
/// <remarks>
/// ⚠ b25: a participant sees a few columns, while tens of thousands are hidden from them per document; a flat list of pairs for every document
/// of the list would cost megabytes per request. For the consumer — the same list of pairs.
/// </remarks>
/// <typeparam name="TKey">Pair key.</typeparam>
public sealed class HiddenPairCollection<TKey> : IReadOnlyCollection<(TKey Key, int Id)>
    where TKey : notnull
{
    private readonly (TKey Key, IReadOnlyList<int> Ids)[] _groups;

    /// <summary>Creates pairs; keys without any Id are dropped.</summary>
    /// <param name="groups">Key and its Ids.</param>
    public HiddenPairCollection(IEnumerable<(TKey Key, IReadOnlyList<int> Ids)> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        _groups = [.. groups.Where(g => g.Ids.Count > 0)];
        Count = _groups.Sum(g => g.Ids.Count);
    }

    /// <summary>Groups: key and a non-empty list of Ids.</summary>
    public IReadOnlyList<(TKey Key, IReadOnlyList<int> Ids)> Groups => _groups;

    /// <inheritdoc />
    public int Count { get; }

    /// <inheritdoc />
    public IEnumerator<(TKey Key, int Id)> GetEnumerator()
        => _groups.SelectMany(g => g.Ids.Select(id => (g.Key, id))).GetEnumerator();

    /// <inheritdoc />
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Keys of the hidden pairs.</summary>
public static class HiddenPairKeys
{
    /// <summary>Distinct keys of a list of pairs (without walking every pair when they are grouped).</summary>
    /// <typeparam name="TKey">Pair key.</typeparam>
    /// <param name="pairs">Pairs; <c>null</c> = empty.</param>
    public static IEnumerable<TKey> Of<TKey>(IReadOnlyCollection<(TKey Key, int Id)>? pairs)
        where TKey : notnull
        => pairs is HiddenPairCollection<TKey> grouped
            ? grouped.Groups.Select(g => g.Key)
            : (pairs ?? []).Select(p => p.Key).Distinct();
}
