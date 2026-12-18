// src/Ecr.Infrastructure/Caching/JobWindowSettings.cs
using Ecr.Application.Health.JobWindows;
using Ecr.Application.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// ✎ integ-job-windows-screen: чинний час фонових задач НАЖИВО — значення з екрана (<c>sys_ecr.SystemSetting</c>) з коротким
/// кешем на процес; без нього — початкове з конфігурації ЦЬОГО процесу; без нього — вбудоване. Той самий прийом, що
/// <see cref="ProjectWindowDefaults"/>: строк кешу + скидання після збереження.
/// </summary>
/// <remarks>
/// ⚠ Читають задачі (у <c>EcrApi</c> і <c>EcrWorker</c>) і цикл звірки розкладів — не шлях запиту, тож перечитування
/// синхронне. Зміна з екрана на іншому вузлі діє не пізніше <see cref="CacheLifetime"/>; на вузлі збереження — одразу.
/// <para>
/// ⛔ Збій читання бази не ламає задачу: діє останнє відоме значення, а без нього — конфігурація/вбудоване.
/// </para>
/// </remarks>
/// <param name="scopes">Фабрика областей: одиночка не тримає контекст бази.</param>
/// <param name="configuration">Конфігурація процесу (початкові значення).</param>
/// <param name="clock">Годинник.</param>
public sealed class JobWindowSettings(
    IServiceScopeFactory scopes, IConfiguration configuration, Domain.Abstractions.IClock clock) : IJobWindowSettings
{
    /// <summary>Строк кешу.</summary>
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
            // Значення, прочитане ДО скидання кешу, не перекриває скидання.
            if (generation == _generation)
            {
                _cached = values;
                _expiresAt = clock.UtcNow + CacheLifetime;
            }
        }

        return values;
    }
}
