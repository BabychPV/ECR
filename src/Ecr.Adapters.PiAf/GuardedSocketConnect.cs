using System.Net;
using System.Net.Sockets;
using Ecr.Application.Integration;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// IP check at CONNECT time (protection against DNS rebinding): a host name
/// may point to an allowed address when the source is saved, and later -
/// to loopback/link-local/metadata. The block list is applied to each
/// resolved A/AAAA address that the socket will actually use.
/// </summary>
/// <remarks>
/// Only the socket is replaced: the URL, the <c>Host</c> header and the SPN for
/// Kerberos/NTLM stay with the host name from the address (SocketsHttpHandler takes them
/// from the URI, not from the socket endpoint). Private IPs for DNS names are allowed
/// (corporate AF server), only the block list applies. Limitation: a request through the system
/// proxy checks the proxy address, not the final host.
/// </remarks>
public static class GuardedSocketConnect
{
    /// <summary>
    /// Checks resolved addresses: an empty set or a prohibition per <see cref="DataSourceEndpointPolicy.IsResolvedNameForbidden"/>
    /// is a rejection; returns only candidates for the socket (without zoned fe80).
    /// </summary>
    public static IReadOnlyList<IPAddress> Validate(string host, IReadOnlyList<IPAddress> resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);

        if (resolved.Count == 0)
        {
            throw new HttpRequestException($"Хост «{host}» не розв'язався в жодну адресу.");
        }

        // fx-linklocal-resolve: a shared name rule - a zoned fe80 (the Windows own interface) next to
        // routable ones does not cause rejection, but does not become a socket candidate either.
        if (DataSourceEndpointPolicy.IsResolvedNameForbidden(resolved, ip => DataSourceEndpointPolicy.IsBlocked(ip)))
        {
            throw new HttpRequestException(
                $"Хост «{host}» розв'язався в заборонену адресу: loopback/link-local/metadata/unspecified.");
        }

        return DataSourceEndpointPolicy.ConnectableAddresses(resolved);
    }

    /// <summary>Callback for <see cref="SocketsHttpHandler.ConnectCallback"/> with the IP check.</summary>
    public static ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        return ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, ResolveAsync, OpenAsync, ct);
    }

    /// <summary>Testable variant: the resolver and the connection "opener" are injected.</summary>
    public static async ValueTask<Stream> ConnectAsync(
        string host,
        int port,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPAddress, int, CancellationToken, Task<Stream>> open,
        CancellationToken ct)
    {
        var addresses = Validate(host, await resolve(host, ct).ConfigureAwait(false));
        Exception? last = null;

        foreach (var ip in addresses)
        {
            try
            {
                return await open(ip, port, ct).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                last = ex;
            }
        }

        throw new HttpRequestException($"Не вдалося підключитися до «{host}».", last);
    }

    private static Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        => Dns.GetHostAddressesAsync(host, ct);

    private static async Task<Stream> OpenAsync(IPAddress ip, int port, CancellationToken ct)
    {
        var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

        try
        {
            await socket.ConnectAsync(new IPEndPoint(ip, port), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
