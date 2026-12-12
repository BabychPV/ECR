using System.Net;

namespace Ecr.Application.Ports;

/// <summary>
/// Мережеві відомості, потрібні політиці адреси джерела
/// (<see cref="Integration.DataSourceEndpointPolicy"/>): список дозволених
/// хостів з конфігурації й розв'язання імені хоста в IP-адреси.
/// </summary>
/// <remarks>
/// Порт, а не прямі <c>Dns</c>/<c>IConfiguration</c> в Application: політика
/// лишається чистою й перевіряється в тесті з підробленим розв'язувачем.
/// </remarks>
public interface IEndpointNetwork
{
    /// <summary>
    /// <c>PiWebApi:AllowedHosts</c>: порожній — обмеження немає (діє лише
    /// блок-лист); інакше хост адреси має збігатися точно або як <c>*.domain</c>.
    /// </summary>
    public IReadOnlyList<string> AllowedHosts { get; }

    /// <summary>
    /// <c>Smtp:AllowedPorts</c>: порти SMTP, ДОДАТКОВІ до стандартних 25/465/587/2525 (ent6 S4);
    /// порожньо за замовчуванням.
    /// </summary>
    public IReadOnlyList<int> SmtpAllowedPorts => [];

    /// <summary>
    /// <c>PiWebApi:AllowInsecureHttp</c> (PT-5): чи дозволено джерелу PI Web API із секретом у заголовку
    /// (<c>Basic</c>/<c>Bearer</c>) адресу <c>http://</c>. За замовчуванням — ні: секрет і зібрані значення не йдуть
    /// мережею відкритим текстом. Windows-автентифікації (Negotiate) це не стосується.
    /// </summary>
    public bool AllowInsecureHttp => false;

    /// <summary>
    /// <c>PiSqlClient:AllowedDrivers</c> (SRC-1): імена драйверів ODBC, дозволені PiSqlClient ПОНАД
    /// <c>PI SQL Client</c>; за замовчуванням порожньо.
    /// </summary>
    public IReadOnlyList<string> PiSqlClientAllowedDrivers => [];

    /// <summary><c>PiSqlClient:AllowedDsns</c> (SRC-1): системні DSN, дозволені PiSqlClient; за замовчуванням порожньо — <c>DSN=</c> заборонено.</summary>
    public IReadOnlyList<string> PiSqlClientAllowedDsns => [];

    /// <summary>Усі A/AAAA-адреси імені; порожній список — не розв'язалось.</summary>
    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct);
}

