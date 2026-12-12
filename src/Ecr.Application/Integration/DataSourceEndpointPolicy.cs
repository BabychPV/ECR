using System.Data.Common;
using System.Net;
using System.Net.Sockets;

namespace Ecr.Application.Integration;

/// <summary>Результат перевірки адреси джерела: <c>null</c> — дозволено.</summary>
public enum EndpointVerdict
{
    /// <summary>Адресу дозволено.</summary>
    Allowed,

    /// <summary>Порожня чи некоректна адреса, або userinfo.</summary>
    Malformed,

    /// <summary>Схема не http/https.</summary>
    Scheme,

    /// <summary>Loopback, link-local/metadata, unspecified, multicast чи (для Negotiate) приватний IP-літерал.</summary>
    HostForbidden,

    /// <summary>Хост поза <c>PiWebApi:AllowedHosts</c>.</summary>
    HostNotAllowed,

    /// <summary>
    /// Рядок з'єднання SQL Server несе заборонений параметр: <c>AttachDBFilename</c> (і синоніми),
    /// <c>User Instance</c>, <c>Enclave Attestation Url</c>, <c>Server Certificate</c> на мережевому шляху.
    /// </summary>
    ForbiddenOption,

    /// <summary>
    /// PiSqlClient (SRC-1): драйвер ODBC не з білого списку (типово лише <c>PI SQL Client</c>), <c>DSN=</c> поза
    /// <c>PiSqlClient:AllowedDsns</c>, обидва разом або жодного.
    /// </summary>
    DriverNotAllowed,
}

/// <summary>
/// Політика адреси джерела PI Web API: захист від SSRF і від відправки
/// службових облікових даних на чужий хост.
/// </summary>
/// <remarks>
/// ⛔ Право <c>Integration.Manage</c> інакше означало б «ходи службовим
/// обліковим записом (NTLM) куди скажу» й сканування внутрішньої мережі
/// проба-ендпоінтами. Блок-лист діє для ВСІХ режимів автентифікації;
/// приватні IP-ЛІТЕРАЛИ забороняються лише для Negotiate (Kerberos усе одно
/// потребує імені хоста для SPN). Приватні діапазони за DNS-ім'ям дозволені:
/// корпоративний AF-сервер — легітимний, але loopback/link-local/metadata
/// перевіряється по КОЖНІЙ розв'язаній A/AAAA-адресі.
/// </remarks>
public static class DataSourceEndpointPolicy
{
    /// <summary>Вердикт за адресою без розв'язання імені (чиста функція).</summary>
    public static EndpointVerdict CheckAddress(string? address, bool negotiate, IReadOnlyList<string>? allowedHosts)
    {
        if (!TryParse(address, out var uri, out var verdict))
        {
            return verdict;
        }

        var host = HostOf(uri);

        if (IsLocalName(host) || IsCloudMetadataName(host))
        {
            return EndpointVerdict.HostForbidden;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            var blocked = IsBlocked(ip) || (negotiate && IsPrivate(ip));

            if (blocked)
            {
                return EndpointVerdict.HostForbidden;
            }
        }

        return IsHostAllowed(host, allowedHosts) ? EndpointVerdict.Allowed : EndpointVerdict.HostNotAllowed;
    }

    /// <summary>
    /// Вердикт для PiSqlClient. Адреса — або рядок з'єднання ODBC
    /// (<c>Driver={PI SQL Client};Server=…</c> — саме його читає адаптер), або ім'я/адреса сервера
    /// (<c>server</c>, <c>server\instance</c>, <c>server,port</c>, <c>host:port</c>, <c>tcp:host,port</c>).
    /// Відмова за схему (<c>xxx://</c>), за рядок, що не розбирається, і за link-local/metadata
    /// у БУДЬ-ЯКОМУ ключі сервера рядка; loopback і приватні — легітимні.
    /// </summary>
    /// <remarks>
    /// ⛔ ent4 P2-1: раніше політика брала весь рядок з'єднання за «ім'я сервера», тож
    /// <c>Driver=…;Server=169.254.169.254</c> і <c>tcp:169.254.169.254,80</c> проходили.
    /// Тепер рядок розбирається тими самими правилами ODBC, що й в адаптері
    /// (<c>OdbcConnectionStringBuilder</c>), і перевіряється кожен ключ, що називає сервер.
    /// </remarks>
    public static EndpointVerdict CheckSqlServerAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return EndpointVerdict.Malformed;
        }

        if (address.Contains("://", StringComparison.Ordinal))
        {
            return EndpointVerdict.Scheme;
        }

        if (SqlHostsOf(address) is not { } hosts || HasOdbcFileOption(address))
        {
            return EndpointVerdict.Malformed;
        }

        foreach (var host in hosts)
        {
            if (IsCloudMetadataName(host) || (IPAddress.TryParse(host, out var ip) && IsLinkLocal(ip)))
            {
                return EndpointVerdict.HostForbidden;
            }
        }

        return EndpointVerdict.Allowed;
    }

    /// <summary>
    /// Ім'я драйвера ODBC PI SQL Client — так його реєструє інсталятор AVEVA і так його наводять підказка форми джерела
    /// (<c>sources.endpointHint.PiSqlClient</c>) та інструкція встановлення.
    /// </summary>
    public const string PiSqlClientDriverName = "PI SQL Client";

    /// <summary>Ключ конфігурації: ДОДАТКОВІ дозволені імена драйвера ODBC для PiSqlClient (масив; типово порожньо).</summary>
    public const string PiSqlClientAllowedDriversKey = "PiSqlClient:AllowedDrivers";

    /// <summary>Ключ конфігурації: дозволені системні DSN для PiSqlClient (масив; типово порожньо — <c>DSN=</c> заборонено).</summary>
    public const string PiSqlClientAllowedDsnsKey = "PiSqlClient:AllowedDsns";

    /// <summary>
    /// SRC-1: повна перевірка рядка з'єднання PiSqlClient — правила <see cref="CheckSqlServerAddress"/> (схема, файлові
    /// ключі, link-local/metadata) плюс БІЛИЙ список цілі ODBC: рівно один ключ цілі — <c>Driver=</c> з дозволеним
    /// іменем (<see cref="PiSqlClientDriverName"/> і <paramref name="extraDrivers"/>) або <c>DSN=</c> з
    /// <paramref name="allowedDsns"/>; і жодного небезпечного ключа (ті самі, що для SqlClient, плюс <c>DBQ</c>,
    /// <c>DefaultDir</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Менеджер драйверів ODBC запускає БУДЬ-ЯКИЙ встановлений драйвер, названий у <c>Driver=</c>, а Windows-вхід
    /// адаптер передає рядок без змін. Без білого списку <c>Integration.Manage</c> означало б
    /// «<c>Driver={SQL Server};Server=&lt;SQL ECR&gt;;Database=ECR;Trusted_Connection=Yes</c>», і власний SELECT майстра
    /// (<c>POST …/objects/preview</c>) читав би базу ECR службовим обліковим записом, повз заборони SqlClient
    /// (<c>AttachDBFilename</c>, <c>Authentication</c>, <c>ServerSPN</c>…) і повз перевірку сервера (файлові драйвери
    /// з <c>DBQ=</c> ключа сервера не мають). Системний DSN задає адміністратор машини, тому він — лише за явним
    /// переліком конфігурації. Голе ім'я без <c>=</c> — не рядок ODBC, цілі в ньому немає.
    /// <para>
    /// Обидва виклики — збереження (<c>SaveDataSourceHandler</c>) і з'єднання (адаптер), бо рядки, збережені до цього
    /// правила, адаптер не має приймати на віру. Дублікати ключа зводить <c>DbConnectionStringBuilder</c> (останнє
    /// значення) так само, як адаптер, що передає драйверу саме нормалізований рядок.
    /// </para>
    /// </remarks>
    /// <param name="address">Рядок з'єднання ODBC.</param>
    /// <param name="extraDrivers"><c>PiSqlClient:AllowedDrivers</c>: імена драйверів понад <see cref="PiSqlClientDriverName"/>.</param>
    /// <param name="allowedDsns"><c>PiSqlClient:AllowedDsns</c>: дозволені системні DSN.</param>
    public static EndpointVerdict CheckPiSqlClientConnectionString(
        string? address, IReadOnlyCollection<string>? extraDrivers = null, IReadOnlyCollection<string>? allowedDsns = null)
    {
        var verdict = CheckSqlServerAddress(address);

        if (verdict != EndpointVerdict.Allowed)
        {
            return verdict;
        }

        if (!address!.Contains('=', StringComparison.Ordinal))
        {
            return EndpointVerdict.DriverNotAllowed;
        }

        var builder = new DbConnectionStringBuilder(useOdbcRules: true);

        try
        {
            builder.ConnectionString = address;
        }
        catch (ArgumentException)
        {
            return EndpointVerdict.Malformed;
        }

        string? driver = null;
        string? dsn = null;
        var targets = 0;

        foreach (string key in builder.Keys)
        {
            // Без пробілів і регістру: «Dri ver» менеджер драйверів не читає як DRIVER, але друга «ціль» у рядку — уже
            // привід відмовити, а не вгадувати, яку з них візьме драйвер.
            var k = key.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
            var value = builder[key]?.ToString();

            if (k is "DBQ" or "DEFAULTDIR" || IsForbiddenSqlClientOption(key, value))
            {
                return EndpointVerdict.ForbiddenOption;
            }

            if (k == "DRIVER")
            {
                driver = OdbcValue(value);
                targets++;
            }
            else if (k == "DSN")
            {
                dsn = OdbcValue(value);
                targets++;
            }
        }

        if (targets != 1)
        {
            return EndpointVerdict.DriverNotAllowed;
        }

        var allowed = driver is not null
            ? IsListed(driver, [PiSqlClientDriverName, .. extraDrivers ?? []])
            : IsListed(dsn, allowedDsns ?? []);

        return allowed ? EndpointVerdict.Allowed : EndpointVerdict.DriverNotAllowed;
    }

    /// <summary>Значення ODBC так, як його читає менеджер драйверів: без фігурних дужок (<c>}}</c> → <c>}</c>) і пробілів по краях.</summary>
    private static string? OdbcValue(string? raw)
    {
        var text = raw?.Trim();

        return text is { Length: >= 2 } && text[0] == '{' && text[^1] == '}'
            ? text[1..^1].Replace("}}", "}", StringComparison.Ordinal).Trim()
            : text;
    }

    /// <summary>Точний збіг імені з переліком (без регістру, дужки в записах конфігурації допускаються); порожнє — ніколи.</summary>
    private static bool IsListed(string? name, IEnumerable<string> allowed)
        => !string.IsNullOrEmpty(name)
           && allowed.Any(entry => OdbcValue(entry) is { Length: > 0 } listed
                                   && string.Equals(listed, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Рядок з'єднання джерела типу <c>Sql</c> (SqlClient, <c>SqlDataSource</c>) — L3-05, <c>D-279</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього <c>Integration.Manage</c> означало б «ходи службовим обліковим записом
    /// (Integrated Security → NTLM/Kerberos) куди скажу», а <c>AttachDBFilename</c> —
    /// «прикріпи до СЕРВЕРА файл за довільним шляхом», зокрема UNC.
    /// <para>
    /// Правила SqlClient, а не ODBC (лапки, а не фігурні дужки); ключ сервера — будь-який синонім
    /// (<c>Data Source</c>, <c>Server</c>, <c>Address</c>, <c>Addr</c>, <c>Network Address</c>) і
    /// <c>Failover Partner</c>: кожен перевіряється тими самими <see cref="SqlHostOf"/> і
    /// <see cref="IsLinkLocal"/>, що й PiSqlClient (<c>D-245</c>), — з префіксами <c>tcp:</c>/<c>np:</c>/
    /// <c>lpc:</c>/<c>admin:</c>, <c>,port</c>, <c>\instance</c> і числовими формами IPv4.
    /// Loopback і приватні — дозволені, як у <c>D-245</c>. Ім'я розв'язує і перевіряє викликач
    /// (<see cref="SqlClientHostsOf"/>).
    /// </para>
    /// <para>
    /// ⚠ Залишковий ризик, названий прямо: перенаправлення маршрутизації Azure SQL і
    /// <c>MultiSubnetFailover</c> ведуть на адресу, яку дає сам сервер, а DNS між збереженням і
    /// з'єднанням може змінитися (rebinding) — адаптер тому перевіряє ще раз перед з'єднанням,
    /// але не на кожному стрибку протоколу.
    /// </para>
    /// </remarks>
    public static EndpointVerdict CheckSqlClientConnectionString(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return EndpointVerdict.Malformed;
        }

        if (!TryParseSqlClient(connectionString, out var builder))
        {
            return EndpointVerdict.Malformed;
        }

        if (builder is null && connectionString.Contains("://", StringComparison.Ordinal))
        {
            return EndpointVerdict.Scheme;
        }

        if (builder is not null)
        {
            foreach (string key in builder.Keys)
            {
                if (IsForbiddenSqlClientOption(key, builder[key]?.ToString()))
                {
                    return EndpointVerdict.ForbiddenOption;
                }
            }
        }

        // ⛔ Рев'ю an33d, P3-3: хост, який не розібрано (`np://169.254.169.254/pipe` → `//169…`,
        // `np:\/169…` → порожній, `169。254。169。254` → не IP-літерал), раніше проходив мовчки.
        // Білий список: непорожній ASCII-хост без `/`; порожній — лише локальний `.`.
        if (builder is null ? !IsReadableSqlHost(connectionString) : HasUnreadableSqlClientHost(builder))
        {
            return EndpointVerdict.Malformed;
        }

        foreach (var host in SqlClientHostsOf(connectionString) ?? [])
        {
            if (IsCloudMetadataName(host) || (IPAddress.TryParse(host, out var ip) && IsLinkLocal(ip)))
            {
                return EndpointVerdict.HostForbidden;
            }
        }

        return EndpointVerdict.Allowed;
    }

    /// <summary>
    /// Хости рядка з'єднання SqlClient: з кожного ключа сервера (і <c>Failover Partner</c>), або голе
    /// ім'я сервера, якщо рядок без <c>=</c>. <c>null</c> — рядок не розбирається.
    /// </summary>
    public static IReadOnlyList<string>? SqlClientHostsOf(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);

        if (!TryParseSqlClient(connectionString, out var builder))
        {
            return null;
        }

        if (builder is null)
        {
            return [SqlHostOf(connectionString)];
        }

        var hosts = new List<string>();

        foreach (string key in builder.Keys)
        {
            if (IsServerKey(key) && builder[key]?.ToString() is { Length: > 0 } value)
            {
                hosts.Add(SqlHostOf(value));
            }
        }

        return hosts;
    }

    /// <summary>Чи є серед ключів сервера (крім тих, що лише містять «Server»/«Host» в імені) нерозібраний хост.</summary>
    private static bool HasUnreadableSqlClientHost(DbConnectionStringBuilder builder)
    {
        foreach (string key in builder.Keys)
        {
            var k = key.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

            if (IsServerKey(key) && k is not ("SERVERCERTIFICATE" or "TRUSTSERVERCERTIFICATE" or "HOSTNAMEINCERTIFICATE")
                && builder[key]?.ToString() is { Length: > 0 } value && !IsReadableSqlHost(value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Хост розібрано: непорожній, лише ASCII, без <c>/</c> і керівних символів; порожній — лише локальний
    /// <c>.</c> (<c>.\SQLEXPRESS</c>, <c>np:\\.\pipe\…</c>).
    /// </summary>
    private static bool IsReadableSqlHost(string value)
    {
        var raw = SqlHostCore(value).Trim();
        var host = raw.TrimEnd('.');

        if (host.Length == 0)
        {
            return raw == ".";
        }

        foreach (var c in host)
        {
            if (c == '/' || !char.IsAscii(c) || char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPathSeparator(char c) => c is '\\' or '/';

    /// <summary>Повний шлях на локальному диску: <c>X:\…</c> чи <c>X:/…</c>, лише ASCII-літера диска.</summary>
    private static bool IsLocalDrivePath(string path)
        => path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && IsPathSeparator(path[2]);

    /// <summary>Розбір за правилами SqlClient; <paramref name="builder"/> <c>null</c> — рядок без <c>=</c>.</summary>
    private static bool TryParseSqlClient(string connectionString, out DbConnectionStringBuilder? builder)
    {
        builder = null;

        if (!connectionString.Contains('=', StringComparison.Ordinal))
        {
            return true;
        }

        var parsed = new DbConnectionStringBuilder(useOdbcRules: false);

        try
        {
            parsed.ConnectionString = connectionString;
        }
        catch (ArgumentException)
        {
            return false;
        }

        builder = parsed;

        return true;
    }

    /// <summary>
    /// Параметр SqlClient, якого в адресі джерела бути не може (порівняння без пробілів і регістру,
    /// бо так їх читає сам SqlClient).
    /// </summary>
    private static bool IsForbiddenSqlClientOption(string key, string? value)
    {
        var k = key.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

        return k switch
        {
            // Файл бази на диску СЕРВЕРА (UNC → NTLM служби SQL на чужий хост).
            "ATTACHDBFILENAME" or "EXTENDEDPROPERTIES" or "INITIALFILENAME" => true,

            // Окремий екземпляр під обліковим записом служби ECR — лише SQL Express, і вимкнений.
            "USERINSTANCE" => !string.Equals(value?.Trim(), "false", StringComparison.OrdinalIgnoreCase)
                              && !string.Equals(value?.Trim(), "no", StringComparison.OrdinalIgnoreCase),

            // Ще одна адреса, на яку клієнт піде HTTP-запитом.
            "ENCLAVEATTESTATIONURL" => true,

            // Сертифікат із мережевої шарі — NTLM на хост із рядка.
            // ⛔ Білий список, а не чорний (друге рев'ю an33c, P2): після `\\`, `\/`, `/\` знайшлися
            // `\??\UNC\…` і `\??\GLOBALROOT\Device\Mup\…` — NT-шляхи, які .NET віддає `CreateFileW` без
            // нормалізації. Дозволено лише повний шлях на локальному диску `X:\…` (`X:/…`); усе, що
            // починається з роздільника, `file:`, відносний шлях — заборонено.
            "SERVERCERTIFICATE" => value?.Trim() is { Length: > 0 } path && !IsLocalDrivePath(path),

            // Спосіб входу — лише Windows (Integrated Security, gMSA) або SQL-логін (HU-11 Q9).
            // ⛔ `Active Directory Managed Identity`/`Default` беруть токен служби в IMDS (169.254.169.254
            // запитує сам SqlClient, повз політику) і віддають його хосту з рядка; `Integrated` — AAD-токен
            // служби на гібридному AD. Білий список: ключа немає або `SqlPassword`.
            "AUTHENTICATION" => value?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim() is { Length: > 0 } method
                                && !string.Equals(method, "SqlPassword", StringComparison.OrdinalIgnoreCase),

            // Довільний SPN з Integrated Security — Kerberos-квиток на чужу службу (`cifs/dc01`) хосту з
            // рядка (Kerberos relay). Аліасам замовника SPN не потрібен (рев'ю an33d, P3-2).
            "SERVERSPN" or "FAILOVERPARTNERSPN" => true,

            _ => false,
        };
    }

    /// <summary>
    /// Хости, на які піде з'єднання PiSqlClient: з кожного ключа сервера рядка ODBC або з голого
    /// імені сервера. <c>null</c> — рядок з'єднання не розбирається. Рядок без ключа сервера
    /// (лише <c>DSN=…</c>) дає порожній перелік: сервер тоді задає адміністратор машини в DSN.
    /// </summary>
    public static IReadOnlyList<string>? SqlHostsOf(string address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (!address.Contains('=', StringComparison.Ordinal))
        {
            return [SqlHostOf(address)];
        }

        var builder = new DbConnectionStringBuilder(useOdbcRules: true);

        try
        {
            builder.ConnectionString = address;
        }
        catch (ArgumentException)
        {
            return null;
        }

        var hosts = new List<string>();

        foreach (string key in builder.Keys)
        {
            if (IsServerKey(key) && builder[key]?.ToString() is { Length: > 0 } value)
            {
                hosts.Add(SqlHostOf(value));
            }
        }

        return hosts;
    }

    /// <summary>
    /// Хост сервера з <c>server\instance</c>/<c>server,port</c>/<c>host:port</c>/<c>[v6]:port</c>,
    /// з префіксом протоколу (<c>tcp:</c>, <c>np:</c>, <c>lpc:</c>, <c>admin:</c>) чи без,
    /// і з іменованого каналу <c>\\host\pipe\…</c>.
    /// </summary>
    public static string SqlHostOf(string address)
    {
        ArgumentNullException.ThrowIfNull(address);

        return SqlHostCore(address).Trim().TrimEnd('.');
    }

    /// <summary><see cref="SqlHostOf"/> без зняття кінцевої крапки (щоб відрізнити локальний <c>.</c>).</summary>
    private static string SqlHostCore(string address)
    {
        // Лапки ODBC не знімає, але клієнт може; хост у лапках перевіряємо як без них.
        var s = address.Trim().Trim('{', '}', '"', '\'').Trim();

        // `tcp:169.254.169.254,80`: без цього хостом ставав `tcp` (одна `:` = host:port).
        foreach (var prefix in ProtocolPrefixes)
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[prefix.Length..].TrimStart();
                break;
            }
        }

        // Іменований канал: `\\host\pipe\sql\query`.
        if (s.StartsWith(@"\\", StringComparison.Ordinal))
        {
            s = s[2..];
        }

        var cut = s.IndexOfAny(['\\', ',']);

        if (cut >= 0)
        {
            s = s[..cut];
        }

        if (s.StartsWith('[') && s.IndexOf(']', StringComparison.Ordinal) is var close and > 0)
        {
            return s[1..close];
        }

        // Один `:` — host:port; кілька — голий IPv6.
        if (s.IndexOf(':', StringComparison.Ordinal) is var colon and > 0
            && s.IndexOf(':', colon + 1) < 0)
        {
            s = s[..colon];
        }

        return s;
    }

    private static readonly string[] ProtocolPrefixes = ["tcp:", "np:", "lpc:", "admin:"];

    /// <summary>
    /// Ключі менеджера драйверів ODBC, що читають чи пишуть ФАЙЛ: <c>FILEDSN</c>, <c>SAVEFILE</c>, і
    /// <c>DRIVER</c>, заданий шляхом до бібліотеки (L3-09).
    /// </summary>
    /// <remarks>
    /// ⛔ Рядок без ключа сервера дає порожній перелік хостів, тобто «дозволено»; з
    /// <c>FILEDSN=\\host\share\x.dsn</c> менеджер драйверів читає файл через SMB службовим обліковим
    /// записом, і сервер задає вже вміст <c>.dsn</c> — повз перевірку link-local. <c>SAVEFILE</c> пише
    /// <c>.dsn</c> у довільний каталог, <c>DRIVER</c> зі шляхом вантажить довільну бібліотеку. Ім'я
    /// драйвера (<c>{PI SQL Client}</c>) і системний <c>DSN=</c> адміністратора машини тут дозволені — які саме,
    /// вирішує білий список <see cref="CheckPiSqlClientConnectionString"/> (SRC-1).
    /// </remarks>
    private static bool HasOdbcFileOption(string address)
    {
        if (!address.Contains('=', StringComparison.Ordinal))
        {
            return false;
        }

        var builder = new DbConnectionStringBuilder(useOdbcRules: true);

        try
        {
            builder.ConnectionString = address;
        }
        catch (ArgumentException)
        {
            return false;
        }

        foreach (string key in builder.Keys)
        {
            var k = key.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

            if (k is "FILEDSN" or "SAVEFILE")
            {
                return true;
            }

            if (k == "DRIVER" && builder[key]?.ToString()?.Trim().Trim('{', '}') is { } driver
                && driver.IndexOfAny(['\\', '/', ':']) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Чи називає ключ рядка з'єднання сервер: <c>Server</c>, <c>Data Source</c>, <c>Address</c>,
    /// <c>Addr</c>, <c>Network Address</c>, <c>Host</c>, <c>AF Server</c>, <c>Failover Partner</c> тощо.
    /// ⚠ Навмисно широко (за частиною імені): невідомий драйверу ключ він проігнорує, а пропущений
    /// політикою ключ сервера — це обхід.
    /// </summary>
    private static bool IsServerKey(string key)
    {
        var k = key.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

        return k.Contains("SERVER", StringComparison.Ordinal)
               || k.Contains("HOST", StringComparison.Ordinal)
               || k.Contains("ADDR", StringComparison.Ordinal)
               || k.Contains("PARTNER", StringComparison.Ordinal)
               || k is "DATASOURCE" or "SOURCE";
    }

    /// <summary>Link-local/metadata: 169.254.0.0/16, fe80::/10 і IPv6-адреса metadata AWS <c>fd00:ec2::254</c>.</summary>
    /// <remarks>
    /// ⚠ <c>fd00:ec2::254</c> — IMDS AWS по IPv6 (Nitro): з ULA-діапазону, тож перевірка fe80::/10 її не
    /// бачить (рецензія an33b). Діє для PiSqlClient (<c>D-245</c>), Sql (<c>D-279</c>) і PI Web API
    /// (<see cref="IsBlocked"/>).
    /// </remarks>
    public static bool IsLinkLocal(IPAddress ip)
    {
        ArgumentNullException.ThrowIfNull(ip);

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal || IsAwsMetadataV6(ip);
        }

        var b = ip.GetAddressBytes();

        return b[0] == 169 && b[1] == 254;
    }

    private static readonly IPAddress AwsMetadataV6 = IPAddress.Parse("fd00:ec2::254");

    private static readonly IPAddress[] MetadataAddresses =
        [AwsMetadataV6, IPAddress.Parse("169.254.169.254"), IPAddress.Parse("169.254.170.2")];

    /// <summary>
    /// IPv6 link-local ІЗ зоною (<c>fe80::…%N</c>) — адреса власного інтерфейсу. Windows завжди додає їх до
    /// розв'язання ВЛАСНОГО імені хоста (fx-linklocal-resolve: <c>work_machine</c> → 192.168.1.73 + три
    /// <c>fe80::…%N</c>); з DNS-запису зона не приходить.
    /// </summary>
    public static bool IsScopedLinkLocalV6(IPAddress ip)
    {
        ArgumentNullException.ThrowIfNull(ip);

        return ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv6LinkLocal && ip.ScopeId != 0;
    }

    /// <summary>Розв'язані адреси, до яких дозволено з'єднуватися: без <see cref="IsScopedLinkLocalV6"/>.</summary>
    public static IReadOnlyList<IPAddress> ConnectableAddresses(IEnumerable<IPAddress> resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);

        return [.. resolved.Where(ip => !IsScopedLinkLocalV6(ip))];
    }

    /// <summary>
    /// ЄДИНЕ правило для розв'язаного ІМЕНІ (збереження, проба, збір, сокет, SMTP). Відмова, якщо:
    /// будь-яка IPv4 у 169.254/16 чи 0.0.0.0/8; будь-яка — відома metadata (<c>169.254.169.254</c>,
    /// <c>169.254.170.2</c>, <c>fd00:ec2::254</c>); УСІ адреси — link-local; або будь-яка адреса, крім
    /// <see cref="IsScopedLinkLocalV6"/>, заборонена правилом виклику <paramref name="blocked"/>. Зонована
    /// fe80 поруч із маршрутизованими відмови не дає — з'єднання до неї не йде (<see cref="ConnectableAddresses"/>).
    /// Порожній набір — не відмова (рішення про нерозв'язане ім'я — за викликом).
    /// </summary>
    public static bool IsResolvedNameForbidden(IEnumerable<IPAddress> resolved, Func<IPAddress, bool> blocked)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(blocked);

        var all = resolved.Select(ip => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToList();

        if (all.Count == 0)
        {
            return false;
        }

        foreach (var ip in all)
        {
            if (IsMetadataAddress(ip))
            {
                return true;
            }

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();

                if (b[0] == 0 || (b[0] == 169 && b[1] == 254))
                {
                    return true;
                }
            }
        }

        var connectable = ConnectableAddresses(all);

        return connectable.Count == 0 || connectable.Any(blocked);
    }

    private static bool IsMetadataAddress(IPAddress ip)
    {
        // ⚠ ScopeId на IPv4 кидає SocketException — зона лише для IPv6.
        var bare = ip.AddressFamily != AddressFamily.InterNetworkV6 || ip.ScopeId == 0
            ? ip
            : new IPAddress(ip.GetAddressBytes());

        return MetadataAddresses.Contains(bare);
    }

    private static bool IsAwsMetadataV6(IPAddress ip)
    {
        // Зона (`%eth0`) не змінює адресу призначення.
        var bare = ip.ScopeId == 0 ? ip : new IPAddress(ip.GetAddressBytes());

        return bare.Equals(AwsMetadataV6);
    }

    /// <summary>Хост адреси, якщо це ім'я (не IP-літерал) — його треба розв'язати; інакше <c>null</c>.</summary>
    public static string? HostNeedingResolution(string? address)
    {
        if (!TryParse(address, out var uri, out _))
        {
            return null;
        }

        var host = HostOf(uri);

        return IPAddress.TryParse(host, out _) ? null : host;
    }

    /// <summary>Чи розв'язана адреса в блок-листі (loopback/link-local/metadata/unspecified/multicast).</summary>
    public static bool IsBlocked(IPAddress ip)
    {
        ArgumentNullException.ThrowIfNull(ip);

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)
            || ip.Equals(IPAddress.Broadcast) || ip.Equals(IPAddress.IPv6None))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || IsAwsMetadataV6(ip);
        }

        var b = ip.GetAddressBytes();

        // 0.0.0.0/8, 169.254.0.0/16 (link-local, хмарний metadata 169.254.169.254), 224.0.0.0/4 (multicast).
        return b[0] == 0 || (b[0] == 169 && b[1] == 254) || b[0] >= 224;
    }

    /// <summary>Приватний діапазон: 10/8, 172.16/12, 192.168/16, fc00::/7.</summary>
    public static bool IsPrivate(IPAddress ip)
    {
        ArgumentNullException.ThrowIfNull(ip);

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        var b = ip.GetAddressBytes();

        return ip.AddressFamily == AddressFamily.InterNetworkV6
            ? (b[0] & 0xFE) == 0xFC
            : b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>Точний збіг або <c>*.domain</c> (піддомен; сам <c>domain</c> не збігається).</summary>
    public static bool IsHostAllowed(string host, IReadOnlyList<string>? allowedHosts)
    {
        if (allowedHosts is not { Count: > 0 })
        {
            return true;
        }

        foreach (var raw in allowedHosts)
        {
            var rule = raw?.Trim().TrimEnd('.');

            if (string.IsNullOrEmpty(rule))
            {
                continue;
            }

            if (rule.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = rule[1..];

                if (host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(host, rule, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParse(string? address, out Uri uri, out EndpointVerdict verdict)
    {
        uri = null!;
        verdict = EndpointVerdict.Malformed;

        if (string.IsNullOrWhiteSpace(address)
            || !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var parsed)
            || string.IsNullOrEmpty(parsed.Host))
        {
            // `file:///x`, `c:\x` чи `mailto:` — не http, а не «некоректна».
            verdict = address is not null && address.Contains(':', StringComparison.Ordinal)
                      && Uri.TryCreate(address.Trim(), UriKind.Absolute, out var other)
                      && other.Scheme is not ("http" or "https")
                ? EndpointVerdict.Scheme
                : EndpointVerdict.Malformed;
            return false;
        }

        if (parsed.Scheme is not ("http" or "https"))
        {
            verdict = EndpointVerdict.Scheme;
            return false;
        }

        // `http://allowed.host@evil/`: Uri бере ХОСТОМ те, що після `@`, але
        // userinfo в адресі джерела все одно не має сенсу.
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        uri = parsed;
        verdict = EndpointVerdict.Allowed;
        return true;
    }

    private static string HostOf(Uri uri) => uri.Host.Trim('[', ']').TrimEnd('.');

    /// <summary>
    /// Імена хмарних служб метаданих (GCP <c>metadata.google.internal</c>/<c>metadata.goog</c>,
    /// Azure/OCI <c>metadata.azure.internal</c>). Розв'язуються в 169.254.169.254, але за іменем
    /// перевірку IP-літерала оминають — тому відмова за самим іменем.
    /// <para>
    /// ⚠ Голого <c>metadata</c> тут немає навмисно (ent4 P3-4): у корпоративній мережі це цілком
    /// легітимне коротке ім'я хоста. На GCP воно розв'язується в 169.254.169.254, і його ловить
    /// перевірка КОЖНОЇ розв'язаної адреси в обробнику збереження.
    /// </para>
    /// </summary>
    public static bool IsCloudMetadataName(string host)
        => CloudMetadataNames.Contains(host.Trim('[', ']').TrimEnd('.'), StringComparer.OrdinalIgnoreCase);

    private static readonly string[] CloudMetadataNames =
        ["metadata.google.internal", "metadata.goog", "metadata.azure.internal"];

    private static bool IsLocalName(string host)
        => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
}

