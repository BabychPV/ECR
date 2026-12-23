// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SyncChunks.cs
using System.Collections.Concurrent;
using System.Globalization;
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-sync-chunked: синк потоку читає джерело ПОМІСЯЧНО — один запит на календарний місяць місцевого часу обʼєкта
/// (місяць події = місяць її часу діапазону в поясі проєкту), кінець — не далі за «зараз + запас», а не кінець проєкту.
/// </summary>
/// <remarks>
/// Причина: діапазон проєкту — роки (річний період + пільговий строк + зміщення); одне читання всього діапазону на повних
/// даних джерела перевищувало тайм-аут команди і тримало памʼять спільного SQL Server. Кожен шматок записується окремо
/// (<see cref="SyncProgress"/>): збій посередині не відкидає прочитане, повтор продовжує з невдалого шматка.
/// </remarks>
public static class SyncChunks
{
    /// <summary>Запас після «зараз»: подія з часом трохи попереду годинника сервера (розбіжність годинників) не губиться.</summary>
    public static readonly TimeSpan FutureMargin = TimeSpan.FromDays(1);

    /// <summary>
    /// Шматки діапазону: кожен інтервал обʼєднання ріжеться на межах місяців місцевого часу проєкту, що його покриває; кінець —
    /// не пізніше <paramref name="clampUtc"/>. Шматки йдуть за зростанням і не перекриваються.
    /// </summary>
    /// <param name="intervals">Обʼєднання інтервалів проєктів (<see cref="SyncRange.Union"/>).</param>
    /// <param name="projects">Звʼязки з проєктами (пояс — першого, чий інтервал перетинає інтервал обʼєднання).</param>
    /// <param name="clampUtc">Межа кінця (UTC): «зараз + <see cref="FutureMargin"/>».</param>
    public static IReadOnlyList<SyncInterval> Plan(
        IReadOnlyList<SyncInterval> intervals, IReadOnlyList<CalcSubjectProjectLink> projects, DateTime clampUtc)
    {
        ArgumentNullException.ThrowIfNull(intervals);
        ArgumentNullException.ThrowIfNull(projects);

        return [.. intervals
            .OrderBy(i => i.FromUtc)
            .SelectMany(i => SyncRange.Months(i, ZoneOf(i, projects)))
            .Where(c => c.FromUtc < clampUtc)
            .Select(c => c.ToUtc <= clampUtc ? c : new SyncInterval(c.FromUtc, clampUtc))];
    }

    private static TimeZoneInfo ZoneOf(SyncInterval interval, IReadOnlyList<CalcSubjectProjectLink> projects)
    {
        foreach (var link in projects)
        {
            var own = SyncRange.Of(link);
            if (own.FromUtc < interval.ToUtc && interval.FromUtc < own.ToUtc)
            {
                return SyncRange.Zone(link.TimeZoneId);
            }
        }

        return TimeZoneInfo.Utc;
    }
}

/// <summary>
/// ✎ integ-pi-sync-chunked: стан незавершеного помісячного синку — у підписі діапазону стану синку (без міграції): підпис
/// діапазону + <see cref="Mark"/> + межа, до якої шматки вже записано, + водяний знак дельти, з яким синк почався.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Підпис з позначкою не дорівнює чистому підпису — звичайний синк не бере проміжний знак за водяний (дельта не губиться).</item>
/// <item>Колонка водяного знаку під час синку — найбільший час зміни вже записаних шматків; дельта решти шматків іде від знаку,
/// з яким синк почався (<see cref="DeltaMark"/>), а не від проміжного.</item>
/// <item>Інший діапазон (новий проєкт, зміна періоду) — позначка не збігається, синк починається з першого шматка.</item>
/// </list>
/// </remarks>
/// <param name="DoneUntilUtc">Шматки, що закінчуються не пізніше цієї межі, записано.</param>
/// <param name="DeltaMark">Водяний знак дельти, з яким синк почався; <c>null</c> — повне читання.</param>
public sealed record SyncProgress(DateTime DoneUntilUtc, DateTime? DeltaMark)
{
    /// <summary>Позначка незавершеного синку в підписі діапазону.</summary>
    public const string Mark = "progress=";

    private const string Format = "yyyy-MM-ddTHH:mm:ss.fffffff";

    private const string NoDelta = "-";

    /// <summary>Підпис стану незавершеного синку.</summary>
    /// <param name="signature">Чистий підпис діапазону.</param>
    public string ToSignature(string signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{signature}{Mark}{DoneUntilUtc.ToString(Format, CultureInfo.InvariantCulture)};delta={(DeltaMark is { } d ? d.ToString(Format, CultureInfo.InvariantCulture) : NoDelta)};");
    }

    /// <summary>Розбирає стан незавершеного синку того самого діапазону; інакше <c>null</c>.</summary>
    /// <param name="stored">Підпис зі стану синку.</param>
    /// <param name="signature">Чистий підпис поточного діапазону.</param>
    public static SyncProgress? Parse(string? stored, string signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        if (stored is null || !stored.StartsWith(signature + Mark, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = stored[(signature.Length + Mark.Length)..].Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !parts[1].StartsWith("delta=", StringComparison.Ordinal) || !TryTime(parts[0], out var done))
        {
            return null;
        }

        var delta = parts[1]["delta=".Length..];
        if (delta == NoDelta)
        {
            return new SyncProgress(done, null);
        }

        return TryTime(delta, out var mark) ? new SyncProgress(done, mark) : null;
    }

    private static bool TryTime(string text, out DateTime value)
    {
        var ok = DateTime.TryParseExact(
            text, Format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
        value = DateTime.SpecifyKind(value, DateTimeKind.Utc);
        return ok;
    }
}

/// <summary>
/// ✎ integ-pi-sync-chunked: налаштування помісячного синку потоку (<c>PiSqlClient:SyncChunk*</c>).
/// </summary>
/// <param name="ChunkTimeout">Найдовше читання одного шматка (усі спроби адаптера разом); довше — синк невдалий, прочитане лишається.</param>
/// <param name="ChunkPause">Пауза між шматками: спільний SQL Server джерела встигає обслужити інші запити.</param>
public sealed record CalcSubjectSyncOptions(TimeSpan ChunkTimeout, TimeSpan ChunkPause)
{
    /// <summary>
    /// ✎ integ-pi-sync-live-load: охолодження після тайм-ауту читання — наступне читання (половина місяця, наступний синк джерела)
    /// стартує не раніше, ніж через стільки після тайм-ауту. Скасування ODBC не зупиняє запит AF до його бази одразу (live b67:
    /// покинутий запит жив ~70 с), і без паузи повтор накладався на нього (пік 7 запитів на PIFD). Типово (<see cref="From"/>) —
    /// <see cref="DefaultTimeoutCooldownSeconds"/>; створені напряму налаштування — без охолодження.
    /// </summary>
    public TimeSpan TimeoutCooldown { get; init; }

    /// <summary>
    /// ✎ огляд #1171 M1: найдовше очікування фактичного завершення скасованого читання (адаптер закрив команду й з'єднання), перш
    /// ніж джерело отримає новий запит; довше — синк зупиняється без нового запиту. Типово — <see cref="DefaultAbandonLimitSeconds"/>.
    /// </summary>
    public TimeSpan AbandonLimit { get; init; } = TimeSpan.FromSeconds(DefaultAbandonLimitSeconds);

    /// <summary>
    /// How long after the timeout of a chunk the sync still waits for the driver to take the cancellation. A driver that never returns
    /// from its cancel call must not hold the sync and the lock of the source until a restart.
    /// </summary>
    public TimeSpan CancelGrace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// ✎ integ-pi-sync-b71 (огляд L): загальна межа читання джерела одним синком (лок джерела тримається весь синк). Довше — синк
    /// зупиняється з записаним; повтор продовжує з межі. Типово — <see cref="DefaultReadBudgetMinutes"/>.
    /// </summary>
    public TimeSpan ReadBudget { get; init; } = TimeSpan.FromMinutes(DefaultReadBudgetMinutes);

    /// <summary>
    /// ✎ integ-pi-read-architecture: найдовший вік повного читання місяця, після якого місяць з тим самим відбитком проби змін
    /// усе одно перечитується повністю (значення, що рахуються з тегів без зміни часу зміни події). <see cref="TimeSpan.Zero"/> —
    /// проба вимкнена, кожен місяць читається повністю (як до правки). Типово — <see cref="DefaultProbeFullRefreshHours"/>.
    /// </summary>
    public TimeSpan ProbeFullRefresh { get; init; } = TimeSpan.FromHours(DefaultProbeFullRefreshHours);

    /// <summary>
    /// ✎ integ-pi-read-architecture: місяць пробується лише коли він закінчився щонайменше стільки тому; поточний і щойно закритий
    /// місяці читаються повністю завжди. Типово — доба.
    /// </summary>
    public TimeSpan ProbeSettle { get; init; } = TimeSpan.FromDays(1);

    /// <summary>
    /// ✎ integ-pi-read-architecture: скільки відбиток проби вʼюхи за місяць спільний для інших потоків того ж джерела (без
    /// повторного запиту). Типово — 5 хв.
    /// </summary>
    public TimeSpan ProbeShareTtl { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Типовий вік повного читання місяця під пробою — 24 год.</summary>
    public const int DefaultProbeFullRefreshHours = 24;

    /// <summary>Ключ віку повного читання під пробою, годин (0 — проба вимкнена).</summary>
    public const string ProbeFullRefreshHoursKey = "PiSqlClient:SyncProbeFullRefreshHours";

    /// <summary>Налаштування з віком повного читання під пробою з конфігурації: відсутній чи відʼємний — типовий, 0 — вимкнено.</summary>
    /// <param name="hours">Години.</param>
    public CalcSubjectSyncOptions WithProbe(int? hours)
        => this with { ProbeFullRefresh = TimeSpan.FromHours(hours is >= 0 and var h ? Math.Min(h, 24 * 31) : DefaultProbeFullRefreshHours) };

    /// <summary>Типова загальна межа читання одного синку — 60 хв.</summary>
    public const int DefaultReadBudgetMinutes = 60;

    /// <summary>Найбільша загальна межа читання одного синку — доба.</summary>
    public const int MaxReadBudgetMinutes = 1440;

    /// <summary>Ключ загальної межі читання одного синку, хвилин.</summary>
    public const string ReadBudgetMinutesKey = "PiSqlClient:SyncReadBudgetMinutes";

    /// <summary>Типова межа очікування покинутого читання — 300 с.</summary>
    public const int DefaultAbandonLimitSeconds = 300;

    /// <summary>Ключ охолодження після тайм-ауту, секунд.</summary>
    public const string TimeoutCooldownSecondsKey = "PiSqlClient:SyncTimeoutCooldownSeconds";

    /// <summary>Типове охолодження — 120 с (live b67: ~70 с хвоста покинутого запиту AF + запас).</summary>
    public const int DefaultTimeoutCooldownSeconds = 120;

    /// <summary>Ключ тайм-ауту шматка, секунд.</summary>
    public const string ChunkTimeoutSecondsKey = "PiSqlClient:SyncChunkTimeoutSeconds";

    /// <summary>Ключ паузи між шматками, мілісекунд.</summary>
    public const string ChunkPauseMillisecondsKey = "PiSqlClient:SyncChunkPauseMilliseconds";

    /// <summary>
    /// Типовий тайм-аут шматка — 300 с (місяць подій; повний діапазон років одним запитом не вміщався у 15 хв).
    /// ✎ integ-pi-sync-own-query-months: було 120 с; live 12.12 — одна вʼюха подій ≈ 40 с на місяць, а власний запит тіньових
    /// потоків — UNION чотирьох вʼюх (≈ 160 с); 300 с = типовий тайм-аут читання подій адаптера (<c>PiSqlClient:EventQueryTimeoutSeconds</c>).
    /// </summary>
    public const int DefaultChunkTimeoutSeconds = 300;

    /// <summary>✎ огляд #1139 LOW: найдовший тайм-аут шматка — година (більше означало б «без межі» для одного місяця).</summary>
    public const int MaxChunkTimeoutSeconds = 3600;

    /// <summary>Типова пауза між шматками — 200 мс.</summary>
    public const int DefaultChunkPauseMilliseconds = 200;

    /// <summary>Типові налаштування.</summary>
    public static CalcSubjectSyncOptions Default { get; } = From(null, null, null);

    /// <summary>
    /// З конфігурації: тайм-аут не додатний чи відсутній — типовий, понад <see cref="MaxChunkTimeoutSeconds"/> — найбільший;
    /// пауза відʼємна чи відсутня — типова.
    /// </summary>
    /// <param name="timeoutSeconds">Тайм-аут, с.</param>
    /// <param name="pauseMilliseconds">Пауза, мс.</param>
    /// <param name="cooldownSeconds">Охолодження після тайм-ауту, с; відʼємне чи відсутнє — типове, понад годину — година.</param>
    /// <param name="readBudgetMinutes">Загальна межа читання синку, хв; не додатна чи відсутня — типова, понад добу — доба.</param>
    public static CalcSubjectSyncOptions From(int? timeoutSeconds, int? pauseMilliseconds, int? cooldownSeconds = null, int? readBudgetMinutes = null)
        => new(
            TimeSpan.FromSeconds(timeoutSeconds is > 0 and var t ? Math.Min(t, MaxChunkTimeoutSeconds) : DefaultChunkTimeoutSeconds),
            TimeSpan.FromMilliseconds(pauseMilliseconds is >= 0 and var p ? p : DefaultChunkPauseMilliseconds))
        {
            TimeoutCooldown = TimeSpan.FromSeconds(cooldownSeconds is >= 0 and var c ? Math.Min(c, MaxChunkTimeoutSeconds) : DefaultTimeoutCooldownSeconds),
            ReadBudget = TimeSpan.FromMinutes(readBudgetMinutes is > 0 and var b ? Math.Min(b, MaxReadBudgetMinutes) : DefaultReadBudgetMinutes),
        };
}

/// <summary>
/// ✎ integ-pi-sync-chunked: один синк потоку за раз на джерело даних — синки різних потоків одного джерела стають у чергу
/// (паралельні синки кількох потоків перевантажували спільний SQL Server джерела).
/// </summary>
public sealed class CalcSubjectSyncGate
{
    private readonly ConcurrentDictionary<int, SourceQueue> gates = new();

    private readonly ConcurrentDictionary<int, Task> abandoned = new();

    /// <summary>Спільний на процес (задачі синку виконує один процес-виконавець).</summary>
    public static CalcSubjectSyncGate Shared { get; } = new();

    /// <summary>Чекає черги джерела; звільнення — <see cref="IDisposable.Dispose"/>.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IDisposable> EnterAsync(int dataSourceId, CancellationToken ct) => EnterAsync(dataSourceId, false, ct);

    /// <summary>
    /// ✎ all1217-pi-data-flow: скільки синків попереду в черзі джерела для нового очікувача (той, що читає, + ті, хто стоїть
    /// раніше); <c>null</c> — черга вільна, чекати не доведеться.
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="priority">Запущено людиною (стає перед синками розкладу).</param>
    public int? Ahead(int dataSourceId, bool priority)
        => gates.TryGetValue(dataSourceId, out var gate) ? gate.Ahead(priority) : null;

    /// <summary>
    /// ✎ integ-pi-read-architecture: черга джерела з пріоритетом — синк, запущений людиною (<paramref name="priority"/>), стає
    /// перед синками розкладу, що ще чекають (той, що вже читає, не переривається).
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="priority">Запущено людиною.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IDisposable> EnterAsync(int dataSourceId, bool priority, CancellationToken ct)
    {
        var gate = gates.GetOrAdd(dataSourceId, _ => new SourceQueue());
        await gate.EnterAsync(priority, ct).ConfigureAwait(false);
        return new Release(gate);
    }

    /// <summary>
    /// ✎ огляд #1171 M1: скасоване читання джерела — чекає його фактичного завершення до <paramref name="limit"/>; не завершилось —
    /// джерело памʼятає його (<see cref="WaitIdleAsync"/>), доки воно не завершиться.
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="read">Скасоване читання.</param>
    /// <param name="limit">Межа очікування.</param>
    /// <param name="ct">Скасування синку: читання все одно памʼятається як покинуте, далі — <see cref="OperationCanceledException"/>.</param>
    /// <returns>Чи завершилось.</returns>
    public async Task<bool> AbandonAsync(int dataSourceId, Task read, TimeSpan limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (await Task.WhenAny(read, Task.Delay(limit, ct)).ConfigureAwait(false) == read)
        {
            return true;
        }

        Remember(dataSourceId, read);
        ct.ThrowIfCancellationRequested();
        return false;
    }

    /// <summary>
    /// ✎ debts-1216-pi: читання джерела, яке синк покинув БЕЗ очікування (синк скасовано ззовні), — джерело памʼятає його
    /// (<see cref="WaitIdleAsync"/>), доки воно не завершиться: черга й лок джерела вже звільнені, і наступний синк інакше
    /// відкрив би новий запит поверх ще живого (два сеанси PI SQL на одне джерело).
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="read">Покинуте читання.</param>
    public void Remember(int dataSourceId, Task read)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (read.IsCompleted)
        {
            return;
        }

        abandoned[dataSourceId] = read;
        _ = read.ContinueWith(
            t => abandoned.TryRemove(KeyValuePair.Create(dataSourceId, t)), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Чекає завершення покинутого читання джерела до <paramref name="limit"/>; <c>false</c> — воно ще триває.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="limit">Межа очікування.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<bool> WaitIdleAsync(int dataSourceId, TimeSpan limit, CancellationToken ct)
    {
        if (!abandoned.TryGetValue(dataSourceId, out var read) || read.IsCompleted)
        {
            return true;
        }

        var done = await Task.WhenAny(read, Task.Delay(limit, ct)).ConfigureAwait(false) == read;
        ct.ThrowIfCancellationRequested();
        return done;
    }

    private sealed class Release(SourceQueue gate) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                gate.Exit();
            }
        }
    }

    /// <summary>
    /// ✎ integ-pi-read-architecture: черга одного джерела — один власник; очікувачі з пріоритетом (синк людини) обслуговуються
    /// раніше за очікувачів розкладу, всередині кожної групи — за порядком приходу. Скасований очікувач покидає чергу.
    /// </summary>
    private sealed class SourceQueue
    {
        private readonly Lock sync = new();
        private readonly LinkedList<TaskCompletionSource> high = new();
        private readonly LinkedList<TaskCompletionSource> low = new();
        private bool busy;

        public int? Ahead(bool priority)
        {
            lock (sync)
            {
                return busy ? 1 + high.Count + (priority ? 0 : low.Count) : null;
            }
        }

        public async Task EnterAsync(bool priority, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            TaskCompletionSource waiter;
            LinkedListNode<TaskCompletionSource> node;
            lock (sync)
            {
                if (!busy)
                {
                    busy = true;
                    return;
                }

                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                node = (priority ? high : low).AddLast(waiter);
            }

            using (ct.Register(() => Cancel(node, ct)))
            {
                await waiter.Task.ConfigureAwait(false);
            }
        }

        public void Exit()
        {
            lock (sync)
            {
                var next = high.First ?? low.First;
                if (next is null)
                {
                    busy = false;
                    return;
                }

                next.List!.Remove(next);

                // Черга лишається зайнятою — її отримує наступний (передача без звільнення).
                next.Value.TrySetResult();
            }
        }

        private void Cancel(LinkedListNode<TaskCompletionSource> node, CancellationToken ct)
        {
            lock (sync)
            {
                if (node.List is null)
                {
                    return; // уже отримав чергу — звільнить сам через Dispose
                }

                node.List.Remove(node);
            }

            node.Value.TrySetCanceled(ct);
        }
    }
}

/// <summary>
/// ✎ integ-pi-sync-own-query: джерело синхронізує ІНШИЙ інстанс застосунку (лок бази <see cref="Ports.ICalcSubjectSourceLock"/>
/// зайнятий). Не збій: задача синку відкладається й повторюється, стан потоку не змінюється.
/// </summary>
/// <param name="dataSourceId">Джерело.</param>
public sealed class CalcSubjectSourceBusyException(int dataSourceId)
    : Exception(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Джерело {dataSourceId} синхронізує інший інстанс; синк відкладено."))
{
    /// <summary>Джерело.</summary>
    public int DataSourceId { get; } = dataSourceId;
}
