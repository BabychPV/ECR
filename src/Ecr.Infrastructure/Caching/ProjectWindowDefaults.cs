using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// ✎ project-window (етап 2): системне типове зміщення вікна проєкту (<c>Projects.WindowOffsetDays</c>,
/// <c>sys_ecr.SystemSetting</c>) з коротким кешем на вузол — той самий прийом, що <c>IdleTimeoutPolicy</c>.
/// </summary>
/// <remarks>
/// ⛔ Значення читається на шляху КОЖНОЇ правки комірки (стан періоду проєкту, що успадковує типове), а храповик
/// <c>PatchCellsQueryCountTests</c> не дозволяє ні додаткового звернення, ні розкиду між теплими запитами. Тому кеш
/// оновлюється У ФОНІ: прострочене значення віддається одразу, а перечитування йде окремою задачею без контексту
/// виконання запиту (<see cref="ExecutionContext.SuppressFlow"/>), тож не потрапляє ні в його час, ні в його лічильник
/// звернень. Синхронно читає лише найперший запит вузла (кешу ще немає).
/// <para>
/// ⚠ Строк кешу — 60 с: зміна на іншому вузлі діє не пізніше ніж за хвилину (і ще один запит), без перезапуску;
/// збереження на цьому вузлі скидає кеш одразу (<see cref="Invalidate"/>).
/// </para>
/// <para>
/// ⛔ Збій читання бази не ламає рішення: діє останнє відоме значення, а без нього — типове (90 днів; було 45, те саме число, що доти
/// стояло DEFAULT-ом колонки проєкту).
/// </para>
/// </remarks>
/// <param name="scopes">Фабрика областей: одиночка не тримає контекст бази.</param>
/// <param name="clock">Годинник.</param>
public sealed class ProjectWindowDefaults(IServiceScopeFactory scopes, Domain.Abstractions.IClock clock) : IProjectWindowDefaults
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private (int Offset, bool AutoReopen)? _cached;
    private DateTime _expiresAt = DateTime.MinValue;
    private bool _refreshing;
    private long _generation;

    /// <inheritdoc />
    public async ValueTask<int> GetSystemOffsetDaysAsync(CancellationToken ct)
        => (await GetAsync(ct).ConfigureAwait(false)).Offset;

    /// <inheritdoc />
    /// <remarks>✎ project-window (етап 2): той самий кеш і те саме читання, що й зміщення (одним запитом).</remarks>
    public async ValueTask<bool> GetYearEndAutoReopenAsync(CancellationToken ct)
        => (await GetAsync(ct).ConfigureAwait(false)).AutoReopen;

    private async ValueTask<(int Offset, bool AutoReopen)> GetAsync(CancellationToken ct)
    {
        long generation;
        lock (_gate)
        {
            if (_cached is { } known)
            {
                if (clock.UtcNow >= _expiresAt && !_refreshing)
                {
                    _refreshing = true;
                    StartBackgroundRefresh(_generation);
                }

                return known;
            }

            generation = _generation;
        }

        (int Offset, bool AutoReopen) value;
        try
        {
            value = await ReadAsync(ct).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            return (ProjectWindowSettings.DefaultOffsetDays, true);
        }

        Store(value, generation);
        return value;
    }

    /// <inheritdoc />
    public void Invalidate()
    {
        lock (_gate)
        {
            _cached = null;
            _expiresAt = DateTime.MinValue;
            _refreshing = false;
            _generation++;
        }
    }

    /// <summary>Сире значення з бази → чинне (<see cref="ProjectWindowSettings.Parse"/>).</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<int> ReadAsync(EcrDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        // ⚠ Таблиця поза моделлю EF (08-system-tables.sql), як і налаштування сеансу (SessionSettingsStore).
        var raw = await db.Database
            .SqlQuery<string?>($"SELECT Value AS [Value] FROM sys_ecr.SystemSetting WHERE [Key] = {ProjectWindowSettings.OffsetDaysKey}")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return ProjectWindowSettings.Parse(raw);
    }

    /// <summary>
    /// ✎ project-window (етап 2): обидва налаштування вікна одним запитом — зміщення й перемикач автоповернення.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<(int Offset, bool AutoReopen)> ReadSettingsAsync(EcrDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        // ⚠ Take — правило 6 (ToList лише з межею); OrderBy перед ним обов'язковий: Take без OrderBy — попередження EF, яке
        // тестовий хост робить збоєм (EfWarningGuard), а збій читання тихо давав вбудоване типове зміщення.
        var rows = await db.Database
            .SqlQuery<SettingRow>(
                $"SELECT [Key] AS [Key], Value AS [Value] FROM sys_ecr.SystemSetting WHERE [Key] IN ({ProjectWindowSettings.OffsetDaysKey}, {ProjectWindowSettings.YearEndAutoReopenKey})")
            .OrderBy(r => r.Key)
            .Take(2)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        string? Of(string key) => rows.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.Ordinal))?.Value;

        return (ProjectWindowSettings.Parse(Of(ProjectWindowSettings.OffsetDaysKey)),
                ProjectWindowSettings.ParseFlag(Of(ProjectWindowSettings.YearEndAutoReopenKey)));
    }

    private async Task<(int Offset, bool AutoReopen)> ReadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await ReadSettingsAsync(scope.ServiceProvider.GetRequiredService<EcrDbContext>(), ct).ConfigureAwait(false);
    }

    private void Store((int Offset, bool AutoReopen) value, long generation)
    {
        lock (_gate)
        {
            // Значення, прочитане ДО скидання кешу, не перекриває скидання.
            if (generation != _generation)
            {
                return;
            }

            _cached = value;
            _expiresAt = clock.UtcNow + CacheLifetime;
            _refreshing = false;
        }
    }

    private void StartBackgroundRefresh(long generation)
    {
        // ⛔ Без потоку контексту виконання: AsyncLocal запиту (кореляція, лічильники звернень тестів) не переходить у
        // фонове читання.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    Store(await ReadAsync(CancellationToken.None).ConfigureAwait(false), generation);
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    // Наступний запит спробує знову; доти — останнє відоме значення.
                }
                finally
                {
                    lock (_gate)
                    {
                        _refreshing = false;
                    }
                }
            });
        }
    }

    /// <summary>Рядок налаштування для читання двох ключів одним запитом.</summary>
    public sealed class SettingRow
    {
        public string Key { get; set; } = string.Empty;

        public string? Value { get; set; }
    }
}
