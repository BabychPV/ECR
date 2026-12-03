// src/Ecr.Application/Common/BoundedCache.cs
using System.Collections.Concurrent;

namespace Ecr.Application.Common;

/// <summary>
/// b30: кеш за ключем із СУВОРОЮ межею розміру для кешів, що живуть увесь процес (розбір формул, факти скриптів, згадки
/// формул). Читання без блокування; вставка під замком: коли кеш повний — скидається цілком і лише тоді додається запис, тож
/// <see cref="Count"/> ніколи не перевищує <c>maxEntries</c> (доти перевірка <c>Count</c> і вставка йшли без замка, і
/// паралельні потоки обганяли межу).
/// </summary>
/// <typeparam name="TKey">Ключ.</typeparam>
/// <typeparam name="TValue">Значення.</typeparam>
public sealed class BoundedCache<TKey, TValue>
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, TValue> _entries = new();
    private readonly object _gate = new();
    private readonly int _maxEntries;
    private long _evictions;

    /// <summary>Створює кеш.</summary>
    /// <param name="maxEntries">Межа записів (≥ 1).</param>
    public BoundedCache(int maxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _maxEntries = maxEntries;
    }

    /// <summary>Скільки записів тримає зараз.</summary>
    public int Count => _entries.Count;

    /// <summary>Скільки разів кеш скидався через межу.</summary>
    public long Evictions => Interlocked.Read(ref _evictions);

    /// <summary>Читає запис без блокування.</summary>
    /// <param name="key">Ключ.</param>
    /// <param name="value">Значення.</param>
    /// <returns><c>true</c> — запис є.</returns>
    public bool TryGetValue(TKey key, out TValue value)
    {
        if (_entries.TryGetValue(key, out var found))
        {
            value = found;
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>Кладе запис; повний кеш спершу скидається цілком.</summary>
    /// <param name="key">Ключ.</param>
    /// <param name="value">Значення.</param>
    public void Set(TKey key, TValue value)
    {
        lock (_gate)
        {
            if (!_entries.ContainsKey(key) && _entries.Count >= _maxEntries)
            {
                _entries.Clear();
                _evictions++;
            }

            _entries[key] = value;
        }
    }

    /// <summary>Скидає все (для тестів).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }
}
