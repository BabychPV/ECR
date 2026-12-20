using System.Net;
using System.Net.Sockets;
using Ecr.Application.Ports;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Integration;

/// <summary><see cref="IEndpointNetwork"/>: <c>PiWebApi:AllowedHosts</c> from configuration and the system DNS.</summary>
public sealed class EndpointNetwork(IConfiguration configuration) : IEndpointNetwork
{
    /// <inheritdoc />
    public IReadOnlyList<string> AllowedHosts
        => configuration.GetSection("PiWebApi:AllowedHosts").Get<string[]>() is { } hosts
            ? [.. hosts.Where(h => !string.IsNullOrWhiteSpace(h))]
            : [];

    /// <inheritdoc />
    public IReadOnlyList<int> SmtpAllowedPorts
        => configuration.GetSection("Smtp:AllowedPorts").GetChildren()
            .Select(c => int.TryParse(c.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : 0)
            .Where(p => p is >= 1 and <= 65535)
            .ToList();

    /// <summary>PT-5 configuration key; <c>false</c> by default.</summary>
    public const string AllowInsecureHttpKey = "PiWebApi:AllowInsecureHttp";

    /// <inheritdoc />
    public bool AllowInsecureHttp => configuration.GetValue(AllowInsecureHttpKey, false);

    /// <inheritdoc />
    public IReadOnlyList<string> PiSqlClientAllowedDrivers
        => List(configuration, Application.Integration.DataSourceEndpointPolicy.PiSqlClientAllowedDriversKey);

    /// <inheritdoc />
    public IReadOnlyList<string> PiSqlClientAllowedDsns
        => List(configuration, Application.Integration.DataSourceEndpointPolicy.PiSqlClientAllowedDsnsKey);

    /// <summary>
    /// Non-empty lines of the configuration array. ⚠ The same parsing is used by the adapter (<c>Program.cs</c> → <c>PiSqlClientOptions</c>),
    /// so that saving and connecting see the same allow list.
    /// </summary>
    public static IReadOnlyList<string> List(IConfiguration configuration, string key)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return configuration.GetSection(key).Get<string[]>() is { } values
            ? [.. values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim())]
            : [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        try
        {
            return await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            // Did not resolve right now — not a reason to refuse: the check is repeated on connection.
            return [];
        }
    }
}
