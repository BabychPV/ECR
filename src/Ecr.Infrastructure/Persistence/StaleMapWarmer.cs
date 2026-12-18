using System.Diagnostics;
using Ecr.Domain.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Прогрів карти застарілості (D-430, LP-45): кладе в спільний кеш карти «*» (будь-який автор - саме той ключ, що
/// бере запит переліку без фільтра автора) для ГАРЯЧИХ періодів, щоб перший читач не платив за повний запит
/// (32 с на 202601). Гарячі = календарний поточний і попередній за <c>IClock</c> плюс два найновіші періоди, що
/// мають актуальний прогін.
/// </summary>
/// <remarks>
/// ⛔ Доступу не торкається: карта не залежить від читача (див. <see cref="StaleResultsMapCache"/>); ключі
/// per-author (фільтр «автор правки») не прогріваються - їх бере лише запит із фільтром автора, власним запитом.
/// Помилка періоду не кешується (кеш кладе лише успіх) і лише йде у Warning; прогрів - оптимізація.
/// Один рядок Information на період: період, мс, рядків (без даних).
/// </remarks>
public sealed partial class StaleMapWarmer(
    IServiceScopeFactory scopes, IMemoryCache cache, IClock clock, StaleCountsEpoch epoch, ILogger<StaleMapWarmer> logger)
{
    /// <summary>Скільки найновіших періодів з актуальним прогоном додається до календарних.</summary>
    private const int LatestRunPeriods = 2;

    /// <summary>Вікно SWR записів кільця (LP-45): запис не зникає між рідкими проходами кільця.</summary>
    public static readonly TimeSpan RingWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// AN-155f: стеля паузи між періодами кільця. Після кожного періоду (крім останнього) кільце чекає стільки, скільки
    /// той період зайняв, але не довше за стелю: важкі повні завантаження (Land: 7 підряд, 6,2 млн читань) чергуються з
    /// паузою для читачів, а попадання в кеш (мікросекунди) кільце майже не сповільнюють.
    /// </summary>
    public TimeSpan RingPauseCap { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Очікування паузи кільця (тести підміняють, щоб рахувати паузи без реального часу).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>
    /// Один прохід: прогріває гарячі (або, при <paramref name="ring"/>, ВСІ періоди з актуальним прогоном) послідовно;
    /// повертає перелік успішно оброблених.
    /// </summary>
    /// <param name="ct">Токен скасування (зупинка хоста).</param>
    /// <param name="ring">Прохід кільця: усі Current-періоди, записи з вікном <see cref="RingWindow"/>.</param>
    /// <param name="hotLimit">Скільки найновіших періодів з прогоном додається до календарних (гарячі).</param>
    public async Task<IReadOnlyList<int>> WarmOnceAsync(
        CancellationToken ct, bool ring = false, int hotLimit = LatestRunPeriods)
    {
        var done = new List<int>();
        List<int> periods;
        try
        {
            periods = await HotPeriodsAsync(ring, hotLimit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPeriodsFailed(logger, ex.GetType().Name);
            return done;
        }

        for (var i = 0; i < periods.Count; i++)
        {
            var period = periods[i];
            ct.ThrowIfCancellationRequested();
            var timer = Stopwatch.StartNew();
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();

                // P3 (Аудит): повний запит карти на 202601 після рестарту ~60,7 с упирався в глобальний
                // Database:CommandTimeoutSeconds (60) -> SqlException -2 в ERROR-логу. Стеля - та сама, що в перерахунку
                // (Database:RecalcCommandTimeoutSeconds, типово 180, мін. 30); лише для цього scope, читачі лишаються на 60 с.
                var recalcTimeout = scope.ServiceProvider.GetService<Ecr.Application.Ports.IRecalcCommandTimeout>();
                recalcTimeout?.Apply();
                recalcTimeout?.HoldConnection();

                // Без scopeFactory: SWR вимкнено, завантаження синхронне й single-flight з читачами.
                var rows = await new StaleResultsMapCache(db, cache, clock, epoch, logger)
                    .WarmAsync(period, ct, ring ? RingWindow : null).ConfigureAwait(false);
                LogWarmed(logger, period, timer.ElapsedMilliseconds, rows ?? -1);
                done.Add(period);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogWarmFailed(logger, period, ex.GetType().Name);
            }

            // AN-155f: лише кільце (гарячий прохід - 2-4 періоди, читачі чекають саме на них) і не після останнього.
            if (ring && i < periods.Count - 1 && RingPauseCap > TimeSpan.Zero)
            {
                var spent = timer.Elapsed;
                await Delay(spent < RingPauseCap ? spent : RingPauseCap, ct).ConfigureAwait(false);
            }
        }

        return done;
    }

    private async Task<List<int>> HotPeriodsAsync(bool ring, int hotLimit, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var current = (now.Year * 100) + now.Month;
        var previous = now.Month == 1 ? ((now.Year - 1) * 100) + 12 : current - 1;
        var result = new List<int> { current, previous };

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
        // ⛔ Явна межа (LayerRules): кільце - не більше 120 періодів (10 років), гарячі - hotLimit.
        var withRuns = await db.Database
            .SqlQuery<int>($"""
                SELECT PeriodKey AS [Value]
                FROM calc.CalculationRun
                WHERE Status = N'Current' AND PeriodKey IS NOT NULL
                GROUP BY PeriodKey
                """)
            .OrderByDescending(period => period)
            .Take(ring ? 120 : hotLimit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var period in withRuns)
        {
            if (!result.Contains(period))
            {
                result.Add(period);
            }
        }

        return result;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Прогрів карти застарілості: період {PeriodKey}, {ElapsedMs} мс, рядків {Rows} (-1 - переповнення).")]
    private static partial void LogWarmed(ILogger logger, int periodKey, long elapsedMs, int rows);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Прогрів карти застарілості періоду {PeriodKey} не вдався ({ExceptionType}); кеш не змінено, читач завантажить сам.")]
    private static partial void LogWarmFailed(ILogger logger, int periodKey, string exceptionType);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Прогрів карти застарілості: перелік гарячих періодів не отримано ({ExceptionType}).")]
    private static partial void LogPeriodsFailed(ILogger logger, string exceptionType);
}
