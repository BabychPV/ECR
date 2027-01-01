using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ecr.Worker.Child;

/// <summary>F433: the worker calculates with the settings the Api has stored, whatever its own files and variables say, and never refuses to work.</summary>
internal static class ChildNumberSettings
{
    /// <summary>Lays the stored values over the configuration of the process.</summary>
    /// <param name="configuration">Configuration, built up to its last source.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What to write to the log: every key whose own value does not count, or that there is nothing stored.</returns>
    public static async Task<IReadOnlyList<string>> FollowAsync(ConfigurationManager configuration, CancellationToken ct)
    {
        if (configuration.GetConnectionString(Ecr.Infrastructure.DependencyInjection.ConnectionName) is not { Length: > 0 } connection)
        {
            return [];
        }

        StoredNumberSettings? stored;
        try
        {
            stored = await SharedNumberSettings.ReadAsync(connection, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsOfTheDatabase(ex))
        {
            return [$"the settings stored by the Api could not be read ({ex.GetType().Name}); calculating with the own values"];
        }

        if (stored is null)
        {
            return ["the Api has not stored its settings yet; calculating with the own values"];
        }

        var different = SharedNumberSettings.Differences(stored.Values, SharedNumberSettings.Of(configuration));
        configuration.AddInMemoryCollection(different.Select(d => KeyValuePair.Create(d.Key, (string?)d.Stored)));
        return [.. different.Select(d => $"{d.Key} is '{d.Own}' here and '{d.Stored}' in the Api on {stored.Host}; the value of the Api counts")];
    }

    /// <summary>The question before every job: whether the Api has stored other values since this process started; then the process ends.</summary>
    /// <param name="configuration">Configuration the process calculates with.</param>
    public static Func<IServiceProvider, CancellationToken, Task<bool>> EndWhenChanged(IConfiguration configuration)
    {
        var own = SharedNumberSettings.Of(configuration);
        var connection = configuration.GetConnectionString(Ecr.Infrastructure.DependencyInjection.ConnectionName) ?? string.Empty;
        return async (services, ct) =>
        {
            try
            {
                if (await SharedNumberSettings.ReadAsync(connection, ct).ConfigureAwait(false) is not { } stored
                    || SharedNumberSettings.Differences(stored.Values, own).Count == 0)
                {
                    return false;
                }
            }
            catch (Exception ex) when (IsOfTheDatabase(ex))
            {
                return false;
            }

            services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            return true;
        };
    }

    private static bool IsOfTheDatabase(Exception ex) => ex is SqlException or InvalidOperationException or TimeoutException or OperationCanceledException;
}
