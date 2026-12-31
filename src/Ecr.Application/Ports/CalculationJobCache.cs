using System.Collections.Concurrent;
using System.Globalization;
using Ecr.Application.Registries;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ DESIGN-calc-speedup (Lane 1: P1, P2-fix, P4): cache of ONE run of a recalculation job — metadata and constants that do not
/// depend on the period or the row are read from the database once per job, not per binding × period.
/// </summary>
/// <remarks>
/// ⛔ Never per process: the cache lives exactly as long as the job runs (<see cref="Begin()"/> … <c>Dispose</c>), and
/// бачить його лише потік цього виконання (<see cref="AsyncLocal{T}"/> тече в паралельні гілки оркестратора, бо
/// <c>Parallel.ForEachAsync</c> переносить контекст виконання). Поза задачею (<see cref="Current"/> = <c>null</c>) модулі
/// йдуть старим шляхом — побітно як до цього кроку.
///
/// ⚠ Thread-safe: the batch's branches run in parallel. The branch that arrives first loads with its own loader (own
/// scope, <c>Q-249</c>); values are immutable. A failed load is removed from the cache — the next binding tries again.
///
/// ⚠ "As of" registries: the snapshot-source key contains the moment <c>RegistryAsOfUtc</c>, so runs with different moments
/// are not mixed (the "one moment per run" check stays in the orchestrator).
/// </remarks>
public sealed class CalculationJobCache : IDisposable
{
    private static readonly AsyncLocal<CalculationJobCache?> Ambient = new();

    private readonly ConcurrentDictionary<string, Lazy<Task<object?>>> _values = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<IRegistrySnapshotSource>>> _sources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<DatedRegistrySnapshots>> _dated = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<IRegistrySnapshot>> _snapshots = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _batchGate = new(1, 1);
    private readonly HashSet<int> _announced = [];
    private readonly Dictionary<int, IReadOnlyList<int>> _lookupRegistryIds = [];
    private readonly Dictionary<int, IReadOnlyDictionary<string, byte?>> _outputScales = [];
    private readonly Dictionary<int, IReadOnlyList<OutputColumnUnit>> _outputColumnUnits = [];
    private readonly Dictionary<int, string> _methodologyRevisions = [];
    private readonly Dictionary<string, int> _registryIdsByCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _revisionMethodologies = [];
    private int _revisionBatches;
    private int _lookupBatches;
    private int _scaleBatches;
    private int _sourceLoads;

    private long? _writesDocument;
    private long _foreignGeneration;
    private (bool Known, string? Setup) _setup;

    /// <summary>
    /// ✎ integ-recalc-stamp: whether THIS job may change the rows of document <paramref name="documentId"/>. A job that writes an unknown
    /// (<see cref="Begin()"/>) is assumed to - the data of such a document is read every time, as before.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <returns><c>false</c> - only for a document other than the job's single document.</returns>
    public bool MayWrite(long documentId) => _writesDocument is not { } own || own == documentId;

    /// <summary>The single document whose rows the job may change; <c>null</c> - any documents.</summary>
    public long? WritesDocument => _writesDocument;

    /// <summary>
    /// ✎ integ-recalc-stamp (review L #1354): the generation of data of OTHER documents (<see cref="MayWrite"/> = <c>false</c>) cached
    /// by the job; part of the key of such a cache. Grows when the job parks a covered one (<see cref="ForgetForeignData"/>).
    /// </summary>
    public long ForeignGeneration => Interlocked.Read(ref _foreignGeneration);

    /// <summary>
    /// Forgets the data of other documents read earlier by the job: the job has just taken over the work of a parked one (its reason -
    /// a new source write), so the next read fetches them again.
    /// </summary>
    public void ForgetForeignData() => Interlocked.Increment(ref _foreignGeneration);

    /// <summary>
    /// F429: everything kept was read under one setup (tables, bindings and published versions of the document). The months of a claim share the cache,
    /// and a binding or a version may come between two of them: a unit or a scale kept from before stores a wrong number that nothing marks.
    /// Asked at the start of a month, when nothing reads the cache.
    /// </summary>
    /// <param name="setup">Setup the month begins with; <c>null</c> - not known, and then nothing of the months before is trusted.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> - it was all forgotten; the next reads fetch it again.</returns>
    public async Task<bool> ForgetOtherSetupAsync(string? setup, CancellationToken ct)
    {
        var before = _setup;
        _setup = (true, setup);
        if (!before.Known || (setup is not null && setup == before.Setup))
        {
            return false;
        }

        await _batchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _values.Clear();
            _sources.Clear();
            _dated.Clear();
            _snapshots.Clear();
            _lookupRegistryIds.Clear();
            _outputScales.Clear();
            _outputColumnUnits.Clear();
            _methodologyRevisions.Clear();
            _revisionMethodologies.Clear();
            _registryIdsByCode.Clear();
        }
        finally
        {
            _batchGate.Release();
        }

        ForgetForeignData();
        return true;
    }

    /// <summary>Cache of the current job run; <c>null</c> = outside a job (old path).</summary>
    public static CalculationJobCache? Current => Ambient.Value;

    /// <summary>How many batch reads of lookup-column registries happened (ceiling: 1 per job per set of declared methodologies).</summary>
    public int LookupBatchCount => Volatile.Read(ref _lookupBatches);

    /// <summary>How many batch reads of output scales happened.</summary>
    public int ScaleBatchCount => Volatile.Read(ref _scaleBatches);

    /// <summary>How many registry snapshot sources were read from the database (one per registry set and moment).</summary>
    public int SourceLoadCount => Volatile.Read(ref _sourceLoads);

    /// <summary>Відкриває кеш задачі для поточного потоку виконання.</summary>
    /// <returns>Область: <c>Dispose</c> повертає попередній кеш (вкладені задачі — кожна зі своїм).</returns>
    public static Scope Begin() => Begin(writesDocument: null);

    /// <summary>
    /// ✎ integ-recalc-stamp: opens the cache of a job that writes only document <paramref name="writesDocument"/> (a document recalculation
    /// job); <c>null</c> - any documents (a project job, subjects).
    /// </summary>
    /// <param name="writesDocument">The single document whose rows the job may change.</param>
    /// <returns>Cache scope.</returns>
    public static Scope Begin(long? writesDocument)
    {
        var cache = new CalculationJobCache { _writesDocument = writesDocument };
        var previous = Ambient.Value;
        Ambient.Value = cache;
        return new Scope(cache, previous);
    }

    /// <summary>
    /// Declares the job's methodologies: the first batch read (lookup registries, scales) takes them all in one query.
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
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="loadBatch">Batch read: methodology → registries (absent from the dictionary = empty).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<int>> LookupRegistryIdsAsync(
        int methodologyId,
        Func<IReadOnlyCollection<int>, CancellationToken, Task<IReadOnlyDictionary<int, IReadOnlyList<int>>>> loadBatch,
        CancellationToken ct)
        => BatchedAsync(methodologyId, _lookupRegistryIds, loadBatch, [], () => Interlocked.Increment(ref _lookupBatches), ct);

    /// <summary>
    /// Масштаби колонок-приймачів виходів методології (<c>ListOutputScalesAsync</c>) — одним пакетом на всі оголошені
    /// методології задачі.
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="loadBatch">Batch read: methodology → (output code → scale).</param>
    /// <param name="ct">Cancellation token.</param>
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

    /// <summary>Columns in another unit than the result, one batch for all declared methodologies of the job.</summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="loadBatch">Batch read: methodology to its columns.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<OutputColumnUnit>> OutputColumnUnitsAsync(
        int methodologyId,
        Func<IReadOnlyCollection<int>, CancellationToken, Task<IReadOnlyDictionary<int, IReadOnlyList<OutputColumnUnit>>>> loadBatch,
        CancellationToken ct)
        => BatchedAsync(methodologyId, _outputColumnUnits, loadBatch, [], static () => { }, ct);

    /// <summary>
    /// perf-registry-definition-repeat-reads: ids of registries by code, each code read once per job. The methodologies of a job name the
    /// same few registries, but the list of registries is kept per methodology, so the same definitions were read again for each of them.
    /// Codes are compared without case and trailing spaces, as the database does. Only what was found is kept: a code without a
    /// registry is asked again, so a registry added while the job runs is not missing until its end.
    /// </summary>
    /// <param name="codes">Codes of registries.</param>
    /// <param name="load">Reads the definitions of the codes the job does not know yet.</param>
    /// <param name="ct">Cancellation token of the asking branch.</param>
    /// <returns>Asked code to id; a code without a registry is left out.</returns>
    public async Task<IReadOnlyDictionary<string, int>> RegistryIdsAsync(
        IReadOnlyCollection<string> codes,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyList<Domain.Entities.Configuration.RegistryDef>>> load,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);
        ArgumentNullException.ThrowIfNull(load);

        await _batchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var unknown = codes
                .Select(c => c.TrimEnd())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(c => !_registryIdsByCode.ContainsKey(c))
                .ToList();
            if (unknown.Count > 0)
            {
                // A failed read leaves nothing behind: the next branch asks again.
                var definitions = await load(unknown, ct).ConfigureAwait(false) ?? [];
                foreach (var code in unknown)
                {
                    if (definitions.FirstOrDefault(d => string.Equals(d.Code, code, StringComparison.OrdinalIgnoreCase)) is { } definition)
                    {
                        _registryIdsByCode[code] = definition.Id;
                    }
                }
            }

            var found = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var code in codes)
            {
                if (_registryIdsByCode.TryGetValue(code.TrimEnd(), out var id))
                {
                    found[code] = id;
                }
            }

            return found;
        }
        finally
        {
            _batchGate.Release();
        }
    }

    /// <summary>Batched revision reads made by this job (tests).</summary>
    public int RevisionBatchCount => Volatile.Read(ref _revisionBatches);

    /// <summary>
    /// #1359: revision of a methodology version, read in ONE batch for every version of all announced, not yet read
    /// methodologies plus <paramref name="versionId"/> — not one query per version.
    /// </summary>
    /// <param name="versionId">Methodology version.</param>
    /// <param name="loadBatch">Batch read: (announced methodologies, version) → version → revision.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The revision; empty when the version does not exist.</returns>
    public async Task<string> MethodologyRevisionAsync(
        int versionId,
        Func<IReadOnlyCollection<int>, int, CancellationToken, Task<IReadOnlyDictionary<int, string>>> loadBatch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loadBatch);

        await _batchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_methodologyRevisions.TryGetValue(versionId, out var known))
            {
                return known;
            }

            List<int> methodologies;
            lock (_announced)
            {
                methodologies = _announced.Where(id => !_revisionMethodologies.Contains(id)).Order().ToList();
            }

            Interlocked.Increment(ref _revisionBatches);
            var values = await loadBatch(methodologies, versionId, ct).ConfigureAwait(false);
            _revisionMethodologies.UnionWith(methodologies);
            foreach (var (id, revision) in values)
            {
                _methodologyRevisions[id] = revision;
            }

            return _methodologyRevisions[versionId] = values.TryGetValue(versionId, out var value) ? value : string.Empty;
        }
        finally
        {
            _batchGate.Release();
        }
    }

    /// <summary>
    /// PR5 AC-7: a configuration read (bindings, methodology versions, imports, readers, dependency edges) once per job when a
    /// job cache is open, otherwise straight from <paramref name="load"/>. A whole-document press is one job for all months:
    /// without this every month repeated the same reads. Only for data the job itself does not change.
    /// </summary>
    /// <typeparam name="T">Read-only value.</typeparam>
    /// <param name="key">Everything the value depends on.</param>
    /// <param name="load">The read.</param>
    /// <param name="ct">Cancellation token of the asking branch.</param>
    /// <returns>The value.</returns>
    public static Task<T> SharedReadAsync<T>(string key, Func<Task<T>> load, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(load);
        return Current is { } job ? job.GetOrAddAsync("shared-read:" + key, load, ct) : load();
    }

    /// <summary>Значення з кешу задачі або обчислене <paramref name="factory"/> (один раз на ключ).</summary>
    /// <typeparam name="T">Тип значення; незмінне або лише для читання.</typeparam>
    /// <param name="key">Ключ: усе, від чого значення залежить (версія, дата…).</param>
    /// <param name="factory">Як обчислити, якщо в кеші немає.</param>
    public async Task<T> GetOrAddAsync<T>(string key, Func<Task<T>> factory)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);

        var entry = _values.GetOrAdd(key, _ => new Lazy<Task<object?>>(async () => await factory().ConfigureAwait(false)));
        try
        {
            return (T)(await entry.Value.ConfigureAwait(false))!;
        }
        catch
        {
            _values.TryRemove(new KeyValuePair<string, Lazy<Task<object?>>>(key, entry));
            throw;
        }
    }

    /// <summary>
    /// ✎ debts-1216 (review #1284 LOW): the same, but every waiter waits with its OWN token. The shared load is started by
    /// the branch that arrived first, with its loader (its token and scope); if that branch is cancelled (or its scope is closed),
    /// the load fails by cancellation, and the other branches do not fail with it but repeat the load with their own loader.
    /// </summary>
    /// <typeparam name="T">Тип значення; незмінне або лише для читання.</typeparam>
    /// <param name="key">Ключ.</param>
    /// <param name="factory">Завантажувач цієї гілки.</param>
    /// <param name="ct">Токен цієї гілки: скасовує лише її очікування.</param>
    public async Task<T> GetOrAddAsync<T>(string key, Func<Task<T>> factory, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await GetOrAddAsync(key, factory).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < 2
                                       && ex is OperationCanceledException or ObjectDisposedException)
            {
                // Someone else's cancellation of the shared load: the entry is already removed — the next attempt loads with its own loader.
            }
        }
    }

    /// <summary>
    /// ✎ P2-fix: the registry snapshot for a business date is built in memory from the job's SOURCE (one DB read per registry set
    /// and moment), not by a separate read per date/run. <c>LoadAsync(ids, date, asOf)</c> ≡
    /// <c>LoadSourceAsync(ids, asOf).Build(date)</c> (<see cref="IRegistrySnapshotLoader"/>).
    /// </summary>
    /// <param name="registryDefIds">Registries (ordered, without repeats).</param>
    /// <param name="businessDate">Business date.</param>
    /// <param name="registryAsOfUtc">The run's <c>AS OF</c> moment.</param>
    /// <param name="loader">Loader of the asking branch.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IRegistrySnapshot> GetOrLoadSnapshotAsync(
        IReadOnlyList<int> registryDefIds,
        DateOnly businessDate,
        DateTime? registryAsOfUtc,
        IRegistrySnapshotLoader loader,
        CancellationToken ct)
    {
        var sourceKey = SourceKey(registryDefIds, registryAsOfUtc);
        var source = await GetOrLoadSourceCoreAsync(sourceKey, registryDefIds, registryAsOfUtc, loader, ct).ConfigureAwait(false);
        var key = sourceKey + "|" + businessDate.ToString("O", CultureInfo.InvariantCulture);
        return _snapshots.GetOrAdd(key, _ => new Lazy<IRegistrySnapshot>(() => source.Build(businessDate))).Value;
    }

    /// <summary>Source of "as of any date" snapshots (<c>registry as of</c>) — one per registry set and moment per job.</summary>
    /// <param name="registryDefIds">Registries (ordered, without repeats).</param>
    /// <param name="registryAsOfUtc">The run's <c>AS OF</c> moment.</param>
    /// <param name="loader">Loader of the asking branch.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<DatedRegistrySnapshots> GetOrLoadDatedAsync(
        IReadOnlyList<int> registryDefIds,
        DateTime? registryAsOfUtc,
        IRegistrySnapshotLoader loader,
        CancellationToken ct)
    {
        var key = SourceKey(registryDefIds, registryAsOfUtc);
        var source = await GetOrLoadSourceCoreAsync(key, registryDefIds, registryAsOfUtc, loader, ct).ConfigureAwait(false);
        return _dated.GetOrAdd(key, _ => new Lazy<DatedRegistrySnapshots>(() => new DatedRegistrySnapshots(source))).Value;
    }

    // ✎ hse400-direct-ref P2 (AC-8, decision): the project is not in the key — the registry snapshot is shared by all projects (and the substitution of
    // the B80 link composition before P4 picks the document in all projects, as before); DOCVALUE values are not cached here — they are read by
    // SourceDocumentReader with its own per-project cache (SourceDocumentCompositionCache, CacheScope "|p{id}").
    private static string SourceKey(IReadOnlyList<int> ids, DateTime? asOf)
        => string.Join(',', ids) + "|" + (asOf?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "-");

    private async Task<IRegistrySnapshotSource> GetOrLoadSourceCoreAsync(
        string key, IReadOnlyList<int> ids, DateTime? asOf, IRegistrySnapshotLoader loader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loader);

        var entry = _sources.GetOrAdd(
            key,
            _ => new Lazy<Task<IRegistrySnapshotSource>>(() =>
            {
                Interlocked.Increment(ref _sourceLoads);
                return loader.LoadSourceAsync(ids, asOf, ct);
            }));
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            _sources.TryRemove(new KeyValuePair<string, Lazy<Task<IRegistrySnapshotSource>>>(key, entry));
            throw;
        }
    }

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

            // All declared, not yet read methodologies + the one being asked (an undeclared one too, so there is no second read).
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

        /// <summary>Cache of this scope.</summary>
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
