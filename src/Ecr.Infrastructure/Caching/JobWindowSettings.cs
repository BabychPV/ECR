// src/Ecr.Infrastructure/Caching/JobWindowSettings.cs
using Ecr.Application.Health.JobWindows;
using Ecr.Application.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// ✎ integ-job-windows-screen: the effective background job time LIVE — the value from the screen (<c>sys_ecr.SystemSetting</c>) with a short
/// per-process cache; without it — the initial one from THIS process's configuration; without it — the built-in one. The same technique as
/// <see cref="ProjectWindowDefaults"/>: cache lifetime + reset after save.
/// </summary>
/// <remarks>
/// ⚠ Read by jobs (in <c>EcrApi</c> and <c>EcrWorker</c>) and the schedule reconciliation loop — not the request path, so the re-read
/// is synchronous. A change from the screen on another node takes effect no later than <see cref="CacheLifetime"/>; on the saving node — immediately.
/// <para>
/// ⛔ A database read failure does not break the job: the last known value applies, and without it — configuration/built-in.
/// </para>
/// </remarks>
/// <param name="scopes">Scope factory: the singleton does not hold a database context.</param>
/// <param name="configuration">Process configuration (initial values).</param>
/// <param name="clock">Clock.</param>
public sealed class JobWindowSettings(
    IServiceScopeFactory scopes, IConfiguration configuration, Domain.Abstractions.IClock clock) : IJobWindowSettings
{
    /// <summary>Cache lifetime.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private IReadOnlyDictionary<string, string?>? _cached;
    private DateTime _expiresAt = DateTime.MinValue;
    private long _generation;

    /// <inheritdoc />
    public async ValueTask<EffectiveJobWindow> GetAsync(JobWindowDefinition definition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var values = await ValuesAsync(ct).ConfigureAwait(false);
        values.TryGetValue(definition.Code, out var system);
        return JobWindowCatalog.Resolve(definition, system, ConfiguredValue(definition));
    }

    /// <inheritdoc />
    public string? ConfiguredValue(JobWindowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var value = configuration[definition.ConfigKey];
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <inheritdoc />
    public string? ConfiguredDeploymentWindows()
    {
        var section = configuration.GetSection(DeploymentWindowList.ConfigKey);
        var value = section.Value ?? string.Join(", ", section.GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)));
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <inheritdoc />
    public void Invalidate()
    {
        lock (_gate)
        {
            _expiresAt = DateTime.MinValue;
            _generation++;
        }
    }

    private async ValueTask<IReadOnlyDictionary<string, string?>> ValuesAsync(CancellationToken ct)
    {
        long generation;
        lock (_gate)
        {
            if (_cached is { } fresh && clock.UtcNow < _expiresAt)
            {
                return fresh;
            }

            generation = _generation;
        }

        IReadOnlyDictionary<string, string?> values;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var rows = await scope.ServiceProvider.GetRequiredService<IJobWindowStore>()
                .ListSettingsAsync(ct).ConfigureAwait(false);
            values = rows.ToDictionary(r => r.Code, r => r.Value, StringComparer.Ordinal);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            lock (_gate)
            {
                return _cached ?? new Dictionary<string, string?>(StringComparer.Ordinal);
            }
        }

        lock (_gate)
        {
            // A value read BEFORE the cache reset does not override the reset.
            if (generation == _generation)
            {
                _cached = values;
                _expiresAt = clock.UtcNow + CacheLifetime;
            }
        }

        return values;
    }
}
