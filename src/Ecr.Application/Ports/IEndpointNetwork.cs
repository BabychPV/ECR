using System.Net;

namespace Ecr.Application.Ports;

/// <summary>
/// Network information needed by the source address policy
/// (<see cref="Integration.DataSourceEndpointPolicy"/>): the list of allowed
/// hosts from configuration and resolution of a host name to IP addresses.
/// </summary>
/// <remarks>
/// A port, not direct <c>Dns</c>/<c>IConfiguration</c> in Application: the policy
/// stays pure and is tested with a fake resolver.
/// </remarks>
public interface IEndpointNetwork
{
    /// <summary>
    /// <c>PiWebApi:AllowedHosts</c>: empty — no restriction (only the
    /// block list applies); otherwise the address host must match exactly or as <c>*.domain</c>.
    /// </summary>
    public IReadOnlyList<string> AllowedHosts { get; }

    /// <summary>
    /// <c>Smtp:AllowedPorts</c>: SMTP ports ADDITIONAL to the standard 25/465/587/2525 (ent6 S4);
    /// empty by default.
    /// </summary>
    public IReadOnlyList<int> SmtpAllowedPorts => [];

    /// <summary>
    /// <c>PiWebApi:AllowInsecureHttp</c> (PT-5): whether a PI Web API source with a secret in the header
    /// (<c>Basic</c>/<c>Bearer</c>) is allowed an <c>http://</c> address. By default — no: the secret and collected values do not travel
    /// over the network in clear text. Windows authentication (Negotiate) is not affected.
    /// </summary>
    public bool AllowInsecureHttp => false;

    /// <summary>
    /// <c>PiSqlClient:AllowedDrivers</c> (SRC-1): ODBC driver names allowed to PiSqlClient IN ADDITION to
    /// <c>PI SQL Client</c>; empty by default.
    /// </summary>
    public IReadOnlyList<string> PiSqlClientAllowedDrivers => [];

    /// <summary><c>PiSqlClient:AllowedDsns</c> (SRC-1): system DSNs allowed to PiSqlClient; empty by default — <c>DSN=</c> is forbidden.</summary>
    public IReadOnlyList<string> PiSqlClientAllowedDsns => [];

    /// <summary>All A/AAAA addresses of a name; an empty list — did not resolve.</summary>
    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct);
}

