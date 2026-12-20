namespace Ecr.Application.Ports;

/// <summary>
/// Current session idle limit (<c>D-471</c>).
/// </summary>
/// <remarks>
/// ⚠ Read on EVERY authenticated request (cookie check), so the value is cached briefly;
/// a change from the screen resets this node's cache immediately (<see cref="Invalidate"/>), other nodes — after the cache lifetime.
/// </remarks>
public interface IIdleTimeoutPolicy
{
    /// <summary>Smallest allowed value in minutes (5; the stand may lower it via configuration).</summary>
    public int MinimumMinutes { get; }

    /// <summary>Current value in minutes (stored or default).</summary>
    /// <param name="ct">Cancellation token.</param>
    public ValueTask<int> GetMinutesAsync(CancellationToken ct);

    /// <summary>Resets the cache after a value change.</summary>
    public void Invalidate();
}

/// <summary>Session settings store (<c>sys_ecr.SystemSetting</c>).</summary>
public interface ISessionSettingsStore
{
    /// <summary>Збережене значення; <c>null</c> — рядка немає або він не число.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<int?> ReadIdleTimeoutMinutesAsync(CancellationToken ct);

    /// <summary>Записує значення (вставка або оновлення) у поточній транзакції.</summary>
    /// <param name="minutes">Хвилини.</param>
    /// <param name="byUserId">Хто змінив.</param>
    /// <param name="at">Момент у UTC.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task WriteIdleTimeoutMinutesAsync(int minutes, int byUserId, DateTime at, CancellationToken ct);

    /// <summary>Сире значення <c>Retention.TechnicalLogDays</c>; <c>null</c> — рядка немає. Розбір і межі — <c>SessionSettings.ResolveTechnicalLogRetentionDays</c>.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<string?> ReadTechnicalLogRetentionDaysAsync(CancellationToken ct);

    /// <summary>Записує строк зберігання <c>sec.LoginAttempt</c> (вставка або оновлення) у поточній транзакції.</summary>
    /// <param name="days">Дні.</param>
    /// <param name="byUserId">Хто змінив.</param>
    /// <param name="at">Момент у UTC.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task WriteTechnicalLogRetentionDaysAsync(int days, int byUserId, DateTime at, CancellationToken ct);

    /// <summary>Сире значення <c>Retention.AuditMonths</c>; <c>null</c> — рядка немає. Розбір і межі — <c>SessionSettings.ResolveAuditRetentionMonths</c>.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<string?> ReadAuditRetentionMonthsAsync(CancellationToken ct);

    /// <summary>Записує мінімальну глибину аудиту (вставка або оновлення) у поточній транзакції.</summary>
    /// <param name="months">Місяці.</param>
    /// <param name="byUserId">Хто змінив.</param>
    /// <param name="at">Момент у UTC.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task WriteAuditRetentionMonthsAsync(int months, int byUserId, DateTime at, CancellationToken ct);
}
