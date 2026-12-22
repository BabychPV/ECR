// src/Ecr.Application/Documents/CalculationReasonsReadCache.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// ⚡ b27 (issues-year-batch): читання, спільні для місяців ОДНОГО запиту «проблеми за рік» — рядки й комірки періодів-власників,
/// екземпляри таблиці за рік, скомпільовані правила версій. Місячне читання (<c>year=true</c>) раніше повторювало їх для
/// кожного з 12 місяців: на doc 96 це ~5400 звернень до бази замість сотень.
/// </summary>
/// <remarks>
/// ⛔ Лише дані, не права: кеш нічого не фільтрує — межі читання (<c>CanReadColumn</c>, <c>InPeriod(owner)</c>) застосовує
/// код ДО звернення до кешу й ПІСЛЯ нього, як і раніше; кеш живе одну відповідь (не спільний між запитами, не між
/// користувачами) і викликається послідовно (без паралельних await).
/// </remarks>
internal sealed class CalculationReasonsReadCache
{
    private readonly Dictionary<(long TableInstanceId, int Period), IReadOnlyDictionary<string, long>> rowIds = [];
    private readonly Dictionary<(long DocumentId, int TableDefId, int Year), IReadOnlyList<TableInstanceRef>> instances = [];
    private readonly Dictionary<CellAddress, CellValueData> cells = [];
    private readonly HashSet<CellAddress> requested = [];

    /// <summary>
    /// ⚡ b30 issues-speed: межі читання документа для читача відповіді «за рік» — однакові для всіх місяців (місяць звужує
    /// <c>InPeriod</c> уже ПІСЛЯ читання), тож область береться раз за відповідь, а не на кожен місяць.
    /// </summary>
    public Ecr.Application.Security.DocumentReadScope? ReadScope { get; set; }

    /// <summary>Скомпільовані правила версії методології для версії шаблону (ключ — як у <c>BuildAsync</c>).</summary>
    public Dictionary<(int Version, int TemplateVersion), IReadOnlyList<CompiledMethodologyRule>> Rules { get; } = [];

    // ⚡ b31 issues-sql: читання «за рік» наперед — межі періодів, профілі прогонів, екземпляри й рядки ВСІХ місяців відповіді
    // одним запитом кожне (раніше — запит на місяць). Те, чого наперед не прочитано, читається як доти.
    private readonly Dictionary<(long DocumentId, int Period), Ecr.Application.Ports.PeriodBounds?> bounds = [];
    private readonly Dictionary<(long DocumentId, int Period), CurrentRunProfile?> runProfiles = [];

    /// <summary>
    /// ⚡ b31: «збір» — перший прохід за рік лише реєструє адреси комірок і пари правил (нічого не читає з бази), а
    /// <see cref="FlushCellsAsync"/> читає їх ОДНИМ зверненням; другий прохід бере все з пам'яті.
    /// </summary>
    public bool CollectOnly { get; set; }

    private readonly HashSet<CellAddress> collected = [];

    /// <summary>⚡ b31: пари «версія методології × версія шаблону», зібрані першим проходом (правила читаються разом).</summary>
    public HashSet<(int Version, int TemplateVersion)> PendingRulePairs { get; } = [];

    /// <summary>⚡ b31: профілі прогонів кроків проблем (<c>StepError</c>) усіх місяців; <c>null</c> — наперед не читано.</summary>
    public IReadOnlyDictionary<long, string?>? TraceProfiles { get; set; }

    /// <summary>
    /// ⚡ b31 issues-sql: читає наперед для місяців відповіді «за рік»: межі періодів, профілі актуальних прогонів, екземпляри
    /// таблиць і ключі їхніх рядків — по ОДНОМУ запиту на кожне (разом з архівним фолбеком сховищ).
    /// </summary>
    public async Task PrimeYearAsync(
        IRowStore rowStore, IPeriodStore periods, ICalculationResultStore? results, long documentId,
        IReadOnlyCollection<int> months, CancellationToken ct,
        IReadOnlyDictionary<int, IReadOnlySet<string>>? wantedKeysByTable = null)
    {
        var keys = months.Distinct().ToList();
        if (keys.Count == 0)
        {
            return;
        }

        var found = await periods.FindPeriodBoundsOfPeriodsAsync(documentId, keys, ct).ConfigureAwait(false);
        foreach (var key in keys)
        {
            bounds[(documentId, key)] = found.TryGetValue(key, out var value) ? value : null;
        }

        if (results is not null)
        {
            var profiles = await results.ReadCurrentRunProfilesAsync(documentId, keys, ct).ConfigureAwait(false);
            foreach (var key in keys)
            {
                runProfiles[(documentId, key)] = profiles.TryGetValue(key, out var profile) ? profile : null;
            }
        }

        var all = await rowStore.GetTableInstancesOfPeriodsAsync(documentId, keys, ct).ConfigureAwait(false);
        foreach (var key in keys)
        {
            periodInstances[(documentId, key)] = all.TryGetValue(key, out var list) ? list : [];
        }

        var byPeriod = keys
            .Where(k => !periodsPrefetched.ContainsKey((documentId, k)))
            .ToDictionary(
                k => k,
                k => (IReadOnlyList<long>)[.. periodInstances[(documentId, k)].Select(i => i.TableInstanceId).Distinct()]);
        if (byPeriod.Count == 0)
        {
            return;
        }

        if (wantedKeysByTable is not null)
        {
            await PrimeWantedRowsAsync(rowStore, documentId, byPeriod, wantedKeysByTable, ct).ConfigureAwait(false);
            return;
        }

        var rows = await rowStore.GetRowIdsOfPeriodsAsync(byPeriod, ct).ConfigureAwait(false);
        foreach (var (period, ids) in byPeriod)
        {
            periodsPrefetched[(documentId, period)] = true;
            var batch = rows.TryGetValue(period, out var found2) ? found2 : null;
            foreach (var id in ids.Where(id => !rowIds.ContainsKey((id, period))))
            {
                rowIds[(id, period)] = batch is not null && batch.TryGetValue(id, out var keysOfRows)
                    ? keysOfRows
                    : new Dictionary<string, long>(StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// Reads, in one statement, only the live rows whose keys the answer can look up: for every instance of a table that has a rule
    /// issue - the keys of the rule issues of that table in any month of the answer. Nothing is wanted - no rows are read.
    /// </summary>
    /// <remarks>
    /// Consumers (<c>CalculationRejectionReasons</c>) look up only the row keys of the issues, in the instance of the issue and in the
    /// owner-period instances of the same table, so the stored dictionaries answer every lookup exactly as the whole-period read did.
    /// An instance that was not asked for is not stored: a later request for it falls back to the full single read.
    /// </remarks>
    private async Task PrimeWantedRowsAsync(
        IRowStore rowStore, long documentId, IReadOnlyDictionary<int, IReadOnlyList<long>> byPeriod,
        IReadOnlyDictionary<int, IReadOnlySet<string>> wantedKeysByTable, CancellationToken ct)
    {
        var wanted = new List<RowKeyWant>();
        var asked = new List<(int Period, long Instance)>();
        foreach (var period in byPeriod.Keys)
        {
            foreach (var instance in periodInstances[(documentId, period)].DistinctBy(i => i.TableInstanceId))
            {
                if (wantedKeysByTable.TryGetValue(instance.TableDefId, out var wantedKeys) && wantedKeys.Count > 0)
                {
                    asked.Add((period, instance.TableInstanceId));
                    wanted.AddRange(wantedKeys.Select(k => new RowKeyWant(period, instance.TableInstanceId, k)));
                }
            }
        }

        if (wanted.Count > 0)
        {
            var rows = await rowStore.GetRowIdsOfKeysAsync(byPeriod, wanted, ct).ConfigureAwait(false);
            foreach (var (period, instance) in asked)
            {
                if (rowIds.ContainsKey((instance, period)))
                {
                    continue;
                }

                rowIds[(instance, period)] = rows.TryGetValue(period, out var ofPeriod) && ofPeriod.TryGetValue(instance, out var found)
                    ? found
                    : new Dictionary<string, long>(StringComparer.Ordinal);
            }
        }

        foreach (var period in byPeriod.Keys)
        {
            periodsPrefetched[(documentId, period)] = true;
        }
    }

    /// <summary>Межі періоду; наперед прочитані (<see cref="PrimeYearAsync"/>) — з пам'яті.</summary>
    public async Task<Ecr.Application.Ports.PeriodBounds?> PeriodBoundsAsync(
        IPeriodStore periods, long documentId, int period, CancellationToken ct)
        => bounds.TryGetValue((documentId, period), out var known)
            ? known
            : await periods.FindPeriodBoundsAsync(documentId, period, ct).ConfigureAwait(false);

    /// <summary>Профіль актуального прогону періоду; наперед прочитаний — з пам'яті.</summary>
    public async Task<CurrentRunProfile?> CurrentRunProfileAsync(
        ICalculationResultStore results, long documentId, int period, CancellationToken ct)
        => runProfiles.TryGetValue((documentId, period), out var known)
            ? known
            : await results.ReadCurrentRunProfileAsync(documentId, period, ct).ConfigureAwait(false);

    /// <summary>⚡ b31: читає зібрані першим проходом комірки одним зверненням (ті, що вже читали, — ні).</summary>
    public async Task FlushCellsAsync(ICellStore cellStore, CancellationToken ct)
    {
        var missing = collected.Where(a => !requested.Contains(a)).ToList();
        collected.Clear();
        if (missing.Count == 0)
        {
            return;
        }

        var read = await cellStore.ReadCellsOfPeriodsAsync(missing, ct).ConfigureAwait(false);
        foreach (var address in missing)
        {
            requested.Add(address);
            if (read.TryGetValue(address, out var value))
            {
                cells[address] = value;
            }
        }
    }

    /// <summary>Ключі живих рядків екземпляра в періоді (один запит на пару за всю відповідь).</summary>
    public async Task<IReadOnlyDictionary<string, long>> RowIdsAsync(
        IRowStore rowStore, long tableInstanceId, PeriodKey period, CancellationToken ct)
    {
        var key = (tableInstanceId, period.Value);
        if (!rowIds.TryGetValue(key, out var found))
        {
            found = await rowStore.GetRowIdsAsync(tableInstanceId, period, ct).ConfigureAwait(false);
            rowIds[key] = found;
        }

        return found;
    }

    private readonly Dictionary<(long DocumentId, int Period), bool> periodsPrefetched = [];

    /// <summary>
    /// ⚡ b29 issues-year-perf: відповідь «за рік» — перше звернення до рядків періоду читає рядки ВСІХ екземплярів документа в
    /// цьому періоді одним пакетним запитом (замість запиту на кожну пару «екземпляр × період-власник», на doc 96 — 271 → 12).
    /// Вимкнено (за замовчуванням) для відповіді за один період: там зайвий пакет коштував би дорожче за один запит.
    /// </summary>
    public bool PrefetchPeriodRows { get; init; }

    private readonly Dictionary<(long DocumentId, int Period), IReadOnlyList<TableInstanceRef>> periodInstances = [];

    /// <summary>
    /// ⚡ b30 issues-speed: екземпляри таблиць документа в періоді; у відповіді «за рік» (<see cref="PrefetchPeriodRows"/>) — один
    /// запит на період за всю відповідь (раніше: окремо для причин місяця й для пакета рядків власника того ж місяця).
    /// </summary>
    public async Task<IReadOnlyList<TableInstanceRef>> TableInstancesOfPeriodAsync(
        IRowStore rowStore, long documentId, PeriodKey period, CancellationToken ct)
    {
        if (!PrefetchPeriodRows)
        {
            return await rowStore.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false);
        }

        var key = (documentId, period.Value);
        if (!periodInstances.TryGetValue(key, out var found))
        {
            found = await rowStore.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false);
            periodInstances[key] = found;
        }

        return found;
    }

    private async Task PrefetchPeriodAsync(IRowStore rowStore, long documentId, PeriodKey period, CancellationToken ct)
    {
        if (periodsPrefetched.TryAdd((documentId, period.Value), true))
        {
            var all = await TableInstancesOfPeriodAsync(rowStore, documentId, period, ct).ConfigureAwait(false);
            var wanted = all.Select(i => i.TableInstanceId).Distinct().Where(id => !rowIds.ContainsKey((id, period.Value))).ToList();
            if (wanted.Count > 0)
            {
                var batch = await rowStore.GetRowIdsBatchAsync(wanted, period, ct).ConfigureAwait(false);
                foreach (var id in wanted)
                {
                    rowIds[(id, period.Value)] = batch.TryGetValue(id, out var keys)
                        ? keys
                        : new Dictionary<string, long>(StringComparer.Ordinal);
                }
            }
        }
    }

    /// <summary>
    /// Ключі живих рядків екземпляра в періоді; з <see cref="PrefetchPeriodRows"/> — пакетом на період (екземпляр, якого
    /// пакет не побачив, читається окремо, як доти).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, long>> RowIdsAsync(
        IRowStore rowStore, long documentId, long tableInstanceId, PeriodKey period, CancellationToken ct)
    {
        if (PrefetchPeriodRows && !rowIds.ContainsKey((tableInstanceId, period.Value)))
        {
            await PrefetchPeriodAsync(rowStore, documentId, period, ct).ConfigureAwait(false);
        }

        return await RowIdsAsync(rowStore, tableInstanceId, period, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ⚡ b30 issues-speed: ключі рядків кількох екземплярів періоду; з <see cref="PrefetchPeriodRows"/> — з пакета періоду
    /// (той самий, що читає рядки власників), екземпляр поза пакетом — окремим читанням. Без прапора — один пакетний запит.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>> RowIdsBatchAsync(
        IRowStore rowStore, long documentId, IReadOnlyList<long> tableInstanceIds, PeriodKey period, CancellationToken ct)
    {
        if (!PrefetchPeriodRows)
        {
            return await rowStore.GetRowIdsBatchAsync(tableInstanceIds, period, ct).ConfigureAwait(false);
        }

        await PrefetchPeriodAsync(rowStore, documentId, period, ct).ConfigureAwait(false);
        var missing = tableInstanceIds.Where(id => !rowIds.ContainsKey((id, period.Value))).Distinct().ToList();
        if (missing.Count > 0)
        {
            var batch = await rowStore.GetRowIdsBatchAsync(missing, period, ct).ConfigureAwait(false);
            foreach (var id in missing)
            {
                rowIds[(id, period.Value)] = batch.TryGetValue(id, out var keys)
                    ? keys
                    : new Dictionary<string, long>(StringComparer.Ordinal);
            }
        }

        var result = new Dictionary<long, IReadOnlyDictionary<string, long>>();
        foreach (var id in tableInstanceIds)
        {
            result[id] = rowIds[(id, period.Value)];
        }

        return result;
    }

    private readonly Dictionary<int, List<MethodologyVersion>> publishedByMethodology = [];

    /// <summary>
    /// ⚡ b30 issues-speed: опубліковані версії методологій — читаються раз на методологію за всю відповідь «за рік»
    /// (набір методологій місяців майже збігається). Без прапора — як доти, один запит.
    /// </summary>
    public async Task<IReadOnlyList<MethodologyVersion>> PublishedVersionsOfAsync(
        IMethodologyStore methodologies, IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        if (!PrefetchPeriodRows)
        {
            return await methodologies.GetPublishedVersionsOfAsync(methodologyIds, ct).ConfigureAwait(false);
        }

        var missing = methodologyIds.Where(id => !publishedByMethodology.ContainsKey(id)).Distinct().ToList();
        if (missing.Count > 0)
        {
            var read = await methodologies.GetPublishedVersionsOfAsync(missing, ct).ConfigureAwait(false);
            foreach (var id in missing)
            {
                publishedByMethodology[id] = [];
            }

            foreach (var version in read)
            {
                publishedByMethodology[version.MethodologyId].Add(version);
            }
        }

        return [.. methodologyIds.Distinct().SelectMany(id => publishedByMethodology[id])];
    }

    /// <summary>Екземпляри таблиці в місяцях року (один запит на таблицю за всю відповідь).</summary>
    public async Task<IReadOnlyList<TableInstanceRef>> InstancesOfTableInYearAsync(
        IRowStore rowStore, long documentId, int tableDefId, int year, CancellationToken ct)
    {
        var key = (documentId, tableDefId, year);
        if (!instances.TryGetValue(key, out var found))
        {
            if (PrefetchPeriodRows)
            {
                // ⚡ b31: у відповіді «за рік» — таблиці всіх наперед прочитаних екземплярів одним запитом, а не запит на таблицю.
                var tables = periodInstances
                    .Where(p => p.Key.DocumentId == documentId)
                    .SelectMany(p => p.Value)
                    .Select(i => i.TableDefId)
                    .Append(tableDefId)
                    .Distinct()
                    .Where(t => t == tableDefId || !instances.ContainsKey((documentId, t, year)))
                    .ToList();
                var batch = await rowStore.GetTableInstancesOfTablesInYearAsync(documentId, tables, year, ct).ConfigureAwait(false);
                foreach (var table in tables)
                {
                    instances[(documentId, table, year)] = batch.TryGetValue(table, out var list) ? list : [];
                }

                return instances[key];
            }

            found = await rowStore.GetTableInstancesOfTableInYearAsync(documentId, tableDefId, year, ct).ConfigureAwait(false);
            instances[key] = found;
        }

        return found;
    }

    /// <summary>
    /// Комірки за адресами: те, що вже читали, береться з пам'яті; решта — одним пакетним <c>ReadCellsAsync</c>. Немає адреси
    /// у відповіді — «комірки немає» (як у сховища; «порожня» і «немає» різні стани, тут вони теж не склеюються).
    /// </summary>
    public async Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsAsync(
        ICellStore cellStore, IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
    {
        var missing = addresses.Where(a => !requested.Contains(a)).Distinct().ToList();
        if (CollectOnly)
        {
            collected.UnionWith(missing);
            return new Dictionary<CellAddress, CellValueData>();
        }

        if (missing.Count > 0)
        {
            var read = await cellStore.ReadCellsAsync(missing, ct).ConfigureAwait(false);
            foreach (var address in missing)
            {
                requested.Add(address);
                if (read.TryGetValue(address, out var value))
                {
                    cells[address] = value;
                }
            }
        }

        var result = new Dictionary<CellAddress, CellValueData>();
        foreach (var address in addresses)
        {
            if (cells.TryGetValue(address, out var value))
            {
                result[address] = value;
            }
        }

        return result;
    }
}
