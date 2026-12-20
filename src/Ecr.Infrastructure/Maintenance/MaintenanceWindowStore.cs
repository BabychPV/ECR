// src/Ecr.Infrastructure/Maintenance/MaintenanceWindowStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Maintenance;

/// <summary>
/// ✎ project-window stage 7, portion 2 (P3): <see cref="IMaintenanceWindow"/> over the row
/// <see cref="MaintenanceWindowSettings.Key"/> in <c>sys_ecr.SystemSetting</c> with a per-node cache of <see cref="CacheLifetime"/>.
/// </summary>
/// <remarks>
/// ⚠ Read by the gate of EVERY Quartz job and EVERY queue claim (once per polling interval per loop) — without a cache this is
/// a query on every tick. 5 s is the bound within which a state change on another node reaches this one; on this node the state write
/// resets the cache (<see cref="Invalidate"/>).
/// <para>
/// ⛔ Expiry (<see cref="MaintenanceWindowStatus.ExpiresAtUtc"/>) is checked against the clock on every read, including from
/// the cache: a state that expired between two database reads does not hold the pause for another 5 s. A row with an expired state is not
/// deleted — that is the conductor's job (<c>finally</c>, P7); here it simply has no effect, and a log entry is written about it once.
/// </para>
/// <para>
/// ⛔ A database read failure — the last known value (with the same expiry check), without it — "no window": a database
/// that does not respond will not let jobs work anyway, and an eternal pause due to a failure is worse.
/// </para>
/// </remarks>
/// <param name="scopes">Scope factory: the singleton does not hold a database context.</param>
/// <param name="clock">Clock.</param>
/// <param name="logger">Log.</param>
public sealed partial class MaintenanceWindowStore(
    IServiceScopeFactory scopes, IClock clock, ILogger<MaintenanceWindowStore>? logger = null) : IMaintenanceWindow
{
    /// <summary>Per-node cache lifetime.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(5);

    private readonly ILogger log = logger ?? NullLogger<MaintenanceWindowStore>.Instance;
    private readonly object gate = new();
    private (bool Known, MaintenanceWindowStatus? Status) cached;
    private DateTime cachedUntil = DateTime.MinValue;
    private long generation;
    private MaintenanceWindowStatus? reportedExpired;
    private string? reportedUnreadable;

    /// <inheritdoc />
    public async ValueTask<MaintenanceWindowStatus?> ReadAsync(CancellationToken ct)
    {
        long readGeneration;
        lock (gate)
        {
            if (cached.Known && clock.UtcNow < cachedUntil)
            {
                return Effective(cached.Status);
            }

            readGeneration = generation;
        }

        MaintenanceWindowStatus? status;
        try
        {
            status = await ReadRowAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogReadFailed(log, ex);
            lock (gate)
            {
                return Effective(cached.Status);
            }
        }

        lock (gate)
        {
            // A value read BEFORE the cache reset is not overridden by the cache (but the response to this caller is fresh).
            if (readGeneration == generation)
            {
                cached = (true, status);
                cachedUntil = clock.UtcNow + CacheLifetime;
            }

            return Effective(status);
        }
    }

    /// <inheritdoc />
    public void Invalidate()
    {
        lock (gate)
        {
            cached = default;
            cachedUntil = DateTime.MinValue;
            generation++;
        }
    }

    /// <summary>An expired state = no window; about the expiry — one log line per state.</summary>
    private MaintenanceWindowStatus? Effective(MaintenanceWindowStatus? status)
    {
        if (status is null || !status.IsExpiredAt(clock.UtcNow))
        {
            return status;
        }

        if (reportedExpired != status)
        {
            reportedExpired = status;
            LogExpired(log, status.State, status.Year, status.StartsAtUtc, status.ExpiresAtUtc);
        }

        return null;
    }

    private async Task<MaintenanceWindowStatus?> ReadRowAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();

        // ⚠ The table is outside the EF model (08-system-tables.sql), like the rest of the system settings.
        var raw = await db.Database
            .SqlQuery<string?>($"SELECT Value AS [Value] FROM sys_ecr.SystemSetting WHERE [Key] = {MaintenanceWindowSettings.Key}")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var status = MaintenanceWindowSettings.Parse(raw);
        if (status is null && !string.IsNullOrWhiteSpace(raw))
        {
            lock (gate)
            {
                if (!string.Equals(reportedUnreadable, raw, StringComparison.Ordinal))
                {
                    reportedUnreadable = raw;
                    LogUnreadable(log, MaintenanceWindowSettings.Key);
                }
            }
        }

        return status;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Maintenance window: state {State} (year {Year}, from {StartsAtUtc:o}) expired at {ExpiresAtUtc:o} and is no longer in effect; the pause was lifted automatically.")]
    private static partial void LogExpired(ILogger logger, MaintenanceWindowState state, int year, DateTime startsAtUtc, DateTime expiresAtUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Maintenance window: value {Key} is unreadable; assuming there is no window.")]
    private static partial void LogUnreadable(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Maintenance window: could not read the state; the last known value is in effect.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception);
}
