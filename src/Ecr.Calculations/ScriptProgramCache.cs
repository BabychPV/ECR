using System.Collections.Concurrent;
using System.Globalization;
using Ecr.Scripting;

namespace Ecr.Calculations;

/// <summary>
/// Кеш скомпільованих скриптів (MS, план §4.4): ключ — версія методології, хеш її тексту й підпис бібліотек,
/// з якими компілювали. Singleton: компіляція одного тексту потрібна раз на процес, а не на прив'язку.
/// </summary>
/// <remarks>
/// ⚠ Місткість обмежена (<see cref="Capacity"/>). ✎ CALC-ENGINE-PERF 18.12 (крок 8): 256 → 4096 і витіснення найдавніше
/// вжитих (LRU) замість повного очищення — хвиля з тисячі різних методологій більше не перекомпільовує все щоразу, як кеш
/// переповнився. При переповненні витісняється чверть найдавніших записів одним проходом (рідкісна подія, не на кожне
/// звернення). Стан версії не кешується — лише чисте перетворення «текст + бібліотеки → програма», тому застарілого запису
/// бути не може: інший текст дає інший хеш, а інша редакція бібліотеки — інший підпис.
/// </remarks>
public sealed class ScriptProgramCache
{
    /// <summary>Скільки програм тримає кеш.</summary>
    public const int Capacity = 4096;

    private readonly ConcurrentDictionary<string, Entry> _items = new(StringComparer.Ordinal);
    private readonly object _evictGate = new();
    private long _clock;

    /// <summary>Скільки програм у кеші зараз.</summary>
    public int Count => _items.Count;

    /// <summary>Ключ запису кешу.</summary>
    /// <param name="versionId">Версія методології.</param>
    /// <param name="hash">Хеш тексту.</param>
    /// <param name="librariesSignature">Підпис бібліотек (код:версія:хеш через кому); порожній — імпортів немає.</param>
    public static string Key(int versionId, byte[] hash, string librariesSignature)
    {
        ArgumentNullException.ThrowIfNull(hash);
        ArgumentNullException.ThrowIfNull(librariesSignature);

        return string.Create(CultureInfo.InvariantCulture, $"{versionId}|{Convert.ToHexString(hash)}|{librariesSignature}");
    }

    /// <summary>Чи є запис із цим ключем (без позначки вжитку).</summary>
    /// <param name="key">Ключ.</param>
    public bool Contains(string key) => _items.ContainsKey(key);

    /// <summary>Повертає програму з кешу або компілює й кладе її.</summary>
    /// <param name="key">Ключ.</param>
    /// <param name="compile">Компіляція; викликається лише за відсутності запису.</param>
    public CompiledScript GetOrAdd(string key, Func<CompiledScript> compile)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(compile);

        if (_items.TryGetValue(key, out var found))
        {
            found.Touch(Interlocked.Increment(ref _clock));
            return found.Script;
        }

        var compiled = compile();
        if (_items.Count >= Capacity)
        {
            EvictOldest();
        }

        _items[key] = new Entry(compiled, Interlocked.Increment(ref _clock));
        return compiled;
    }

    private void EvictOldest()
    {
        lock (_evictGate)
        {
            if (_items.Count < Capacity)
            {
                return;
            }

            foreach (var key in _items
                         .OrderBy(p => p.Value.LastUsed)
                         .Take(Math.Max(1, Capacity / 4))
                         .Select(p => p.Key)
                         .ToList())
            {
                _items.TryRemove(key, out _);
            }
        }
    }

    private sealed class Entry(CompiledScript script, long used)
    {
        private long _lastUsed = used;

        public CompiledScript Script { get; } = script;

        public long LastUsed => Volatile.Read(ref _lastUsed);

        public void Touch(long now) => Volatile.Write(ref _lastUsed, now);
    }
}
