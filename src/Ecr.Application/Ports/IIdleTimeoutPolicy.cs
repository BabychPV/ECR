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
    /// <summary>Stored value; <c>null</c> — the row does not exist or is not a number.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<int?> ReadIdleTimeoutMinutesAsync(CancellationToken ct);

    /// <summary>Writes the value (insert or update) in the current transaction.</summary>
    /// <param name="minutes">Minutes.</param>
    /// <param name="byUserId">Who changed it.</param>
    /// <param name="at">Moment in UTC.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task WriteIdleTimeoutMinutesAsync(int minutes, int byUserId, DateTime at, CancellationToken ct);

    /// <summary>Raw value of <c>Retention.TechnicalLogDays</c>; <c>null</c> — the row does not exist. Parsing and bounds — <c>SessionSettings.ResolveTechnicalLogRetentionDays</c>.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<string?> ReadTechnicalLogRetentionDaysAsync(CancellationToken ct);

    /// <summary>Writes the <c>sec.LoginAttempt</c> retention period (insert or update) in the current transaction.</summary>
    /// <param name="days">Days.</param>
    /// <param name="byUserId">Who changed it.</param>
    /// <param name="at">Moment in UTC.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task WriteTechnicalLogRetentionDaysAsync(int days, int byUserId, DateTime at, CancellationToken ct);

    /// <summary>Raw value of <c>Retention.AuditMonths</c>; <c>null</c> — the row does not exist. Parsing and bounds — <c>SessionSettings.ResolveAuditRetentionMonths</c>.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<string?> ReadAuditRetentionMonthsAsync(CancellationToken ct);

    /// <summary>Writes the minimum audit depth (insert or update) in the current transaction.</summary>
    /// <param name="months">Months.</param>
    /// <param name="byUserId">Who changed it.</param>
    /// <param name="at">Moment in UTC.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task WriteAuditRetentionMonthsAsync(int months, int byUserId, DateTime at, CancellationToken ct);
}
