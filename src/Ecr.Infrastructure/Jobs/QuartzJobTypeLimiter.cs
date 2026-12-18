// src/Ecr.Infrastructure/Jobs/QuartzJobTypeLimiter.cs
using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Межа одночасних задач за типом у режимі Quartz (AN-116, P1-06): експорт і імпорт Excel
/// (<see cref="JobLaneMap.IsExcel"/>) — не більше <see cref="ExcelMaxConcurrency"/> на процес;
/// дочірні документні задачі розкладу перерахунку проєкту (<see cref="RecalculationJob.IsFanOutChild"/>) — не більше
/// <see cref="RecalcFanOutMaxConcurrency"/> (F1, WW-02); ✎ PERF-05 (<c>D-564c</c>): усі перерахунки методологій — не більше
/// <see cref="RecalcMaxConcurrent"/>, останнє місце — натисканню людини (<see cref="RecalculationJob.IsManualPress"/>).
/// </summary>
/// <remarks>
/// ⛔ Чому не <c>WithPriority</c> і не <c>[DisallowConcurrentExecution]</c>. Пріоритет триґера в
/// <c>RAMJobStore</c> поступається часу спрацювання, а <c>DisallowConcurrentExecution</c> діє на
/// <c>JobKey</c> — у кожної разової задачі він свій. Лишається межа за ТИПОМ у самому адаптері.
/// <para>
/// ⛔ Задача понад межу НЕ чекає на потоці пулу: <see cref="QuartzJobAdapter"/> ставить їй одноразовий
/// триґер через <see cref="RetryDelay"/> і звільняє потік одразу (той самий прийом, що
/// <c>JobDeferredException</c>, O1). Очікування всередині задачі тримало б потік — рівно те, від чого
/// межа й рятує перерахунок формул.
/// </para>
/// <para>
/// ⛔ Z5-04 / R2-03: черга ЧЕКАЮЧИХ — за порядком надходження (FIFO). Кожна відкладена задача повертається на
/// власному триґері зі своєю фазою, і без порядку вільне місце діставалося тій, чий триґер спрацював першим, а не
/// тій, що чекала найдовше: книга, що стала в чергу першою, могла програвати наступним знову й знову. Тепер
/// відкладена задача записується в чергу при першій відмові (<see cref="TryEnter(Type, string?)"/> за ідентифікатором
/// задачі), а місце дається лише тим, хто в голові черги в межах вільних місць. Очікувач, якого не бачили довше за
/// <see cref="WaiterExpiry"/> (задачу скасовано чи видалено), з черги випадає - інакше мертва голова блокувала б усіх.
/// </para>
/// <para>
/// ⛔ F1 (WW-02, паритет-доказ 13.10). Розклад проєкту на 91 документ ставив 91 задачу одразу, і пул Quartz
/// (16 потоків) брав їх усі паралельно: писання обчислених комірок різних документів ескалювало блокування
/// <c>doc.CellValue</c> до таблиці, і 70 із 91 задач падали <c>ECR-DOC-4091</c>. Межа лише на ДІТЕЙ розкладу:
/// ручний «Перерахувати» документа (без позначки батька) й інкрементний перерахунок після PATCH (інший тип)
/// її не бачать і не стоять за розкладом — це і є пріоритет людини над масовим перерахунком.
/// </para>
/// <para>
/// ✎ CALC-ENGINE-PERF 18.12 (крок 1): звільнене місце БУДИТЬ голову черги чекаючих (<see cref="Park"/>, як
/// <see cref="DocumentRecalcWaiters"/> для лока документа). Доти <c>Release</c> лише зменшував лічильник, і задача поза
/// стелею поверталась лише своїм триґером через 5 с — пропускна здатність ≈ (стеля − 1) / 5 с незалежно від тривалості
/// прогону (аудит, сценарій A3: 381 с на 1 000 прогонів методологій). Триґер лишається запобіжником
/// (<see cref="RetryDelayMsKey"/>, типово 0.5 с) — на випадок розбудження, що загубилось.
/// </para>
/// <para>
/// ⚠ Лічильник — у процесі: режим Quartz — сховище в пам'яті, і задачу виконує той процес, що її
/// поставив. Між інстансами межа не узгоджується (як і решта черги Quartz).
/// </para>
/// </remarks>
/// <param name="excelMaxConcurrency">Межа задач Excel (<see cref="JobLaneMap.ExcelMaxConcurrencyKey"/>); менше за 1 — 1.</param>
/// <param name="time">Годинник для спливу очікувачів; <c>null</c> — системний (лише тести підміняють).</param>
/// <param name="recalcFanOutMaxConcurrency">Межа дітей розкладу перерахунку (<see cref="RecalcFanOutMaxConcurrencyKey"/>); менше за 1 — 1.</param>
/// <param name="recalcMaxConcurrent">
/// ✎ PERF-05 (D-564c): глобальна стеля важких перерахунків (<see cref="RecalcMaxConcurrentKey"/>); 0 — без стелі (лише ручна
/// збірка в тестах; конфігурація дає щонайменше 1).
/// </param>
public sealed class QuartzJobTypeLimiter(
    int excelMaxConcurrency,
    TimeProvider? time = null,
    int recalcFanOutMaxConcurrency = QuartzJobTypeLimiter.DefaultRecalcFanOutMaxConcurrency,
    int recalcMaxConcurrent = 0)
{
    /// <summary>
    /// ✎ PERF-05/10 (аудит PERF1000 21.11, рішення людини §6 п. 3; <c>D-564c</c>): ОДНА стеля на всі важкі перерахунки —
    /// задачі лейна <c>recalc</c> (ручні, авто, каскадні, діти розкладу, проходи читачів), що ВИКОНУЮТЬСЯ одночасно на весь пул
    /// процесів (у черзі в базі — лічильник у базі під тим самим applock, що межа дітей; у Quartz — у процесі).
    /// </summary>
    /// <remarks>
    /// Межа дітей розкладу (<see cref="RecalcFanOutMaxConcurrencyKey"/>) лишається ВКЛАДЕНОЮ: дитина займає одне місце і в
    /// глобальній стелі, і в межі дітей (подвійного рахунку немає — це дві межі над одним рядком). Останнє місце глобальної
    /// стелі (якщо вона ≥ 2) — лише для ручного перерахунку (задача людини): системна робота (авто, каскад, діти, кроки
    /// ланцюжків) бере не більше «стеля − 1», тож людина чекає щонайбільше одного кроку, а не всієї системної хвилі (D-561 (з)).
    /// Рекомендоване значення — max(2, ядра SQL ÷ 4) (5 на 20 ядрах); разом із MAXDOP 4 (інструкція встановлення) —
    /// ≈ стеля × <c>Calculations:MaxParallelism</c> важких сеансів SQL.
    /// </remarks>
    public const string RecalcMaxConcurrentKey = "Jobs:Recalculation:MaxConcurrent";

    /// <summary>Глобальна стеля, коли ключ не задано: 5 — max(2, 20 ядер SQL ÷ 4) профілю замовника (аудит PERF1000 §2.4).</summary>
    public const int DefaultRecalcMaxConcurrent = 5;

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 3, лише конфігурація): необов'язковий режим «стеля від ядер SQL». Значення — дільник
    /// <c>N</c>: коли <see cref="RecalcMaxConcurrentKey"/> НЕ задано, стеля = max(2, ядра SQL Server ÷ N) (ядра — з
    /// <c>sys.dm_os_sys_info.cpu_count</c> на старті). Не задано або 0 — як було: <see cref="DefaultRecalcMaxConcurrent"/>.
    /// Явний <see cref="RecalcMaxConcurrentKey"/> завжди перемагає.
    /// </summary>
    public const string RecalcMaxConcurrentPerSqlCoresKey = "Jobs:Recalculation:MaxConcurrentPerSqlCores";

    /// <summary>
    /// ✎ CALC-ENGINE-PERF (крок 3): верхня межа стелі, виведеної від ядер SQL (<see cref="RecalcMaxConcurrentPerSqlCoresKey"/>);
    /// не задано — <see cref="DefaultRecalcMaxConcurrentFromCoresCap"/>.
    /// </summary>
    public const string RecalcMaxConcurrentFromCoresCapKey = "Jobs:Recalculation:MaxConcurrentFromCoresCap";

    /// <summary>Верхня межа стелі від ядер SQL, коли ключ не задано (аудит: на 16 місцях уже видно <c>THREADPOOL</c>).</summary>
    public const int DefaultRecalcMaxConcurrentFromCoresCap = 16;

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 4, лише конфігурація): скільки місць глобальної стелі тримати для ІНТЕРАКТИВНИХ
    /// перерахунків — натискання людини й автоперерахунку після її правки (ціль <c>…-auto</c>). Масова робота (PI, відкриття
    /// періоду, розклад, каскад) бере не більше «стеля − N». Типово 0 — як було (<c>D-561</c>/<c>D-564c</c>): FIFO, останнє
    /// місце — лише натисканню людини, автоперерахунок після правки — у загальній черзі.
    /// </summary>
    public const string InteractiveReservedKey = "Jobs:Recalculation:InteractiveReserved";

    /// <summary>Ключ кількості потоків пулу Quartz.</summary>
    public const string ThreadCountKey = "Jobs:Quartz:ThreadCount";

    /// <summary>Потоків пулу Quartz, коли ключ не задано (вбудоване значення Quartz — 10).</summary>
    public const int DefaultThreadCount = 16;

    /// <summary>Ключ межі одночасних дочірніх задач розкладу перерахунку проєкту (F1).</summary>
    /// <remarks>
    /// ✎ PSS-02 (аудит 20.11, <c>D-561</c>): той самий ключ і те саме значення діють і в режимі черги в базі — claim
    /// лейна <c>recalc</c> (<see cref="DbJobQueue.FanOutCapPrologue"/>) бере дитину розкладу лише поки їх виконується менше
    /// за межу, на ВСІ процеси пулу воркерів разом (лічильник у базі, не в процесі). Ручний перерахунок, автоперерахунок і
    /// залежні межу не бачать і обганяють дітей (відхід від <c>D-232</c>/<c>D-473</c>, рішення людини). У воркері ключ читає
    /// дочірній процес (<c>worker.settings.json</c>, файл майданчика, <c>ECR_Jobs__Recalculation__FanOutMaxConcurrency</c>).
    /// ✎ Огляд L10: діє значення процесу, що бере лейн <c>recalc</c> (у режимі Worker — дочірній, інакше Api); обидва
    /// його одночасно не беруть (<see cref="JobLaneMap.ApiLanes"/>), тож розбіжність значень Api і воркера двох меж не дає —
    /// значення Api в режимі Worker просто не діє (див. D-561, інструкцію встановлення §2.6). Огляд M4: під межею й системні
    /// залежні, поки діє розклад.
    /// </remarks>
    public const string RecalcFanOutMaxConcurrencyKey = "Jobs:Recalculation:FanOutMaxConcurrency";

    /// <summary>
    /// Межа дітей розкладу, коли ключ не задано: чотири документи одночасно — стільки, скільки слотів у черги
    /// в базі (<c>JobWorkerOptions.MaxConcurrency</c>), тож режими Quartz і Database ведуть себе однаково.
    /// ✎ PSS-02: у пулі воркерів (10 процесів × до 4 гілок оркестратора) — ≈ 16 важких сеансів SQL на річний розклад
    /// замість ≈ 40, що давали очікування <c>RESOURCE_SEMAPHORE</c> на стенді.
    /// </summary>
    public const int DefaultRecalcFanOutMaxConcurrency = 4;

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 1): ключ запасної паузи повтору задачі, що не вмістилася в межу, у мілісекундах.
    /// Звільнення місця будить голову черги саме (<see cref="Park"/>); пауза — лише запобіжник загубленого розбудження.
    /// </summary>
    public const string RetryDelayMsKey = "Jobs:Quartz:LimitRetryDelayMs";

    /// <summary>
    /// Через скільки повторити задачу, що не вмістилася в межу, коли ключ не задано: 0.5 с (було 5 с — тоді це був
    /// єдиний шлях повернення задачі, і він обмежував пропускну здатність черги).
    /// </summary>
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly TimeProvider clock = time ?? TimeProvider.System;

    /// <summary>Запарковані задачі (відкладені за межею): ідентифікатор → розбудження.</summary>
    private readonly ConcurrentDictionary<string, Func<Task<bool>>> parked = new(StringComparer.Ordinal);

    /// <summary>Наскрізний номер звільнення місця (будь-якої межі) у процесі.</summary>
    private long releases;

    private readonly Gate excel = new(excelMaxConcurrency);
    private readonly Gate fanOut = new(recalcFanOutMaxConcurrency);
    private readonly Gate? heavy = recalcMaxConcurrent > 0 ? new Gate(recalcMaxConcurrent) : null;

    /// <summary>✎ PERF-05: глобальна стеля важких перерахунків; 0 — без стелі (ручна збірка).</summary>
    public int RecalcMaxConcurrent => heavy?.Max ?? 0;

    /// <summary>✎ PERF-05: скільки важких перерахунків виконується зараз (режим Quartz).</summary>
    public int RecalcRunning => heavy?.Running ?? 0;

    /// <summary>Межа одночасних задач Excel.</summary>
    public int ExcelMaxConcurrency => excel.Max;

    /// <summary>Межа одночасних дочірніх задач розкладу перерахунку.</summary>
    public int RecalcFanOutMaxConcurrency => fanOut.Max;

    /// <summary>
    /// ✎ CALC-ENGINE-PERF (крок 4): місця стелі для інтерактивних перерахунків (<see cref="InteractiveReservedKey"/>);
    /// 0 — як було.
    /// </summary>
    public int InteractiveReserved { get; init; }

    /// <summary>Інтерактивний резерв з конфігурації; не задано чи недійсне — 0 (як було).</summary>
    /// <param name="configuration">Конфігурація.</param>
    public static int ReadInteractiveReserved(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return int.TryParse(configuration[InteractiveReservedKey], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
               && value >= 0
            ? value
            : 0;
    }

    /// <summary>
    /// ✎ CALC-ENGINE-PERF (крок 4): ціль автоперерахунку після правки людини (<c>doc{id}-p{p}-auto</c>, <c>…-auto-s{аркуш}</c>);
    /// роздільник Quartz наприкінці префікса ідентифікатора не заважає.
    /// </summary>
    /// <param name="target">Ціль задачі (<c>TargetKey</c> або префікс ідентифікатора Quartz).</param>
    public static bool IsAfterEditTarget(string? target)
    {
        if (string.IsNullOrEmpty(target))
        {
            return false;
        }

        var key = target.TrimEnd('~');
        return key.EndsWith("-auto", StringComparison.Ordinal) || key.Contains("-auto-s", StringComparison.Ordinal);
    }

    /// <summary>Затримка повтору задачі понад межу; лише тести підміняють.</summary>
    public TimeSpan RetryDelay { get; init; } = DefaultRetryDelay;

    /// <summary>Скільки задач Excel виконується зараз.</summary>
    public int ExcelRunning => excel.Running;

    /// <summary>Скільки задач Excel чекає місця в черзі зараз.</summary>
    public int ExcelWaiting => excel.Waiting;

    /// <summary>Скільки дітей розкладу перерахунку виконується зараз.</summary>
    public int RecalcFanOutRunning => fanOut.Running;

    /// <summary>Скільки дітей розкладу перерахунку чекає місця в черзі зараз.</summary>
    public int RecalcFanOutWaiting => fanOut.Waiting;

    /// <summary>
    /// Скільки очікувач може не з'являтись, лишаючись у черзі: кілька затримок повтору (<see cref="RetryDelay"/>),
    /// не менше 30 с - запас на зайнятий пул потоків.
    /// </summary>
    public TimeSpan WaiterExpiry => TimeSpan.FromTicks(Math.Max(RetryDelay.Ticks * 4, TimeSpan.FromSeconds(30).Ticks));

    /// <summary>
    /// ✎ CALC-ENGINE-PERF (крок 1): номер звільнення місця в процесі. Задача читає його ДО <see cref="TryEnter(Type, string?, bool, bool)"/>
    /// і віддає в <see cref="Park"/>: звільнення між відмовою і паркуванням не губиться.
    /// </summary>
    public long ReleaseGeneration => Interlocked.Read(ref releases);

    /// <summary>Скільки задач запарковано до звільнення місця (тести, метрики).</summary>
    public int ParkedCount => parked.Count;

    /// <summary>
    /// ✎ CALC-ENGINE-PERF (крок 1): паркує задачу, відкладену за межею, до звільнення місця. Звільнення будить голову черги
    /// чекаючих своєї межі (стільки перших, скільки вільних місць), а не всіх: черговість FIFO та сама, двох на одне місце не
    /// будить. Якщо звільнення вже сталося після <paramref name="seenGeneration"/> і задача зараз у голові — будить одразу.
    /// </summary>
    /// <param name="jobId">Ідентифікатор задачі (той самий, що в <see cref="TryEnter(Type, string?, bool, bool)"/>).</param>
    /// <param name="seenGeneration"><see cref="ReleaseGeneration"/>, прочитаний до спроби місця.</param>
    /// <param name="wake">Розбудження (перенос триґера-запобіжника на «зараз»); <c>false</c> — задачі вже немає.</param>
    public void Park(string jobId, long seenGeneration, Func<Task<bool>> wake)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(wake);

        parked[jobId] = wake;
        if (ReleaseGeneration != seenGeneration
            && (excel.IsHead(jobId) || fanOut.IsHead(jobId) || (heavy?.IsHead(jobId) ?? false))
            && parked.TryRemove(new KeyValuePair<string, Func<Task<bool>>>(jobId, wake)))
        {
            _ = FireAsync(wake);
        }
    }

    /// <summary>Запасна пауза повтору з конфігурації (<see cref="RetryDelayMsKey"/>); не задано чи недійсне — <see cref="DefaultRetryDelay"/>.</summary>
    /// <remarks>Недійсне значення старт зупиняє раніше (<c>EcrConfigurationValidation.Integers</c>).</remarks>
    public static TimeSpan ReadRetryDelay(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return int.TryParse(configuration[RetryDelayMsKey], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
               && value >= 1
            ? TimeSpan.FromMilliseconds(value)
            : DefaultRetryDelay;
    }

    /// <summary>Місце межі <paramref name="gate"/> звільнено: номер +1 і розбудження запаркованих у голові її черги.</summary>
    private void Released(Gate gate)
    {
        Interlocked.Increment(ref releases);
        if (parked.IsEmpty)
        {
            return;
        }

        foreach (var jobId in gate.Heads())
        {
            if (parked.TryRemove(jobId, out var wake))
            {
                _ = FireAsync(wake);
            }
        }
    }

    private static async Task FireAsync(Func<Task<bool>> wake)
    {
        try
        {
            await wake().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Розбудження — лише швидкий шлях: збій лишає задачу на її триґері-запобіжнику.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>Потоків пулу Quartz з конфігурації; не задано чи недійсне — <see cref="DefaultThreadCount"/>.</summary>
    /// <remarks>Недійсне значення старт зупиняє раніше (<c>EcrConfigurationValidation.Integers</c>).</remarks>
    public static int ReadThreadCount(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return int.TryParse(configuration[ThreadCountKey], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
               && value >= 1
            ? value
            : DefaultThreadCount;
    }

    /// <summary>Межа дітей розкладу перерахунку з конфігурації; не задано чи недійсне — <see cref="DefaultRecalcFanOutMaxConcurrency"/>.</summary>
    /// <remarks>Недійсне значення старт зупиняє раніше (<c>EcrConfigurationValidation.Integers</c>).</remarks>
    public static int ReadRecalcFanOutMaxConcurrency(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return int.TryParse(
                   configuration[RecalcFanOutMaxConcurrencyKey], NumberStyles.Integer, CultureInfo.InvariantCulture,
                   out var value)
               && value >= 1
            ? value
            : DefaultRecalcFanOutMaxConcurrency;
    }

    /// <summary>✎ PERF-05: глобальна стеля з конфігурації; не задано чи недійсне — <see cref="DefaultRecalcMaxConcurrent"/>.</summary>
    /// <remarks>Недійсне значення старт зупиняє раніше (<c>EcrConfigurationValidation.Integers</c>, <c>WorkerConfigurationValidation</c>).</remarks>
    public static int ReadRecalcMaxConcurrent(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return int.TryParse(
                   configuration[RecalcMaxConcurrentKey], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
               && value >= 1
            ? value
            : DefaultRecalcMaxConcurrent;
    }

    /// <summary>
    /// ✎ CALC-ENGINE-PERF (крок 3): глобальна стеля з урахуванням необов'язкового режиму «від ядер SQL». Явний
    /// <see cref="RecalcMaxConcurrentKey"/> — як є; інакше, якщо задано <see cref="RecalcMaxConcurrentPerSqlCoresKey"/> ≥ 1 і
    /// ядра відомі, — max(2, ядра ÷ дільник), не більше <see cref="RecalcMaxConcurrentFromCoresCapKey"/>; інакше —
    /// <see cref="DefaultRecalcMaxConcurrent"/> (типова поведінка не змінилась).
    /// </summary>
    /// <param name="configuration">Конфігурація.</param>
    /// <param name="sqlCores">Ядра SQL Server; викликається лише в режимі «від ядер»; <c>null</c> — невідомо (немає права, збій).</param>
    public static int ResolveRecalcMaxConcurrent(IConfiguration configuration, Func<int?> sqlCores)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(sqlCores);

        if (int.TryParse(configuration[RecalcMaxConcurrentKey], NumberStyles.Integer, CultureInfo.InvariantCulture, out var explicitCap)
            && explicitCap >= 1)
        {
            return explicitCap;
        }

        if (!int.TryParse(
                configuration[RecalcMaxConcurrentPerSqlCoresKey], NumberStyles.Integer, CultureInfo.InvariantCulture, out var divisor)
            || divisor < 1
            || sqlCores() is not { } cores
            || cores < 1)
        {
            return DefaultRecalcMaxConcurrent;
        }

        var top = int.TryParse(
                      configuration[RecalcMaxConcurrentFromCoresCapKey], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cap)
                  && cap >= 2
            ? cap
            : DefaultRecalcMaxConcurrentFromCoresCap;
        return Math.Min(top, Math.Max(2, cores / divisor));
    }

    /// <summary>
    /// ✎ PERF-05: що сказати на старті про межу дітей розкладу проти глобальної стелі. Межа дітей не менша за стелю — дітей
    /// фактично не більше «стеля − 1» (останнє місце — ручному): Information, не попередження.
    /// </summary>
    /// <param name="fanOutCap">Межа дітей.</param>
    /// <param name="globalCap">Глобальна стеля.</param>
    public static string? GlobalCapNote(int fanOutCap, int globalCap)
        => globalCap >= 1 && fanOutCap >= globalCap
            ? string.Format(
                CultureInfo.InvariantCulture,
                "{0} = {1} ≥ {2} = {3}: дітей розкладу одночасно не більше {4} — глобальна стеля важких перерахунків тримає останнє "
                + "місце для ручного перерахунку (D-564c).",
                RecalcFanOutMaxConcurrencyKey, fanOutCap, RecalcMaxConcurrentKey, globalCap, Math.Max(1, globalCap - 1))
            : null;

    /// <summary>
    /// ✎ L1b / D2 (стенд Land 21.11): що сказати на старті про межу дітей розкладу проти місць виконавця перерахунку.
    /// </summary>
    /// <param name="fanOutCap">Межа дітей (<see cref="RecalcFanOutMaxConcurrencyKey"/>).</param>
    /// <param name="slots">Місць виконавця, що бере лейн перерахунку.</param>
    /// <param name="slotsKey">Ключ/опис місць для тексту.</param>
    /// <param name="lastSlotReserved">
    /// Виконавець сам тримає останнє місце не для дітей (<c>JobWorker</c> з кількома місцями, <c>JobWorker.ReservesLastSlot</c>).
    /// </param>
    /// <returns>
    /// <c>Warning</c> — лише коли резерв неможливий (Quartz, пул процесів по одному місцю, одне місце) і межа ≥ місць: діти
    /// можуть зайняти всі місця, і ручний та авто перерахунок чекатимуть (D-561 каже — обганяють). <c>Information</c> — коли
    /// межа ≥ місць, але резерв діє: це безпечно, лише межа фактично <c>місця − 1</c> (каже, скільки дітей насправді). Межа
    /// менша за місця — обидва <c>null</c>.
    /// </returns>
    /// <remarks>
    /// ⛔ Рішення координатора 21.11: не попередження на кожному старті з типовою конфігурацією (InProcess, черга в базі: межа 4,
    /// місць 4) — постійне попередження вчить адміністратора його ігнорувати, а з резервом останнього місця ця конфігурація
    /// коректна.
    /// </remarks>
    public static (string? Warning, string? Information) FanOutCapacity(
        int fanOutCap, int slots, string slotsKey, bool lastSlotReserved)
    {
        if (fanOutCap < slots)
        {
            return (null, null);
        }

        if (lastSlotReserved && slots > 1)
        {
            return (null, string.Format(
                CultureInfo.InvariantCulture,
                "{0} = {1}, місць виконавця перерахунку ({2}) = {3}: дітей розкладу на процес виконується не більше {4} — "
                + "останнє місце виконавець тримає для ручного й автоперерахунку та інших лейнів (D-561).",
                RecalcFanOutMaxConcurrencyKey, fanOutCap, slotsKey, slots, slots - 1));
        }

        return (string.Format(
            CultureInfo.InvariantCulture,
            "{0} = {1} ≥ місць виконавця перерахунку ({2} = {3}), а резерву місця для не-дітей тут немає: діти розкладу "
            + "можуть зайняти всі місця, і ручний та автоперерахунок чекатимуть кінця дитини (D-561 каже — обганяють). "
            + "Знизьте межу до {4} або додайте місць.",
            RecalcFanOutMaxConcurrencyKey, fanOutCap, slotsKey, slots, Math.Max(1, slots - 1)), null);
    }

    /// <summary>
    /// Займає місце для задачі типу <paramref name="jobType"/> без черги (задача без ідентифікатора): див.
    /// <see cref="TryEnter(Type, string?)"/>.
    /// </summary>
    /// <param name="jobType">Тип реалізації задачі.</param>
    /// <returns>Оренда місця або <c>null</c>.</returns>
    public IDisposable? TryEnter(Type jobType) => TryEnter(jobType, jobId: null);

    /// <summary>
    /// Займає місце для задачі типу <paramref name="jobType"/>: тип без межі - завжди (порожня оренда), Excel - якщо
    /// межу не вичерпано І задача в голові черги чекаючих в межах вільних місць. <c>null</c> - місця немає, задачу
    /// слід відкласти (вона записана в чергу за порядком першої відмови).
    /// </summary>
    /// <param name="jobType">Тип реалізації задачі.</param>
    /// <param name="jobId">
    /// Ідентифікатор задачі (<c>JobKey.Name</c>): за ним черга впізнає ту саму задачу при кожному поверненні;
    /// <c>null</c> - задача в чергу не стає (новоприбула, що не вмістилася, просто відкладається).
    /// </param>
    /// <returns>Оренда місця (звільняється <see cref="IDisposable.Dispose"/>) або <c>null</c>.</returns>
    public IDisposable? TryEnter(Type jobType, string? jobId) => TryEnter(jobType, jobId, recalcFanOutChild: false);

    /// <summary>
    /// Те саме, що <see cref="TryEnter(Type, string?)"/>, плюс межа дітей розкладу перерахунку проєкту.
    /// </summary>
    /// <param name="jobType">Тип реалізації задачі.</param>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="recalcFanOutChild">
    /// <c>true</c> — задача є дитиною розкладу перерахунку проєкту (<see cref="RecalculationJob.IsFanOutChild"/>):
    /// вона стає під межу <see cref="RecalcFanOutMaxConcurrency"/> з власною FIFO-чергою.
    /// </param>
    /// <returns>Оренда місця або <c>null</c> — слід відкласти.</returns>
    public IDisposable? TryEnter(Type jobType, string? jobId, bool recalcFanOutChild)
        => TryEnter(jobType, jobId, recalcFanOutChild, manualPress: false);

    /// <summary>
    /// ✎ PERF-05 (огляд M3): те саме, що <see cref="TryEnter(Type, string?, bool)"/>; задача, яку НЕ натиснула людина
    /// (<paramref name="manualPress"/> = <c>false</c>: авто, каскад, діти розкладу, проходи читачів), бере місце глобальної
    /// стелі лише поки зайнято менше за «стеля − 1» — останнє місце в процесі лишається людині, як у черзі в базі.
    /// </summary>
    /// <param name="jobType">Тип реалізації задачі.</param>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="recalcFanOutChild">Дитина розкладу перерахунку проєкту.</param>
    /// <param name="manualPress">Перерахунок, який натиснула людина (<see cref="RecalculationJob.IsManualPress"/>).</param>
    /// <returns>Оренда місця або <c>null</c> — слід відкласти.</returns>
    public IDisposable? TryEnter(Type jobType, string? jobId, bool recalcFanOutChild, bool manualPress)
        => TryEnter(jobType, jobId, recalcFanOutChild, manualPress, afterEdit: false);

    /// <summary>
    /// ✎ CALC-ENGINE-PERF (крок 4): те саме, що <see cref="TryEnter(Type, string?, bool, bool)"/>; з резервом
    /// <see cref="InteractiveReserved"/> ≥ 1 автоперерахунок після правки (<paramref name="afterEdit"/>) теж інтерактивний: бере
    /// всю стелю й не стоїть за масовою чергою, а решта — не більше «стеля − N». Резерв 0 — як було.
    /// </summary>
    /// <param name="jobType">Тип реалізації задачі.</param>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="recalcFanOutChild">Дитина розкладу перерахунку проєкту.</param>
    /// <param name="manualPress">Перерахунок, який натиснула людина.</param>
    /// <param name="afterEdit">Автоперерахунок після правки людини (<see cref="IsAfterEditTarget"/>).</param>
    /// <returns>Оренда місця або <c>null</c> — слід відкласти.</returns>
    public IDisposable? TryEnter(Type jobType, string? jobId, bool recalcFanOutChild, bool manualPress, bool afterEdit)
    {
        ArgumentNullException.ThrowIfNull(jobType);

        if (JobLaneMap.IsExcel(jobType))
        {
            return excel.TryEnter(this, jobId, clock, WaiterExpiry);
        }

        // ✎ PERF-05 (D-564c): кожен перерахунок методологій — під глобальною стелею; дитина розкладу — ще й під своєю межею.
        var heavyApplies = heavy is not null && JobLaneMap.Of(jobType) == Application.Ports.JobLanes.Recalc;
        var interactive = manualPress || (afterEdit && InteractiveReserved > 0);
        var heavySlot = heavyApplies
            ? heavy!.TryEnter(
                this, jobId, clock, WaiterExpiry,
                interactive || heavy.Max < 2 ? heavy.Max : Math.Max(1, heavy.Max - Math.Max(1, InteractiveReserved)),
                jumpQueue: interactive)
            : null;
        if (heavyApplies && heavySlot is null)
        {
            return null;
        }

        if (!recalcFanOutChild)
        {
            return heavySlot ?? new Slot(null);
        }

        var child = fanOut.TryEnter(this, jobId, clock, WaiterExpiry);
        if (child is null)
        {
            heavySlot?.Dispose();
            return null;
        }

        return heavySlot is null ? child : new Pair(heavySlot, child);
    }

    /// <summary>
    /// ✎ perf-phase2 («N попереду» в режимі Quartz): місце задачі в черзі чекаючих глобальної стелі перерахунків — скільки
    /// задач стоїть перед нею, плюс один (1 — наступна; той самий зміст, що <c>JobQueuePosition.Position</c> черги в базі).
    /// <c>null</c> — задача не чекає місця (ще не пробувала, виконується, завершена, стелі немає).
    /// </summary>
    /// <param name="jobId">Ідентифікатор задачі (<c>JobKey.Name</c>).</param>
    public int? RecalcWaitingPosition(string jobId)
    {
        ArgumentNullException.ThrowIfNull(jobId);

        return heavy?.PositionOf(jobId, clock, WaiterExpiry);
    }

    /// <summary>Знімає задачу з черги чекаючих (скасована чи видалена); <c>false</c> - її там не було.</summary>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    public bool Forget(string jobId)
    {
        ArgumentNullException.ThrowIfNull(jobId);

        parked.TryRemove(jobId, out _);
        var removed = excel.Forget(jobId);
        removed = (heavy?.Forget(jobId) ?? false) || removed;
        return fanOut.Forget(jobId) || removed;
    }

    /// <summary>Одна межа: ліміт, лічильник виконуваних і FIFO-черга чекаючих.</summary>
    private sealed class Gate(int max)
    {
        private readonly object sync = new();
        private readonly LinkedList<Waiter> waiters = new();
        private int running;

        public int Max { get; } = Math.Max(1, max);

        public int Running => Volatile.Read(ref running);

        public int Waiting
        {
            get
            {
                lock (sync)
                {
                    return waiters.Count;
                }
            }
        }

        public Slot? TryEnter(
            QuartzJobTypeLimiter owner, string? jobId, TimeProvider clock, TimeSpan expiry, int? limit = null, bool jumpQueue = false)
        {
            lock (sync)
            {
                DropExpired(clock, expiry);

                var free = (limit ?? Max) - Volatile.Read(ref running);
                var node = jobId is null ? null : Find(jobId);

                // Позиція в черзі: скільки чекаючих СТОЇТЬ ПЕРЕД задачею (новоприбула - усі наявні).
                // ✎ PERF-05 (огляд M3): натискання людини не стоїть за системними задачами, що чекають (як прохід «спершу ручні»).
                var ahead = 0;
                for (var current = waiters.First; !jumpQueue && current is not null && current != node; current = current.Next)
                {
                    ahead++;
                }

                if (ahead < free)
                {
                    if (node is not null)
                    {
                        waiters.Remove(node);
                    }

                    Interlocked.Increment(ref running);
                    return new Slot(this, owner);
                }

                if (node is not null)
                {
                    node.Value.SeenAt = clock.GetTimestamp();
                }
                else if (jobId is not null)
                {
                    waiters.AddLast(new Waiter(jobId, clock.GetTimestamp()));
                }

                return null;
            }
        }

        public bool Forget(string jobId)
        {
            lock (sync)
            {
                var node = Find(jobId);
                if (node is null)
                {
                    return false;
                }

                waiters.Remove(node);
                return true;
            }
        }

        public void Release() => Interlocked.Decrement(ref running);

        /// <summary>Перші чекаючі в межах вільних місць (щонайменше один) — кого будити звільненням.</summary>
        public List<string> Heads()
        {
            lock (sync)
            {
                var take = Math.Max(1, Max - Volatile.Read(ref running));
                var heads = new List<string>(Math.Min(take, waiters.Count));
                for (var current = waiters.First; current is not null && heads.Count < take; current = current.Next)
                {
                    heads.Add(current.Value.JobId);
                }

                return heads;
            }
        }

        /// <summary>Задача — серед перших чекаючих у межах вільних місць.</summary>
        public bool IsHead(string jobId) => Heads().Contains(jobId, StringComparer.Ordinal);

        /// <summary>Місце в черзі чекаючих (1 — голова); <c>null</c> — задачі в черзі немає (прострочені не рахуються).</summary>
        public int? PositionOf(string jobId, TimeProvider clock, TimeSpan expiry)
        {
            lock (sync)
            {
                DropExpired(clock, expiry);
                var position = 0;
                for (var current = waiters.First; current is not null; current = current.Next)
                {
                    position++;
                    if (string.Equals(current.Value.JobId, jobId, StringComparison.Ordinal))
                    {
                        return position;
                    }
                }

                return null;
            }
        }

        private LinkedListNode<Waiter>? Find(string jobId)
        {
            for (var current = waiters.First; current is not null; current = current.Next)
            {
                if (string.Equals(current.Value.JobId, jobId, StringComparison.Ordinal))
                {
                    return current;
                }
            }

            return null;
        }

        /// <summary>Прибирає очікувачів, яких не бачили довше за <paramref name="expiry"/>.</summary>
        private void DropExpired(TimeProvider clock, TimeSpan expiry)
        {
            var now = clock.GetTimestamp();

            for (var current = waiters.First; current is not null;)
            {
                var next = current.Next;
                if (clock.GetElapsedTime(current.Value.SeenAt, now) > expiry)
                {
                    waiters.Remove(current);
                }

                current = next;
            }
        }
    }

    /// <summary>Чекаюча задача: ідентифікатор і момент, коли її востаннє бачили.</summary>
    private sealed class Waiter(string jobId, long seenAt)
    {
        public string JobId { get; } = jobId;

        public long SeenAt { get; set; } = seenAt;
    }

    /// <summary>Оренда місця; звільнення ідемпотентне.</summary>
    /// <summary>Два місця разом (глобальна стеля і межа дітей).</summary>
    private sealed class Pair(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            second.Dispose();
            first.Dispose();
        }
    }

    private sealed class Slot(Gate? owner, QuartzJobTypeLimiter? limiter = null) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (owner is not null && Interlocked.Exchange(ref released, 1) == 0)
            {
                owner.Release();
                limiter?.Released(owner);
            }
        }
    }
}
