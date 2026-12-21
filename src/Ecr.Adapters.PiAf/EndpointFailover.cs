using System.Collections.Concurrent;
using Ecr.Domain.Entities.External;
using Microsoft.Extensions.Logging;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// Switching to the source's fallback address (<c>ext.DataSource.SecondaryEndpoint</c>) on a CONNECTION failure to
/// the primary (D-462).
/// </summary>
/// <param name="log">Log: switching is a warning with the source code and address role, without the address itself.</param>
/// <param name="transport">Transport name for the log.</param>
/// <remarks>
/// ⛔ Only a connection failure switches (classification is given by the adapter: network, timeout, "cannot connect"). An authentication
/// failure (<c>H-20</c>) and a configuration error (corrupted connection string, address rejected
/// by policy) do not: the same credentials or the same configuration error on the fallback address would give the same
/// response, and switching would hide the real cause.
/// <para>
/// ⚠ Sticky for the instance lifetime (job scope): after the primary fails, subsequent calls of the same run
/// go straight to the fallback - otherwise every request would pay a full series of retries to a dead address. The next
/// run (new scope) starts from the primary again.
/// </para>
/// <para>
/// ⚠ Both addresses pass the same address policy (AllowedHosts, link-local/metadata) - both when saving the
/// source (<c>DataSourceHandlers</c>) and before connecting (the adapter checks every address it goes to).
/// </para>
/// </remarks>
internal sealed partial class EndpointFailover(ILogger log, string transport)
{
    /// <summary>Sources for which this instance has already switched to the fallback address.</summary>
    private readonly ConcurrentDictionary<int, bool> onSecondary = new();

    /// <summary>
    /// ✎ Audit 31.10 (G5): whether this instance has already switched to the source's fallback address - then subsequent calls
    /// of the run are served by it too (switching is sticky). A connection opened while still on the primary gives a false "yes" - only on the
    /// safe side (deletion of vanished points is skipped).
    /// </summary>
    /// <param name="sourceId">Source.</param>
    public bool IsOnSecondary(int sourceId) => onSecondary.ContainsKey(sourceId);

    /// <summary>Role of the address that served the last call to the source; for the log and tests.</summary>
    public string? LastServedBy { get; private set; }

    /// <summary>Performs a call to the primary address and, on a connection failure, to the fallback.</summary>
    /// <typeparam name="T">Result of the call.</typeparam>
    /// <param name="source">Source.</param>
    /// <param name="operation">Call by address.</param>
    /// <param name="isConnectionFailure">Whether this is specifically a connection failure (not authentication or configuration).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Result of the call.</returns>
    public async Task<T> RunAsync<T>(
        DataSource source,
        Func<string, CancellationToken, Task<T>> operation,
        Func<Exception, bool> isConnectionFailure,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(isConnectionFailure);

        var secondary = string.IsNullOrWhiteSpace(source.SecondaryEndpoint) ? null : source.SecondaryEndpoint.Trim();

        if (secondary is null || !onSecondary.ContainsKey(source.Id))
        {
            try
            {
                var primary = await operation(source.Endpoint, ct).ConfigureAwait(false);
                LastServedBy = Primary;
                return primary;
            }
            catch (Exception ex) when (secondary is not null && !ct.IsCancellationRequested && isConnectionFailure(ex))
            {
                onSecondary[source.Id] = true;
                LogFailover(log, transport, source.Code, ex.GetType().Name);
            }
        }

        var result = await operation(secondary!, ct).ConfigureAwait(false);
        LastServedBy = Secondary;
        return result;
    }

    /// <summary>Role of the primary address in the log.</summary>
    public const string Primary = "primary";

    /// <summary>Role of the fallback address in the log.</summary>
    public const string Secondary = "secondary";

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "{Transport}: основна адреса джерела {SourceCode} не відповідає ({Failure}); до кінця прогону джерело обслуговує ЗАПАСНА адреса (SecondaryEndpoint, D-462).")]
    private static partial void LogFailover(ILogger logger, string transport, string sourceCode, string failure);
}
