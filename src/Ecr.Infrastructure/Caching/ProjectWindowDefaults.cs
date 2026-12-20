using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// ✎ project-window (stage 2): the system default project window offset (<c>Projects.WindowOffsetDays</c>,
/// <c>sys_ecr.SystemSetting</c>) with a short per-node cache — the same technique as <c>IdleTimeoutPolicy</c>.
/// </summary>
/// <remarks>
/// ⛔ The value is read on the path of EVERY cell edit (the state of a project period that inherits the default), and the
/// <c>PatchCellsQueryCountTests</c> ratchet allows neither an extra round trip nor a spread between warm requests. So the cache
/// is refreshed IN THE BACKGROUND: a stale value is returned immediately, and the re-read runs as a separate task outside the request
/// execution context (<see cref="ExecutionContext.SuppressFlow"/>), so it falls into neither its time nor its round-trip
/// counter. Only the very first request of a node (no cache yet) reads synchronously.
/// <para>
/// ⚠ Cache lifetime is 60 s: a change on another node takes effect within a minute at most (plus one more request), without a restart;
/// a save on this node resets the cache immediately (<see cref="Invalidate"/>).
/// </para>
/// <para>
/// ⛔ A database read failure does not break the decision: the last known value applies, and without it — the default (90 days; it was 45, the same number that was
/// previously the DEFAULT of the project column).
/// </para>
/// </remarks>
/// <param name="scopes">Scope factory: the singleton does not hold a database context.</param>
/// <param name="clock">Clock.</param>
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
    /// <remarks>✎ project-window (stage 2): the same cache and the same read as the offset (in one query).</remarks>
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

    /// <summary>Raw database value → effective (<see cref="ProjectWindowSettings.Parse"/>).</summary>
    /// <param name="db">Context.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<int> ReadAsync(EcrDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        // ⚠ The table is outside the EF model (08-system-tables.sql), like the session settings (SessionSettingsStore).
        var raw = await db.Database
            .SqlQuery<string?>($"SELECT Value AS [Value] FROM sys_ecr.SystemSetting WHERE [Key] = {ProjectWindowSettings.OffsetDaysKey}")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return ProjectWindowSettings.Parse(raw);
    }

    /// <summary>
    /// ✎ project-window (stage 2): both window settings in one query — the offset and the auto-return switch.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<(int Offset, bool AutoReopen)> ReadSettingsAsync(EcrDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        // ⚠ Take — rule 6 (ToList only with a bound); OrderBy before it is mandatory: Take without OrderBy is an EF warning that
        // the test host turns into a failure (EfWarningGuard), and a read failure quietly yielded the built-in default offset.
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
            // A value read BEFORE the cache reset does not override the reset.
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
        // ⛔ Without the execution context flow: the request's AsyncLocal (correlation, tests' round-trip counters) does not pass into
        // the background read.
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
                    // The next request will try again; until then — the last known value.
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

    /// <summary>Setting row for reading two keys in one query.</summary>
    public sealed class SettingRow
    {
        public string Key { get; set; } = string.Empty;

        public string? Value { get; set; }
    }
}
