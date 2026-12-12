// src/Ecr.Application/Integration/SourceTestPolicy.cs
namespace Ecr.Application.Integration;

/// <summary>
/// Загальний дедлайн перевірки з'єднання (за id і з форми) — <c>Sources:TestTimeoutSeconds</c>
/// (дефект 2026-12-09 source-test-hang).
/// </summary>
/// <remarks>
/// ⛔ Драйвер PI SQL Client на напіввідкритому сокеті не виконує ні <c>CommandTimeout</c>, ні скасування токена:
/// <c>System.Data.Odbc</c> синхронний, і виклик висів ~11 хв, доки сокет не закрив стек TCP Windows. Тому дедлайн
/// діє ПОВЕРХ адаптера (<see cref="Task.WaitAsync(CancellationToken)"/>): перевірка повертає «тайм-аут» і звільняє
/// замок <see cref="SourceProbeGate"/>, навіть коли драйвер ще висить.
/// </remarks>
/// <param name="Timeout">Скільки чекати перевірку цілком.</param>
public sealed record SourceTestPolicy(TimeSpan Timeout)
{
    /// <summary>Ключ конфігурації.</summary>
    public const string TimeoutSecondsKey = "Sources:TestTimeoutSeconds";

    /// <summary>Типовий дедлайн, с: більше за <c>PiSqlClient:CommandTimeoutSeconds</c> (60) — одна повна спроба встигає.</summary>
    public const int DefaultTimeoutSeconds = 90;

    /// <summary>
    /// Стеля ключа, с. ⚠ Клієнт перериває запит через <c>90 + 15</c> с (<c>sourceTest.ts</c>): більший дедлайн
    /// сервера клієнт однаково не дочекався б.
    /// </summary>
    public const int MaxTimeoutSeconds = DefaultTimeoutSeconds;

    /// <summary>Типова політика.</summary>
    public static SourceTestPolicy Default { get; } = new(TimeSpan.FromSeconds(DefaultTimeoutSeconds));

    /// <summary>Годинник дедлайну; типово — системний (тести підставляють керований).</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Дедлайн у цілих секундах — для тексту «джерело не відповіло за N с».</summary>
    public int TimeoutSeconds => (int)Math.Ceiling(Timeout.TotalSeconds);

    /// <summary>Джерело скасування, що спрацює через <see cref="Timeout"/> за годинником <see cref="Time"/>.</summary>
    public CancellationTokenSource StartDeadline() => new(Timeout, Time);
}
