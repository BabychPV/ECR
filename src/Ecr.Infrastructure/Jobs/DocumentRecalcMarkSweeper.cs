// src/Ecr.Infrastructure/Jobs/DocumentRecalcMarkSweeper.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ integ-recalc-coalesce (AC-3): ставить перерахунок для позначок (<see cref="DocumentRecalcMarks"/>), які лишились без
/// прогону — процес, що рахував документ чи тримав запарковану задачу, зник (збій, перезапуск).
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Позначка «сирота» — лише старша за <see cref="StaleAfter"/> І за вільного лока документа (негайна спроба): живий прогін
/// у будь-якому процесі тримає лок, а запаркована задача, що програє лок, оновлює позначку кожною спробою.
/// </para>
/// <para>
/// ⚠ Постановка — звичайний автоперерахунок після правки (<see cref="ICalculationTrigger.RequestAfterEditAsync(long, PeriodKey, CancellationToken)"/>):
/// та сама ціль і злиття, що й у правки, закриті/затверджені періоди відсіює він сам, а «пропустити, якщо свіжо» не дає
/// зайвого прогону, якщо документ уже порахували. Не вдалося поставити — позначка повертається до наступного проходу.
/// </para>
/// <para>Лише в Api (дочірній процес пулу знімає фонові служби складання Api).</para>
/// </remarks>
public sealed partial class DocumentRecalcMarkSweeper(
    IServiceScopeFactory scopes, ILogger<DocumentRecalcMarkSweeper> logger) : BackgroundService
{
    /// <summary>Вік позначки, після якого вона — кандидат на відновлення.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    /// <summary>Пауза між проходами.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>Скільки позначок за прохід.</summary>
    private const int BatchSize = 500;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
                await using var scope = scopes.CreateAsyncScope();
                await SweepOnceAsync(scope.ServiceProvider, StaleAfter, logger, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Прохід повториться за хвилину; служба не падає від збою бази.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogSweepFailed(logger, ex);
            }
        }
    }

    /// <summary>Один прохід: забирає позначки-сироти й ставить перерахунок.</summary>
    /// <param name="provider">Scope: <see cref="EcrDbContext"/>, <see cref="ICalculationTrigger"/>.</param>
    /// <param name="staleAfter">Вік позначки.</param>
    /// <param name="logger">Журнал; <c>null</c> — без журналу.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки перерахунків поставлено.</returns>
    public static async Task<int> SweepOnceAsync(
        IServiceProvider provider, TimeSpan staleAfter, ILogger? logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var db = provider.GetRequiredService<EcrDbContext>();
        if (!db.Database.IsSqlServer() || db.Database.GetConnectionString() is not { } connectionString)
        {
            return 0;
        }

        var trigger = provider.GetRequiredService<ICalculationTrigger>();
        var stale = await DocumentRecalcMarks.FindStaleAsync(connectionString, staleAfter, BatchSize, ct).ConfigureAwait(false);
        var enqueued = 0;
        foreach (var document in stale.GroupBy(m => m.DocumentId))
        {
            var claimed = await DocumentRecalcMarks
                .ClaimStaleAsync(connectionString, document.Key, [.. document], ct)
                .ConfigureAwait(false);

            foreach (var period in claimed)
            {
                try
                {
                    await trigger.RequestAfterEditAsync(document.Key, new PeriodKey(period), ct).ConfigureAwait(false);
                    enqueued++;
                    if (logger is not null)
                    {
                        LogRecovered(logger, document.Key, period);
                    }
                }
#pragma warning disable CA1031 // Одна невдала постановка не зупиняє прохід: позначка повертається.
                catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    if (logger is not null)
                    {
                        LogRecoverFailed(logger, document.Key, period, ex);
                    }

                    await DocumentRecalcMarks.RestoreAsync(connectionString, document.Key, period, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
        }

        return enqueued;
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Позначка перерахунку документа {DocumentId} за {PeriodKey} лишилась без прогону (процес зник) — перерахунок поставлено знову.")]
    private static partial void LogRecovered(ILogger logger, long documentId, int periodKey);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Позначку перерахунку документа {DocumentId} за {PeriodKey} не вдалося поставити знову; повтор — наступним проходом.")]
    private static partial void LogRecoverFailed(ILogger logger, long documentId, int periodKey, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Прохід позначок перерахунку не вдався; повтор за хвилину.")]
    private static partial void LogSweepFailed(ILogger logger, Exception ex);
}
