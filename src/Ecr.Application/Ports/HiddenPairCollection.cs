namespace Ecr.Application.Ports;

/// <summary>
/// Пари «ключ, Id» схованого від читача, згруповані за ключем (документ чи проєкт): документи з ОДНАКОВИМИ межами ділять
/// один перелік Id.
/// </summary>
/// <remarks>
/// ⚠ b25: учасник бачить кілька колонок, а схованого йому — десятки тисяч на документ; плаский список пар на кожен документ
/// переліку коштував би мегабайтів на запит. Для споживача — той самий перелік пар.
/// </remarks>
/// <typeparam name="TKey">Ключ пари.</typeparam>
public sealed class HiddenPairCollection<TKey> : IReadOnlyCollection<(TKey Key, int Id)>
    where TKey : notnull
{
    private readonly (TKey Key, IReadOnlyList<int> Ids)[] _groups;

    /// <summary>Створює пари; ключі без жодного Id відкидаються.</summary>
    /// <param name="groups">Ключ і його Id.</param>
    public HiddenPairCollection(IEnumerable<(TKey Key, IReadOnlyList<int> Ids)> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        _groups = [.. groups.Where(g => g.Ids.Count > 0)];
        Count = _groups.Sum(g => g.Ids.Count);
    }

    /// <summary>Групи: ключ і непорожній перелік Id.</summary>
    public IReadOnlyList<(TKey Key, IReadOnlyList<int> Ids)> Groups => _groups;

    /// <inheritdoc />
    public int Count { get; }

    /// <inheritdoc />
    public IEnumerator<(TKey Key, int Id)> GetEnumerator()
        => _groups.SelectMany(g => g.Ids.Select(id => (g.Key, id))).GetEnumerator();

    /// <inheritdoc />
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Ключі пар схованого.</summary>
public static class HiddenPairKeys
{
    /// <summary>Різні ключі переліку пар (без обходу кожної пари, коли вони згруповані).</summary>
    /// <typeparam name="TKey">Ключ пари.</typeparam>
    /// <param name="pairs">Пари; <c>null</c> — порожньо.</param>
    public static IEnumerable<TKey> Of<TKey>(IReadOnlyCollection<(TKey Key, int Id)>? pairs)
        where TKey : notnull
        => pairs is HiddenPairCollection<TKey> grouped
            ? grouped.Groups.Select(g => g.Key)
            : (pairs ?? []).Select(p => p.Key).Distinct();
}
