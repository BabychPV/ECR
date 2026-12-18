// src/Ecr.Infrastructure/Jobs/OutboxRetryJob.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Integration;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-notify-outbox-retry (live 18.12): періодичний прохід черги <c>itg.NotificationOutbox</c> без нової події.
/// </summary>
/// <remarks>
/// Раніше повтор листа чекав або нової події (<c>OutboxFlushJob</c>), або щогодинного зведення; лист із
/// <c>NextAttemptAt</c> висів. Тепер розклад (за замовчуванням щохвилини, ключ <see cref="IntervalMinutesKey"/>) шле
/// усе, що вже можна (<c>Pending</c>, <c>NextAttemptAt ≤ now</c>) — тим самим <see cref="OutboxDispatcher"/>, що й решта
/// відправників (захоплення атомарне, дубля листа немає). Одночасно — один прогін (<c>QuartzJobAdapter</c> має
/// <c>DisallowConcurrentExecution</c>). Крім того, <c>Pending</c> старший за <see cref="ExpiryDaysKey"/> стає
/// <c>Failed</c> з кодом <c>notify.delivery.expired</c> (транспорт так і не налаштовано / лист не доставити).
/// </remarks>
[RunsDuringMaintenance]
public sealed class OutboxRetryJob(OutboxDispatcher dispatcher) : IBackgroundJob
{
    /// <summary>Ключ конфігурації: інтервал у хвилинах (1–59); 0 — вимкнено.</summary>
    public const string IntervalMinutesKey = "Jobs:OutboxRetry:IntervalMinutes";

    /// <summary>Ключ конфігурації: через скільки діб <c>Pending</c> стає <c>Failed</c> (типово 7).</summary>
    public const string ExpiryDaysKey = "Jobs:OutboxRetry:PendingExpiryDays";

    /// <summary>Типовий інтервал, хвилин.</summary>
    public const int DefaultIntervalMinutes = 1;

    /// <summary>Cron розкладу за конфігурацією; <c>null</c> — вимкнено (0). Некоректне значення — типове.</summary>
    public static string? CronFrom(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var minutes = ReadInt(configuration[IntervalMinutesKey], DefaultIntervalMinutes);
        if (minutes == 0)
        {
            return null;
        }

        if (minutes is < 1 or > 59)
        {
            minutes = DefaultIntervalMinutes;
        }

        return string.Create(CultureInfo.InvariantCulture, $"0 0/{minutes} * * * ?");
    }

    /// <summary>Строк очікування <c>Pending</c> за конфігурацією.</summary>
    public static TimeSpan ExpiryFrom(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var days = ReadInt(configuration[ExpiryDaysKey], (int)OutboxDispatcher.DefaultPendingExpiry.TotalDays);
        return days < 1 ? OutboxDispatcher.DefaultPendingExpiry : TimeSpan.FromDays(days);
    }

    private static int ReadInt(string? raw, int fallback)
        => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        => await dispatcher.FlushAsync(payload as string, ct).ConfigureAwait(false); // payload — необов'язковий код події (для вузьких прогонів і тестів)
}
