// src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.States.cs
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ integ-recalc-source-skew (огляд L #1353, MED 1–2): відбитки стану джерел — set-based. Усі джерела натискання —
/// одним набором запитів (таблиці, обрані документи, токени, відбитки), а не по запиту на зв'язку; відбиток результатів
/// <c>F_</c> рахує SQL (<c>HASHBYTES</c> кожного рядка, сума 128 біт), без витягування всіх результатів 12 періодів у
/// застосунок; кеш відбитків — обмежений <see cref="MemoryCache"/> (витіснення за розміром), а не повне очищення словника.
/// </summary>
/// <remarks>
/// <para>
/// Формат відбитка v2: <c>{рядки}:{сума RowVersion}|F2:{кількість F_}:{сума A}:{сума B}</c>; A і B — перші й другі 8 байтів
/// <c>SHA2_256</c> тексту рядка результату (екземпляр, рядок, код, <c>CONVERT(nvarchar(80), Value)</c> — та сама точність і
/// той самий «NULL ≠ 0», що в v1). Сума не залежить від порядку рядків; зміна будь-якого значення змінює 128 біт суми.
/// </para>
/// <para>
/// ⚠ Записані раніше стани (v1: <c>…|{SHA256 hex}</c>) лишаються в прогонах (затверджені періоди переносять стан, B79), тож
/// порівняння йде лише в одному форматі: для запису v1 «зараз» рахується за v1 (<see cref="SourceStateChangedAsync"/>), а
/// детектор кнопки року різні формати вважає «невідомо» (рішення за журналами, як доти) — без хибних позначок і без пропусків.
/// </para>
/// </remarks>
internal sealed partial class DocumentSourceIssues
{
    /// <summary>Маркер частини результатів відбитка v2.</summary>
    internal const string ResultsMarkerV2 = "|F2:";

    /// <summary>Чи відбитки в одному форматі (обидва v2 або обидва v1) — лише такі можна порівнювати.</summary>
    /// <param name="a">Відбиток.</param>
    /// <param name="b">Відбиток.</param>
    internal static bool SameFormat(string a, string b)
        => IsV2(a) == IsV2(b);

    /// <summary>Чи відбиток у форматі v2.</summary>
    /// <param name="state">Відбиток.</param>
    internal static bool IsV2(string state) => state.Contains(ResultsMarkerV2, StringComparison.Ordinal);

    /// <summary>
    /// Ключ налаштування: скільки записів тримає кеш відбитків (на процес; запис — документ-джерело × періоди × таблиці).
    /// Значення — <c>appsettings.json</c>; не задано чи не число ≥ 1 — <see cref="StateCacheLimitFallback"/>.
    /// </summary>
    internal const string StateCacheLimitKey = "Jobs:Recalculation:SourceStateCacheLimit";

    /// <summary>
    /// Ключ налаштування: яку частку записів (відсотки, 1–100) кеш відбитків витісняє, коли досягнуто межі.
    /// Значення — <c>appsettings.json</c>; не задано чи поза 1–100 — <see cref="StateCacheCompactionPercentFallback"/>.
    /// </summary>
    internal const string StateCacheCompactionPercentKey = "Jobs:Recalculation:SourceStateCacheCompactionPercent";

    /// <summary>Запасна межа, коли ключа немає (тести без конфігурації); дорівнює значенню в <c>appsettings.json</c> — сторож.</summary>
    internal const int StateCacheLimitFallback = 4096;

    /// <summary>Запасна частка витіснення, коли ключа немає; дорівнює значенню в <c>appsettings.json</c> — сторож.</summary>
    internal const int StateCacheCompactionPercentFallback = 25;

    private static StateCacheSettings stateCacheSettings = new(StateCacheLimitFallback, StateCacheCompactionPercentFallback);

    private static MemoryCache stateCache = NewStateCache();

    /// <summary>Межа й частка витіснення кешу відбитків.</summary>
    /// <param name="Limit">Найбільше записів.</param>
    /// <param name="CompactionPercent">Частка витіснення, відсотки.</param>
    internal sealed record StateCacheSettings(int Limit, int CompactionPercent);

    /// <summary>Чинні налаштування кешу відбитків (тести).</summary>
    internal static StateCacheSettings CurrentStateCacheSettings => Volatile.Read(ref stateCacheSettings);

    /// <summary>Налаштування кешу відбитків із конфігурації (<see cref="StateCacheLimitKey"/>, <see cref="StateCacheCompactionPercentKey"/>).</summary>
    /// <param name="configuration">Конфігурація.</param>
    internal static StateCacheSettings ReadStateCacheSettings(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var limit = int.TryParse(configuration[StateCacheLimitKey], System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var l) && l >= 1
            ? l
            : StateCacheLimitFallback;
        var percent = int.TryParse(configuration[StateCacheCompactionPercentKey], System.Globalization.NumberStyles.Integer,
                          System.Globalization.CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 100
            ? p
            : StateCacheCompactionPercentFallback;
        return new StateCacheSettings(limit, percent);
    }

    /// <summary>Застосовує налаштування кешу відбитків (старт застосунку, тести): кеш створюється наново з новою межею.</summary>
    /// <param name="settings">Налаштування.</param>
    internal static void ConfigureStateCache(StateCacheSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Volatile.Read(ref stateCacheSettings) == settings)
        {
            return; // той самий старт хоста вдруге (тести з кількома хостами) — кеш не скидати
        }

        Volatile.Write(ref stateCacheSettings, settings);
        ClearStateCache();
    }

    private static long stateComputations;

    /// <summary>Скільки разів відбиток стану джерела справді рахувався (не взято з кешу) — лічильник для тестів.</summary>
    internal static long StateComputations => Interlocked.Read(ref stateComputations);

    /// <summary>Скидає кеш відбитків стану джерела (тести).</summary>
    internal static void ClearStateCache() => Interlocked.Exchange(ref stateCache, NewStateCache()).Dispose();

    private static MemoryCache NewStateCache()
    {
        var settings = Volatile.Read(ref stateCacheSettings);
        return new(new MemoryCacheOptions { SizeLimit = settings.Limit, CompactionPercentage = settings.CompactionPercent / 100d });
    }

    /// <summary>Документ-джерело, його таблиці зв'язки й періоди, чий відбиток потрібен.</summary>
    private sealed record StateSource(long DocumentId, List<int> TableIds, IReadOnlyCollection<int> Periods);

    /// <summary>
    /// Обрані документи-джерела для ключів (шаблон-джерело, рік, проєкт вибору) — один запит таблиць і один запит екземплярів
    /// на всі ключі (те саме правило, що <see cref="DocumentSourceStore.ChosenSourceDocumentAsync"/>: найбільший Id документа
    /// з оригіналом таблиці джерела в році, без проєктів, виключених із джерел). Рік лише в архіві — правило сховища (рідко).
    /// </summary>
    private async Task<Dictionary<(int Template, int Year, int? Project), (long DocumentId, PeriodKind Kind, List<int> Tables)>> ResolveSourcesAsync(
        IReadOnlyCollection<(int Template, int Year, int? Project)> keys, CancellationToken ct)
    {
        var result = new Dictionary<(int Template, int Year, int? Project), (long DocumentId, PeriodKind Kind, List<int> Tables)>();
        if (keys.Count == 0)
        {
            return result;
        }

        var tables = await SourceLinks.TableIdsByTemplateAsync(db, [.. keys.Select(k => k.Template)], ct).ConfigureAwait(false);
        var all = tables.Values.SelectMany(t => t).Distinct().ToList();
        var (fromKey, toKey) = (keys.Min(k => k.Year) * 100, (keys.Max(k => k.Year) + 1) * 100);
        var rows = all.Count == 0
            ? []
            : await (
                    from i in db.TableInstances.AsNoTracking()
                    where all.Contains(i.TableDefId) && i.SheetCopyId == null && i.PeriodKeyValue >= fromKey && i.PeriodKeyValue < toKey
                    join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                    join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                    where !p.ExcludeFromSources
                    group i.DocumentId by new { i.TableDefId, i.PeriodKeyValue, d.ProjectId, p.PeriodKind } into g
                    select new { g.Key.TableDefId, Period = g.Key.PeriodKeyValue, g.Key.ProjectId, g.Key.PeriodKind, Document = g.Max() })
                .ToListAsync(ct).ConfigureAwait(false);

        foreach (var key in keys.Distinct())
        {
            var own = tables.GetValueOrDefault(key.Template) ?? [];
            var best = rows
                .Where(r => own.Contains(r.TableDefId) && r.Period / 100 == key.Year && (key.Project is null || r.ProjectId == key.Project))
                .MaxBy(r => r.Document);
            if (best is not null)
            {
                result[key] = (best.Document, best.PeriodKind, own);
            }
            else if (own.Count > 0
                     && await new DocumentSourceStore(db, graph).ChosenSourceDocumentAsync(own, key.Year, ct, key.Project).ConfigureAwait(false) is { } archived)
            {
                result[key] = (archived.DocumentId, archived.PeriodKind, own);
            }
        }

        return result;
    }

    /// <summary>
    /// Відбитки «зараз» кожного документа-джерела за його періодами: токени чинності — одним запитом на всі джерела; відбитки
    /// джерел, чий токен змінився (чи яких немає в кеші), — одним запитом на всі такі джерела. У транзакції — без кешу (читач
    /// бачить власні незакомічені записи).
    /// </summary>
    /// <param name="input">Джерела.</param>
    /// <param name="legacy">Формат v1 (для порівняння з записом v1).</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task<Dictionary<(long DocumentId, int Period), string>> CurrentStatesAsync(
        IReadOnlyCollection<StateSource> input, bool legacy, CancellationToken ct)
    {
        var sources = input
            .GroupBy(s => s.DocumentId)
            .Select(g => new StateSource(
                g.Key, [.. g.SelectMany(s => s.TableIds).Distinct().Order()], [.. g.SelectMany(s => s.Periods).Distinct().Order()]))
            .ToList();
        var result = new Dictionary<(long DocumentId, int Period), string>();
        if (sources.Count == 0)
        {
            return result;
        }

        var misses = sources;
        Dictionary<long, string>? tokens = null;
        if (db.Database.CurrentTransaction is null)
        {
            // ✎ perf-live-doc96: у пакеті цілей подання (20 аркушів річного документа) токени — одні на пакет.
            var memo = Ecr.Application.Ports.ReadBatchMemo.Current;
            tokens = memo is null
                ? await TokensAsync(sources, ct).ConfigureAwait(false)
                : await memo.GetOrAddAsync(
                        "source-state-tokens|" + string.Join(';', sources.Select(s => CacheText(s))),
                        () => TokensAsync(sources, ct))
                    .ConfigureAwait(false);
            misses = [];
            foreach (var source in sources)
            {
                if (stateCache.TryGetValue(CacheText(source, legacy), out CachedStates? hit)
                    && string.Equals(hit!.Token, tokens.GetValueOrDefault(source.DocumentId), StringComparison.Ordinal))
                {
                    foreach (var (period, state) in hit.States)
                    {
                        result[(source.DocumentId, period)] = state;
                    }
                }
                else
                {
                    misses.Add(source);
                }
            }
        }

        if (misses.Count == 0)
        {
            return result;
        }

        Interlocked.Add(ref stateComputations, misses.Count);
        var computed = legacy
            ? await LegacyStatesAsync(misses, ct).ConfigureAwait(false)
            : await FingerprintsAsync(misses, ct).ConfigureAwait(false);
        foreach (var source in misses)
        {
            var states = computed.GetValueOrDefault(source.DocumentId) ?? [];
            foreach (var (period, state) in states)
            {
                result[(source.DocumentId, period)] = state;
            }

            if (tokens is not null)
            {
                stateCache.Set(
                    CacheText(source, legacy),
                    new CachedStates(tokens.GetValueOrDefault(source.DocumentId) ?? string.Empty, states),
                    new MemoryCacheEntryOptions { Size = 1 });
            }
        }

        return result;
    }

    private sealed record CachedStates(string Token, Dictionary<int, string> States);

    private static string CacheText(StateSource source, bool legacy = false)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{(legacy ? "v1" : "v2")}|{source.DocumentId}|{string.Join(',', source.Periods)}|{string.Join(',', source.TableIds)}");

    private static (Microsoft.Data.SqlClient.SqlParameter Src, Microsoft.Data.SqlClient.SqlParameter Tab) SourceParameters(
        IReadOnlyCollection<StateSource> sources)
        => (new Microsoft.Data.SqlClient.SqlParameter(
                "@src", System.Text.Json.JsonSerializer.Serialize(sources.SelectMany(s => s.Periods.Select(p => new { d = s.DocumentId, p })))),
            new Microsoft.Data.SqlClient.SqlParameter(
                "@tab", System.Text.Json.JsonSerializer.Serialize(sources.SelectMany(s => s.TableIds.Select(t => new { d = s.DocumentId, t })))));

    private const string SourcesCte =
        """
        WITH s AS (SELECT j.D, j.P FROM OPENJSON(@src) WITH (D bigint '$.d', P int '$.p') AS j),
             t AS (SELECT j.D, j.T FROM OPENJSON(@tab) WITH (D bigint '$.d', T int '$.t') AS j),
             inst AS (SELECT i.Id, i.DocumentId
                        FROM doc.TableInstance AS i
                        JOIN t ON t.D = i.DocumentId AND t.T = i.TableDefId
                       WHERE i.SheetCopyId IS NULL)
        """;

    /// <summary>
    /// ⚡ b32 docopen-followup: токен чинності відбитка кожного джерела — штамп рядків (<c>R</c>), кількість і найбільший Id
    /// результатів (<c>C</c>), чинні прогони документа чи проєкту (<c>U</c>) за кожен період; один запит на всі джерела.
    /// </summary>
    private async Task<Dictionary<long, string>> TokensAsync(IReadOnlyCollection<StateSource> sources, CancellationToken ct)
    {
        var (src, tab) = SourceParameters(sources);
        var rows = await db.Database
            .SqlQueryRaw<TokenRow>(
                SourcesCte + "\n" + """
                SELECT s.D AS Doc, CONCAT(N'R', s.P, N'=', rs.Cnt, N':', rs.Sm) AS Value
                  FROM s
                 OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                                FROM doc.TableRow AS r
                               WHERE r.IsDeleted = 0 AND r.PeriodKey = s.P
                                 AND r.TableInstanceId IN (SELECT inst.Id FROM inst WHERE inst.DocumentId = s.D)) AS rs
                UNION ALL
                SELECT res.DocumentId, CONCAT(N'C', res.PeriodKey, N'=', COUNT_BIG(*), N':', MAX(res.Id))
                  FROM calc.CalculationResult AS res
                  JOIN s ON s.D = res.DocumentId AND s.P = res.PeriodKey
                 GROUP BY res.DocumentId, res.PeriodKey
                UNION ALL
                SELECT s.D, CONCAT(N'U', cr.PeriodKey, N'=', cr.Id)
                  FROM s
                  JOIN doc.Document AS d ON d.Id = s.D
                  JOIN calc.CalculationRun AS cr ON cr.Status = N'Current' AND cr.PeriodKey = s.P
                       AND (cr.DocumentId = s.D OR (cr.DocumentId IS NULL AND cr.ProjectId = d.ProjectId))
                """,
                src,
                tab)
            .ToListAsync(ct).ConfigureAwait(false);

        return rows
            .GroupBy(r => r.Doc)
            .ToDictionary(g => g.Key, g => string.Join('|', g.Select(r => r.Value).Order(StringComparer.Ordinal)));
    }

    /// <summary>Відбитки v2 джерел — один запит, хеш у SQL (<see cref="DocumentSourceIssues"/>, примітка формату).</summary>
    private async Task<Dictionary<long, Dictionary<int, string>>> FingerprintsAsync(
        IReadOnlyCollection<StateSource> sources, CancellationToken ct)
    {
        var (src, tab) = SourceParameters(sources);
        var rows = await db.Database
            .SqlQueryRaw<FingerprintRow>(
                SourcesCte + "\n" + """
                SELECT s.D AS Doc, s.P AS Period,
                       CONCAT(rs.Cnt, N':', rs.Sm, N'|F2:', fs.Cnt, N':', fs.A, N':', fs.B) AS Value
                  FROM s
                 OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                                FROM doc.TableRow AS r
                               WHERE r.IsDeleted = 0 AND r.PeriodKey = s.P
                                 AND r.TableInstanceId IN (SELECT inst.Id FROM inst WHERE inst.DocumentId = s.D)) AS rs
                 OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt,
                                     SUM(CAST(CAST(SUBSTRING(h.H, 1, 8) AS bigint) AS decimal(38, 0))) AS A,
                                     SUM(CAST(CAST(SUBSTRING(h.H, 9, 8) AS bigint) AS decimal(38, 0))) AS B
                                FROM calc.CalculationRun AS cr
                                JOIN calc.CalculationResult AS res ON res.CalculationRunId = cr.Id
                                JOIN inst ON inst.Id = res.TableInstanceId AND inst.DocumentId = s.D
                               CROSS APPLY (SELECT HASHBYTES('SHA2_256', CONCAT(res.TableInstanceId, N'|', res.SourceRowKey, N'|',
                                                   res.OutputCode, N'|', CONVERT(nvarchar(80), res.[Value]))) AS H) AS h
                               WHERE cr.Status = N'Current' AND res.PeriodKey = s.P AND res.DocumentId = s.D
                                 AND res.SourceRowKey LIKE N'F[_]%'
                                 AND (cr.DocumentId = s.D
                                      OR (cr.DocumentId IS NULL
                                          AND cr.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = s.D)
                                          AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own
                                                           WHERE own.Status = N'Current' AND own.DocumentId = s.D
                                                             AND own.PeriodKey = s.P)))) AS fs
                """,
                src,
                tab)
            .ToListAsync(ct).ConfigureAwait(false);

        return rows
            .GroupBy(r => r.Doc)
            .ToDictionary(g => g.Key, g => g.ToDictionary(r => r.Period, r => r.Value));
    }

    /// <summary>
    /// Відбиток v1 (до integ-recalc-source-skew): рядки F_ у застосунок, SHA256 тут. Лише для порівняння з записаним v1
    /// (затверджені періоди переносять стан); нових записів v1 немає.
    /// </summary>
    private async Task<Dictionary<long, Dictionary<int, string>>> LegacyStatesAsync(
        IReadOnlyCollection<StateSource> sources, CancellationToken ct)
    {
        var result = new Dictionary<long, Dictionary<int, string>>();
        foreach (var source in sources)
        {
            var rows = await db.Database
                .SqlQueryRaw<SourceStateRow>(
                    """
                    SELECT p.Period AS Period, N'R' AS Kind, CONCAT(rs.Cnt, ':', rs.Sm) AS Value, CAST(0 AS bigint) AS Instance
                      FROM (SELECT CAST(j.[value] AS int) AS Period FROM OPENJSON(@periods) AS j) AS p
                     OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                                    FROM doc.TableRow AS r
                                   WHERE r.IsDeleted = 0 AND r.PeriodKey = p.Period
                                     AND r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i
                                                                WHERE i.DocumentId = @doc AND i.SheetCopyId IS NULL
                                                                  AND i.TableDefId IN (SELECT CAST(t.[value] AS int) FROM OPENJSON(@tables) AS t))) AS rs
                    UNION ALL
                    SELECT res.PeriodKey, N'F',
                           CONCAT(res.TableInstanceId, N'|', res.SourceRowKey, N'|', res.OutputCode, N'|', CONVERT(nvarchar(80), res.[Value])),
                           res.TableInstanceId
                      FROM calc.CalculationRun AS cr
                      JOIN calc.CalculationResult AS res ON res.CalculationRunId = cr.Id
                     WHERE cr.Status = N'Current'
                       AND res.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j)
                       AND (cr.DocumentId = @doc
                            OR (cr.DocumentId IS NULL
                                AND cr.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @doc)
                                AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own
                                                 WHERE own.Status = N'Current' AND own.DocumentId = @doc AND own.PeriodKey = res.PeriodKey)))
                       AND res.DocumentId = @doc AND res.SourceRowKey LIKE N'F[_]%'
                    """,
                    new Microsoft.Data.SqlClient.SqlParameter("@doc", source.DocumentId),
                    new Microsoft.Data.SqlClient.SqlParameter("@periods", System.Text.Json.JsonSerializer.Serialize(source.Periods)),
                    new Microsoft.Data.SqlClient.SqlParameter("@tables", System.Text.Json.JsonSerializer.Serialize(source.TableIds)))
                .ToListAsync(ct).ConfigureAwait(false);

            var instances = (await db.TableInstances.AsNoTracking()
                    .Where(i => i.DocumentId == source.DocumentId && i.SheetCopyId == null && source.TableIds.Contains(i.TableDefId))
                    .Select(i => i.Id)
                    .ToListAsync(ct).ConfigureAwait(false))
                .ToHashSet();

            var states = new Dictionary<int, string>();
            foreach (var period in rows.Where(r => r.Kind == "R"))
            {
                var results = rows
                    .Where(r => r.Kind == "F" && r.Period == period.Period && instances.Contains(r.Instance))
                    .Select(r => r.Value)
                    .Order(StringComparer.Ordinal);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(string.Join('\n', results))));
                states[period.Period] = period.Value + "|" + hash;
            }

            result[source.DocumentId] = states;
        }

        return result;
    }

    /// <summary>Рядок токена: документ-джерело і частина токена.</summary>
    private sealed record TokenRow(long Doc, string Value);

    /// <summary>Рядок відбитка v2: документ-джерело, період і відбиток.</summary>
    private sealed record FingerprintRow(long Doc, int Period, string Value);

    /// <summary>Рядок відбитка v1: <c>R</c> — штамп рядків періоду, <c>F</c> — один розрахунковий результат.</summary>
    private sealed record SourceStateRow(int Period, string Kind, string Value, long Instance);
}
