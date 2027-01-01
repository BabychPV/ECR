using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;

namespace Ecr.Api.Startup;

/// <summary>
/// F433: stores the settings that change calculated numbers, so that the worker calculates with the same ones. Two servers with different
/// values: the one that started last counts, and it says so. A failure is only logged: the application starts and the worker keeps what it has.
/// </summary>
public sealed partial class SharedNumberSettingsService(IConfiguration configuration, ILogger<SharedNumberSettingsService> logger) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (configuration.GetConnectionString(Ecr.Infrastructure.DependencyInjection.ConnectionName) is not { Length: > 0 } connection)
        {
            return;
        }

        var own = new StoredNumberSettings(Environment.MachineName, SharedNumberSettings.Of(configuration));
        try
        {
            var before = await SharedNumberSettings.StoreAsync(connection, own, cancellationToken).ConfigureAwait(false);
            if (before is null)
            {
                return;
            }

            foreach (var (key, stored, mine) in SharedNumberSettings.Differences(before.Values, own.Values))
            {
                if (string.Equals(before.Host, own.Host, StringComparison.OrdinalIgnoreCase))
                {
                    LogChanged(logger, key, stored, mine);
                }
                else
                {
                    LogOtherServer(logger, key, stored, before.Host, mine);
                }
            }
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or TimeoutException)
        {
            LogNotStored(logger, ex);
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Key} changed from {Stored} to {Own}. Numbers calculated before keep the old value until their next recalculation")]
    private static partial void LogChanged(ILogger logger, string key, string stored, string? own);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Key} is {Stored} on server {Host} and {Own} here. It changes calculated numbers: all recalculations now use the value of this server. Set the same value on both")]
    private static partial void LogOtherServer(ILogger logger, string key, string stored, string host, string? own);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The settings that change calculated numbers were not stored; the worker keeps the values it has")]
    private static partial void LogNotStored(ILogger logger, Exception ex);
}
