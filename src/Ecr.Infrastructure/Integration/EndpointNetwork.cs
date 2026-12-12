using System.Net;
using System.Net.Sockets;
using Ecr.Application.Ports;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Integration;

/// <summary><see cref="IEndpointNetwork"/>: <c>PiWebApi:AllowedHosts</c> з конфігурації й системний DNS.</summary>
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

    /// <summary>Ключ конфігурації PT-5; за замовчуванням <c>false</c>.</summary>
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
    /// Непорожні рядки масиву конфігурації. ⚠ Той самий розбір бере й адаптер (<c>Program.cs</c> → <c>PiSqlClientOptions</c>),
    /// щоб збереження і з'єднання бачили один білий список.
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
            // Не розв'язалось зараз — не привід відмовляти: перевірка повторюється при з'єднанні.
            return [];
        }
    }
}
