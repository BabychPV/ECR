namespace Ecr.Application.Ports;

/// <summary>
/// ✎ DESIGN-calc-speedup (Lane 1: P1, P2-fix, P4): кеш ОДНОГО виконання задачі перерахунку — метадані й константи, які не
/// залежать ні від періоду, ні від рядка, читаються з бази раз на задачу, а не на кожну прив'язку × період.
/// </summary>
/// <remarks>
/// ⛔ Ніколи не на процес: кеш живе рівно стільки, скільки виконання задачі (<see cref="Begin"/> … <c>Dispose</c>), і
/// бачить його лише потік цього виконання (<see cref="AsyncLocal{T}"/> тече в паралельні гілки оркестратора, бо
/// <c>Parallel.ForEachAsync</c> переносить контекст виконання). Поза задачею (<see cref="Current"/> = <c>null</c>) модулі
/// йдуть старим шляхом — побітно як до цього кроку.
///
/// ⚠ Потокобезпечний: гілки пакета йдуть паралельно. Завантажує гілка, що прийшла першою, своїм завантажувачем (власний
/// scope, <c>Q-249</c>); значення незмінні. Невдале завантаження з кешу прибирається — наступна прив'язка спробує знову.
/// </remarks>
public sealed class CalculationJobCache : IDisposable
{
    private static readonly AsyncLocal<CalculationJobCache?> Ambient = new();

    private readonly SemaphoreSlim _batchGate = new(1, 1);
    private readonly HashSet<int> _announced = [];
    private readonly Dictionary<int, IReadOnlyList<int>> _lookupRegistryIds = [];
    private readonly Dictionary<int, IReadOnlyDictionary<string, byte?>> _outputScales = [];
    private int _lookupBatches;
    private int _scaleBatches;

    /// <summary>Кеш поточного виконання задачі; <c>null</c> — поза задачею (старий шлях).</summary>
    public static CalculationJobCache? Current => Ambient.Value;

    /// <summary>Скільки пакетних читань довідників lookup-колонок (стеля — 1 на задачу на набір оголошених методологій).</summary>
    public int LookupBatchCount => Volatile.Read(ref _lookupBatches);

    /// <summary>Скільки пакетних читань масштабів виходів.</summary>
    public int ScaleBatchCount => Volatile.Read(ref _scaleBatches);

    /// <summary>Відкриває кеш задачі для поточного потоку виконання.</summary>
    /// <returns>Область: <c>Dispose</c> повертає попередній кеш (вкладені задачі — кожна зі своїм).</returns>
    public static Scope Begin()
    {
        var cache = new CalculationJobCache();
        var previous = Ambient.Value;
        Ambient.Value = cache;
        return new Scope(cache, previous);
    }

    /// <summary>
    /// Оголошує методології задачі: перше пакетне читання (lookup-довідники, масштаби) бере їх усі одним запитом.
    /// </summary>
    /// <param name="methodologyIds">Методології прив'язок задачі.</param>
    public void Announce(IEnumerable<int> methodologyIds)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        lock (_announced)
        {
            _announced.UnionWith(methodologyIds);
        }
    }

    /// <summary>
    /// Довідники lookup-колонок таблиць, до яких прив'язана методологія (<c>ListLookupRegistryIdsAsync</c>), — одним пакетом
    /// на всі оголошені методології задачі.
    /// </summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="loadBatch">Пакетне читання: методологія → довідники (відсутня в словнику — порожньо).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<int>> LookupRegistryIdsAsync(
        int methodologyId,
        Func<IReadOnlyCollection<int>, CancellationToken, Task<IReadOnlyDictionary<int, IReadOnlyList<int>>>> loadBatch,
        CancellationToken ct)
        => BatchedAsync(methodologyId, _lookupRegistryIds, loadBatch, [], () => Interlocked.Increment(ref _lookupBatches), ct);

    /// <summary>
    /// Масштаби колонок-приймачів виходів методології (<c>ListOutputScalesAsync</c>) — одним пакетом на всі оголошені
    /// методології задачі.
    /// </summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="loadBatch">Пакетне читання: методологія → (код виходу → масштаб).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<string, byte?>> OutputScalesAsync(
        int methodologyId,
        Func<IReadOnlyCollection<int>, CancellationToken, Task<IReadOnlyDictionary<int, IReadOnlyDictionary<string, byte?>>>> loadBatch,
        CancellationToken ct)
        => BatchedAsync(
            methodologyId,
            _outputScales,
            loadBatch,
            new Dictionary<string, byte?>(StringComparer.OrdinalIgnoreCase),
            () => Interlocked.Increment(ref _scaleBatches),
            ct);

    private async Task<TValue> BatchedAsync<TValue>(
        int methodologyId,
        Dictionary<int, TValue> loaded,
        Func<IReadOnlyCollection<int>, CancellationToken, Task<IReadOnlyDictionary<int, TValue>>> loadBatch,
        TValue empty,
        Action countBatch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loadBatch);

        await _batchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (loaded.TryGetValue(methodologyId, out var known))
            {
                return known;
            }

            // Усі оголошені, ще не прочитані методології + та, яку питають (неоголошена — теж, щоб не було другого читання).
            var batch = new SortedSet<int> { methodologyId };
            lock (_announced)
            {
                batch.UnionWith(_announced.Where(id => !loaded.ContainsKey(id)));
            }

            countBatch();
            var values = await loadBatch(batch, ct).ConfigureAwait(false);
            foreach (var id in batch)
            {
                loaded[id] = values.TryGetValue(id, out var value) ? value : empty;
            }

            return loaded[methodologyId];
        }
        finally
        {
            _batchGate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _batchGate.Dispose();

    /// <summary>Область кешу задачі; <c>Dispose</c> повертає попередній кеш потоку.</summary>
    public sealed class Scope : IDisposable
    {
        private readonly CalculationJobCache? _previous;
        private bool _disposed;

        internal Scope(CalculationJobCache cache, CalculationJobCache? previous)
        {
            Cache = cache;
            _previous = previous;
        }

        /// <summary>Кеш цієї області.</summary>
        public CalculationJobCache Cache { get; }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Ambient.Value = _previous;
            Cache.Dispose();
        }
    }
}
