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
/// ✎ project-window етап 7, порція 2 (P3): <see cref="IMaintenanceWindow"/> над рядком
/// <see cref="MaintenanceWindowSettings.Key"/> у <c>sys_ecr.SystemSetting</c> з кешем на вузол <see cref="CacheLifetime"/>.
/// </summary>
/// <remarks>
/// ⚠ Читають ворота КОЖНОЇ задачі Quartz і КОЖНОГО claim черги (раз на інтервал опитування на цикл) — без кешу це
/// запит на кожен тик. 5 с — межа, за яку зміна стану на іншому вузлі доходить до цього; на цьому вузлі запис стану
/// скидає кеш (<see cref="Invalidate"/>).
/// <para>
/// ⛔ Прострочення (<see cref="MaintenanceWindowStatus.ExpiresAtUtc"/>) звіряється з годинником на кожному читанні, і з
/// кешу теж: стан, що прострочився між двома читаннями бази, не тримає паузу ще 5 с. Рядок із простроченим станом не
/// видаляється — це робота диригента (<c>finally</c>, P7); тут він просто не діє, і про це один раз пишеться журнал.
/// </para>
/// <para>
/// ⛔ Збій читання бази — останнє відоме значення (з тією самою звіркою прострочення), без нього — «вікна немає»: база,
/// що не відповідає, однаково не дасть задачам працювати, а вічна пауза через збій гірша.
/// </para>
/// </remarks>
/// <param name="scopes">Фабрика областей: одиночка не тримає контекст бази.</param>
/// <param name="clock">Годинник.</param>
/// <param name="logger">Журнал.</param>
public sealed partial class MaintenanceWindowStore(
    IServiceScopeFactory scopes, IClock clock, ILogger<MaintenanceWindowStore>? logger = null) : IMaintenanceWindow
{
    /// <summary>Строк кешу на вузол.</summary>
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
            // Значення, прочитане ДО скидання кешу, кеш не перекриває (але відповідь цьому викликачу — свіжа).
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

    /// <summary>Прострочений стан = вікна немає; про прострочення — один рядок журналу на стан.</summary>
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

        // ⚠ Таблиця поза моделлю EF (08-system-tables.sql), як і решта системних налаштувань.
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
