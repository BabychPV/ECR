namespace Ecr.Application.Ports;

/// <summary>
/// ✎ perf-live-doc96: пам'ять ОДНОГО пакетного запиту лише на читання (<c>GET …/submission-targets/compact</c>) — те, що однакове для
/// всіх аркушів пакета (токен чинності відбитка документа-джерела), читається з бази раз на пакет, а не на кожен аркуш.
/// </summary>
/// <remarks>
/// ⛔ Лише для запиту, що НІЧОГО не пише між аркушами: пакет еквівалентний окремим запитам, зробленим у ту саму мить. Чужий
/// запис під час пакета видно наступному запиту — так само, як і між двома окремими запитами. Поза областю
/// (<see cref="Current"/> = <c>null</c>) усі місця йдуть старим шляхом побітно.
/// ⚠ Не потокобезпечна: аркуші пакета обробляються послідовно (один <c>DbContext</c>).
/// </remarks>
public sealed class ReadBatchMemo
{
    private static readonly AsyncLocal<ReadBatchMemo?> Ambient = new();

    private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal);

    /// <summary>Пам'ять поточного пакета; <c>null</c> — поза пакетом.</summary>
    public static ReadBatchMemo? Current => Ambient.Value;

    /// <summary>Скільки значень узято з пам'яті (для тестів).</summary>
    public int Hits { get; private set; }

    /// <summary>Відкриває пам'ять пакета для поточного потоку виконання.</summary>
    /// <returns>Область: <c>Dispose</c> повертає попередню.</returns>
    public static IDisposable Begin()
    {
        var previous = Ambient.Value;
        Ambient.Value = new ReadBatchMemo();
        return new Scope(previous);
    }

    /// <summary>Значення з пам'яті пакета або прочитане <paramref name="factory"/> (один раз на ключ).</summary>
    /// <typeparam name="T">Тип значення (незмінне).</typeparam>
    /// <param name="key">Ключ: усе, від чого значення залежить.</param>
    /// <param name="factory">Як прочитати, якщо в пам'яті немає.</param>
    public async Task<T> GetOrAddAsync<T>(string key, Func<Task<T>> factory)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);

        if (_values.TryGetValue(key, out var known))
        {
            Hits++;
            return (T)known;
        }

        var value = await factory().ConfigureAwait(false);
        _values[key] = value;
        return value;
    }

    private sealed class Scope(ReadBatchMemo? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Ambient.Value = previous;
        }
    }
}
