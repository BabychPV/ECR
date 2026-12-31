using System.Collections.Concurrent;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;

namespace Ecr.Calculations;

/// <summary>
/// PSS-08: прочитане фазою методологій ОДНОГО виклику <see cref="CalculationOrchestrator"/> (документ × період) —
/// екземпляри таблиць, ключі рядків і зрізи комірок, спільні для всіх прив'язок і паралельних гілок.
/// </summary>
/// <remarks>
/// ⛔ Чому це безпечно. Між першим і останнім читанням фаза методологій у <c>doc.CellValue</c> не пише нічого:
/// <see cref="CalculationOutputWriter"/> пише лише <c>calc.*</c> (D-69), фаза формул цього періоду вже завершилась, а
/// лок документа тримає задача. Результати інших методологій ЦЬОГО прогону (колонки <c>Calculated</c>, MS §13.9 —
/// «B читає числа A») тут НЕ кешуються: їх читає <see cref="ScriptRuntime"/> з <c>calc.CalculationResult</c> у пізнішій
/// пачці, після запису A.
/// <para>
/// ⛔ Межі життя. Кеш створюється на ОДИН виклик <c>RunAsync</c> і з ним зникає — не на <c>CalculationRunId</c>: задача
/// кличе той самий прогін для кожного документа × періоду, а між викликами пише формули наступного періоду, і зріз
/// перегляду місячних колонок (<c>MonthRoutedCellStore</c>) збирається з кількох періодів. Ключ — екземпляр і період,
/// з яким читали, тож зріз однієї таблиці не віддається іншій.
/// </para>
/// <para>
/// ⚠ Пам'ять. Утримується не більше <see cref="MaxRetainedCells"/> комірок (зрізи й доповнені дефолтами зрізи разом);
/// прочитане понад бюджет віддається викликачу, але не запам'ятовується — наступна прив'язка читає сама, як до PSS-08.
/// Типовий бюджет — <c>MaxParallelism × MaxInputCellsPerBinding</c>: стільки ж могли одночасно тримати паралельні гілки
/// й раніше.
/// </para>
/// <para>
/// ⚠ Потоки. Завантаження виконує ПЕРШИЙ викликач власними сховищами (свій scope і <c>DbContext</c>, Q-249); інші гілки
/// лише чекають його <see cref="Task"/> і контекстів чужого scope не торкаються. Невдале читання з кешу прибирається.
/// Віддані колекції спільні між гілками — споживачі їх лише читають.
/// </para>
/// </remarks>
internal sealed class MethodologyPhaseReadCache(long maxRetainedCells)
{
    private readonly ConcurrentDictionary<long, Lazy<Task<TableInstanceRef>>> _instances = new();
    private readonly ConcurrentDictionary<(long Instance, int Period), Lazy<Task<IReadOnlyDictionary<string, long>>>> _rowIds = new();
    private readonly ConcurrentDictionary<(long Instance, int Period), Lazy<Task<IReadOnlyList<CellRecord>>>> _slices = new();
    private readonly ConcurrentDictionary<long, Lazy<Task<TableRead>>> _tables = new();
    private readonly ConcurrentDictionary<(long Document, int Period), Lazy<Task<IReadOnlyList<TableInstanceRef>>>> _documentInstances = new();
    private readonly ConcurrentDictionary<(long Document, int Period), Lazy<Task<IReadOnlySet<long>>>> _lateRows = new();
    private readonly ConcurrentDictionary<long, Lazy<Task<IReadOnlyDictionary<string, ExpressionValue>>>> _headers = new();

    // By document and period of the instances the call reads: one or a few entries, a line per late column.
    private readonly ConcurrentDictionary<(long Document, int Period), Lazy<Task<IReadOnlyList<Application.Security.LateColumnOfMonth>>>> _lateColumns = new();

    // ✎ calc-speedup-2 AC-6: зрізи пакета, що не вмістились у бюджет, — віддаються ПЕРШОМУ читачеві й забуваються
    // (без другого читання з бази і без утримання в кеші).
    private readonly ConcurrentDictionary<(long Instance, int Period), IReadOnlyList<CellRecord>> _handoff = new();

    // Зрізи, які кеш ПРИЙНЯВ у бюджет (а не лише тримає до перевірки): тільки вони не рахуються вдруге в TableRead.
    private readonly ConcurrentDictionary<(long Instance, int Period), int> _retainedSlices = new();
    private long _retainedCells;
    private long _peakHeldCells;
    private long _pendingCells;

    /// <summary>Найбільше комірок, які кеш утримує (≥ 0).</summary>
    public long MaxRetainedCells { get; } = Math.Max(0, maxRetainedCells);

    /// <summary>Скільки комірок утримано зараз.</summary>
    public long RetainedCells => Interlocked.Read(ref _retainedCells);

    /// <summary>
    /// ✎ calc-speedup-2 AC-6: найбільше комірок, що одночасно були в пам'яті через пакет: утримані + ті, що чекають
    /// читача, + щойно прочитана порція ДО перевірки бюджету (<see cref="NoteBatch"/>).
    /// </summary>
    public long PeakHeldCells => Interlocked.Read(ref _peakHeldCells);

    /// <summary>✎ calc-speedup-2 AC-6: комірки зрізів пакета понад бюджет, які ще не забрав читач.</summary>
    public long PendingCells => Interlocked.Read(ref _pendingCells);

    /// <summary>✎ calc-speedup-2 AC-6: скільки комірок ще вміститься в бюджет (зрізи, що чекають читача, теж у пам'яті).</summary>
    internal long RemainingCells => Math.Max(0, MaxRetainedCells - RetainedCells - PendingCells);

    /// <summary>Порція пакета прочитана і вся в пам'яті — до того, як бюджет вирішить, що з неї утримати.</summary>
    internal void NoteBatch(long cells)
    {
        var held = RetainedCells + PendingCells + cells;
        long seen;
        while ((seen = Interlocked.Read(ref _peakHeldCells)) < held
               && Interlocked.CompareExchange(ref _peakHeldCells, held, seen) != seen)
        {
        }
    }

    /// <summary>Типовий бюджет для лімітів прогону.</summary>
    /// <param name="limits">Ліміти прогону.</param>
    public static MethodologyPhaseReadCache For(CalculationLimits limits)
        => new((long)limits.MaxParallelism * limits.MaxInputCellsPerBinding);

    /// <summary>Екземпляр таблиці (незмінний за прогін: документ, період, таблиця, версія шаблону).</summary>
    internal Task<TableInstanceRef> InstanceAsync(long tableInstanceId, Func<Task<TableInstanceRef>> load)
        => GetAsync(_instances, tableInstanceId, load, static _ => 0);

    /// <summary>Ключ рядка → <c>TableRow.Id</c> екземпляра за періодом, з яким читають.</summary>
    internal Task<IReadOnlyDictionary<string, long>> RowIdsAsync(
        long tableInstanceId, PeriodKey period, Func<Task<IReadOnlyDictionary<string, long>>> load)
        => GetAsync(_rowIds, (tableInstanceId, period.Value), () => LoadCanonicalRowsAsync(load), static _ => 0);

    /// <summary>
    /// ✎ MED-1: ключі рядків, прочитані пакетом ДО зрізів (<see cref="MethodologyResolver.PrefetchSlicesAsync"/>): рядок,
    /// доданий між двома читаннями, не з'явиться без своїх комірок.
    /// </summary>
    internal void SeedRowIds(long tableInstanceId, PeriodKey period, IReadOnlyDictionary<string, long> rowIds)
        => _rowIds.TryAdd(
            (tableInstanceId, period.Value),
            new Lazy<Task<IReadOnlyDictionary<string, long>>>(Task.FromResult<IReadOnlyDictionary<string, long>>(Canonical(rowIds))));

    /// <summary>
    /// ✎ LOW-2: один порядок для пакетного й поодинокого читання — рядки за <c>Id</c>, комірки за (рядок, колонка);
    /// запити сховища порядку не мають, тож без цього він залежав би від плану.
    /// </summary>
    private static Dictionary<string, long> Canonical(IReadOnlyDictionary<string, long> rowIds)
        => rowIds.OrderBy(r => r.Value).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);

    private static List<CellRecord> Canonical(IReadOnlyList<CellRecord> slice)
        => [.. slice.OrderBy(c => c.Address.TableRowId).ThenBy(c => c.Address.ColumnDefId)];

    /// <summary>Зріз комірок екземпляра як є у сховищі (без дефолтів колонок).</summary>
    internal Task<IReadOnlyList<CellRecord>> SliceAsync(
        long tableInstanceId, PeriodKey period, Func<Task<IReadOnlyList<CellRecord>>> load)
        => GetAsync(
            _slices,
            (tableInstanceId, period.Value),
            () => _handoff.TryRemove((tableInstanceId, period.Value), out var handed)
                ? Task.FromResult(Taken(handed))
                : LoadCanonicalAsync(load),
            static s => s.Count,
            s => _retainedSlices[(tableInstanceId, period.Value)] = s.Count);

    /// <summary>
    /// ✎ calc-speedup-2 (P3a, B3): кладе в кеш зріз, уже прочитаний пакетом (<see cref="MethodologyResolver.PrefetchSlicesAsync"/>),
    /// — той самий запис, що дав би <see cref="SliceAsync"/> з поодиноким читанням.
    /// </summary>
    /// <remarks>
    /// ✎ AC-6: у межах бюджету — утримується, як прочитане самою прив'язкою; понад бюджет — НЕ утримується, а чекає
    /// першого читача (<see cref="SliceAsync"/> бере його замість походу в базу, далі — звичайне правило бюджету). Так
    /// зріз пакета не читається вдруге, а утримане кешем не перевищує <see cref="MaxRetainedCells"/>.
    /// </remarks>
    /// <returns><c>false</c> — запис уже є (його не чіпаємо).</returns>
    internal bool TrySeedSlice(long tableInstanceId, PeriodKey period, IReadOnlyList<CellRecord> slice)
    {
        ArgumentNullException.ThrowIfNull(slice);
        slice = Canonical(slice);
        var key = (tableInstanceId, period.Value);
        if (_slices.ContainsKey(key) || _handoff.ContainsKey(key))
        {
            return false;
        }

        if (slice.Count > 0 && Interlocked.Add(ref _retainedCells, slice.Count) > MaxRetainedCells)
        {
            Interlocked.Add(ref _retainedCells, -slice.Count);
            if (!_handoff.TryAdd(key, slice))
            {
                return false;
            }

            Interlocked.Add(ref _pendingCells, slice.Count);
            return true;
        }

        if (_slices.TryAdd(key, new Lazy<Task<IReadOnlyList<CellRecord>>>(Task.FromResult(slice))))
        {
            _retainedSlices[key] = slice.Count;
            return true;
        }

        Interlocked.Add(ref _retainedCells, -slice.Count);
        return false;
    }

    /// <summary>
    /// Екземпляр, рядки й зріз, доповнений дефолтами колонок (<see cref="MethodologyResolver.ReadTableAsync"/>), —
    /// за періодом самого екземпляра.
    /// </summary>
    internal Task<TableRead> TableAsync(long tableInstanceId, Func<Task<TableRead>> load)
        => GetAsync(_tables, tableInstanceId, load, ExtraCells);

    /// <summary>Екземпляри таблиць документа за період (таблиці-псевдоніми скриптів, аркуш модуля «місяці в колонках»).</summary>
    internal Task<IReadOnlyList<TableInstanceRef>> DocumentInstancesAsync(
        long documentId, PeriodKey period, Func<Task<IReadOnlyList<TableInstanceRef>>> load)
        => GetAsync(_documentInstances, (documentId, period.Value), load, static _ => 0);

    /// <summary>The filled fields of the header of a document: asked once in a run, however many methodologies read it.</summary>
    internal Task<IReadOnlyDictionary<string, ExpressionValue>> HeaderAsync(
        long documentId, Func<Task<IReadOnlyDictionary<string, ExpressionValue>>> load)
        => GetAsync(_headers, documentId, load, static _ => 0);

    /// <summary>The rows added after the approval of their sheet, of all tables of the month: asked once in a run.</summary>
    internal Task<IReadOnlySet<long>> LateRowsAsync(long documentId, PeriodKey period, Func<Task<IReadOnlySet<long>>> load)
        => GetAsync(_lateRows, (documentId, period.Value), load, static _ => 0);

    /// <summary>Columns added to the document after a month was approved.</summary>
    internal Task<IReadOnlyList<Application.Security.LateColumnOfMonth>> LateColumnsAsync(
        long documentId, PeriodKey period, Func<Task<IReadOnlyList<Application.Security.LateColumnOfMonth>>> load)
        => GetAsync(_lateColumns, (documentId, period.Value), load, static _ => 0);

    private async Task<T> GetAsync<TKey, T>(
        ConcurrentDictionary<TKey, Lazy<Task<T>>> map, TKey key, Func<Task<T>> load, Func<T, int> cellsOf, Action<T>? retained = null)
        where TKey : notnull
    {
        var mine = new Lazy<Task<T>>(load, LazyThreadSafetyMode.ExecutionAndPublication);
        var entry = map.GetOrAdd(key, mine);
        if (!ReferenceEquals(entry, mine))
        {
            return await entry.Value.ConfigureAwait(false);
        }

        T value;
        try
        {
            value = await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            // Невдача (скасування, тайм-аут) не кешується: інакше вона дісталась би й прив'язці, що прийде пізніше.
            map.TryRemove(KeyValuePair.Create(key, entry));
            throw;
        }

        var cells = cellsOf(value);
        if (cells > 0 && Interlocked.Add(ref _retainedCells, cells) > MaxRetainedCells)
        {
            // Понад бюджет — віддаємо, але не тримаємо (ті, хто вже чекав цей запис, отримують те саме значення).
            Interlocked.Add(ref _retainedCells, -cells);
            map.TryRemove(KeyValuePair.Create(key, entry));
        }
        else
        {
            retained?.Invoke(value);
        }

        return value;
    }

    private static async Task<IReadOnlyDictionary<string, long>> LoadCanonicalRowsAsync(
        Func<Task<IReadOnlyDictionary<string, long>>> load)
        => Canonical(await load().ConfigureAwait(false));

    private static async Task<IReadOnlyList<CellRecord>> LoadCanonicalAsync(Func<Task<IReadOnlyList<CellRecord>>> load)
        => Canonical(await load().ConfigureAwait(false));

    /// <summary>Зріз пакета понад бюджет забрано читачем — більше не «в очікуванні».</summary>
    private IReadOnlyList<CellRecord> Taken(IReadOnlyList<CellRecord> handed)
    {
        Interlocked.Add(ref _pendingCells, -handed.Count);
        return handed;
    }

    /// <summary>
    /// ✎ calc-speedup-2 AC-6: утримання зрізу з дефолтами рахується ПОНАД сирий зріз, уже утриманий у <c>_slices</c>
    /// (ті самі комірки не рахуються двічі); сирого в кеші немає — рахується весь.
    /// </summary>
    private int ExtraCells(TableRead table)
        => Math.Max(
            0,
            table.Slice.Count - _retainedSlices.GetValueOrDefault((table.Instance.TableInstanceId, table.Period.Value)));
}
