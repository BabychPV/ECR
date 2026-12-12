using System.Net;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>Політика адреси джерела PI Web API: SSRF і витік службових облікових даних.</summary>
public sealed class DataSourceEndpointPolicyTests
{
    [Theory]
    [InlineData("ftp://pi.corp.local/x")]
    [InlineData("file:///etc/passwd")]
    [InlineData("gopher://pi.corp.local")]
    public void Схема_не_http_відхиляється(string address)
        => Assert.Equal(EndpointVerdict.Scheme, DataSourceEndpointPolicy.CheckAddress(address, false, null));

    [Theory]
    [InlineData("")]
    [InlineData("pi-server")]
    [InlineData("http://")]
    [InlineData("https://svc@pi.corp.local/x")]
    public void Порожня_чи_некоректна_адреса_відхиляється(string address)
        => Assert.Equal(EndpointVerdict.Malformed, DataSourceEndpointPolicy.CheckAddress(address, false, null));

    [Theory]
    [InlineData("http://localhost/piwebapi")]
    [InlineData("http://LOCALHOST:5000/")]
    [InlineData("http://a.localhost/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://127.1.2.3/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0x7f.1/")]
    [InlineData("http://017700000001/")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://[::]/")]
    [InlineData("http://224.0.0.1/")]
    [InlineData("http://metadata.google.internal/computeMetadata/v1/")]
    [InlineData("http://metadata.google.internal./")]
    public void Блоклист_loopback_linklocal_metadata_unspecified_відхиляється_у_будь_якому_режимі(string address)
    {
        Assert.Equal(EndpointVerdict.HostForbidden, DataSourceEndpointPolicy.CheckAddress(address, false, null));
        Assert.Equal(EndpointVerdict.HostForbidden, DataSourceEndpointPolicy.CheckAddress(address, true, null));
    }

    [Theory]
    [InlineData("http://10.1.2.3/piwebapi")]
    [InlineData("http://172.16.0.1/")]
    [InlineData("http://172.31.255.254/")]
    [InlineData("http://192.168.1.1/")]
    [InlineData("http://[fd00::1]/")]
    [InlineData("http://[::ffff:10.0.0.1]/")]
    public void Приватний_IP_літерал_заборонений_лише_для_Negotiate(string address)
    {
        Assert.Equal(EndpointVerdict.HostForbidden, DataSourceEndpointPolicy.CheckAddress(address, true, null));
        Assert.Equal(EndpointVerdict.Allowed, DataSourceEndpointPolicy.CheckAddress(address, false, null));
    }

    [Theory]
    [InlineData("https://pi.corp.local/piwebapi")]
    [InlineData("http://172.32.0.1/")]
    [InlineData("https://8.8.8.8/")]
    public void Дозволені_адреси_проходять_для_Negotiate(string address)
        => Assert.Equal(EndpointVerdict.Allowed, DataSourceEndpointPolicy.CheckAddress(address, true, null));

    [Theory]
    [InlineData("https://pi.corp.local/x", EndpointVerdict.Allowed)]
    [InlineData("https://PI.Corp.Local/x", EndpointVerdict.Allowed)]
    [InlineData("https://a.b.corp2.local/x", EndpointVerdict.Allowed)]
    [InlineData("https://evilcorp.local/x", EndpointVerdict.HostNotAllowed)]
    [InlineData("https://corp2.local/x", EndpointVerdict.HostNotAllowed)]
    [InlineData("https://pi.corp.local.evil.com/x", EndpointVerdict.HostNotAllowed)]
    [InlineData("http://pi.corp.local@evil.com/x", EndpointVerdict.Malformed)]
    [InlineData("https://evil.com/pi.corp.local", EndpointVerdict.HostNotAllowed)]
    public void Allowlist_точний_збіг_і_суфікс(string address, EndpointVerdict expected)
        => Assert.Equal(expected, DataSourceEndpointPolicy.CheckAddress(address, false, ["pi.corp.local", "*.corp2.local"]));

    [Fact]
    public void Порожній_allowlist_не_обмежує()
        => Assert.Equal(
            EndpointVerdict.Allowed, DataSourceEndpointPolicy.CheckAddress("https://any.host/x", false, []));

    [Fact]
    public void Wildcard_не_збігається_з_самим_доменом()
        => Assert.Equal(
            EndpointVerdict.HostNotAllowed,
            DataSourceEndpointPolicy.CheckAddress("https://corp.local/x", false, ["*.corp.local"]));

    // ── Через обробник: розв'язання імені й ключі відмов ──

    private sealed class FakeNetwork(IReadOnlyList<string> allowed, params string[] resolved) : IEndpointNetwork
    {
        public IReadOnlyList<string> AllowedHosts { get; } = allowed;

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<IPAddress>>([.. resolved.Select(IPAddress.Parse)]);
    }

    private static async Task<BusinessRuleException?> TryCreate(string endpoint, string? secondary, FakeNetwork net)
    {
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        var store = Substitute.For<IDataSourceStore>();
        var secrets = Substitute.For<ISecretProvider>();
        user.UserId.Returns(11);
        access.BuildProfileAsync(11, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 11 }.Permission("Integration.Manage").Build());

        var handler = new SaveDataSourceHandler(
            store, secrets, access, Substitute.For<IUnitOfWork>(), Substitute.For<IAuditWriter>(), user,
            Substitute.For<IClock>(), net);

        try
        {
            await handler.CreateAsync(
                "SRC", new Dictionary<string, string> { ["uk"] = "Джерело" }, ExternalTransport.PiWebApi,
                endpoint, secondary, null, null, null, default);
            return null;
        }
        catch (BusinessRuleException e)
        {
            return e;
        }
    }

    [Theory]
    [InlineData("ftp://x/", "err.ECR-REQ-0422.dataSourceEndpointScheme")]
    [InlineData("http://169.254.169.254/", "err.ECR-REQ-0422.dataSourceEndpointHostForbidden")]
    [InlineData("pi", "err.ECR-REQ-0422.dataSourceEndpointMalformed")]
    public async Task Обробник_називає_ключ_і_поле(string address, string key)
    {
        var refused = await TryCreate(address, null, new FakeNetwork([]));

        Assert.NotNull(refused);
        Assert.Equal(key, refused.Details!["messageKey"]);
        Assert.Equal("endpoint", refused.Details!["field"]);
    }

    /// <summary>Мережа з прапором PT-5 (<c>PiWebApi:AllowInsecureHttp</c>); ім'я розв'язується в приватну адресу.</summary>
    private sealed class HttpFlagNetwork(bool allowInsecureHttp) : IEndpointNetwork
    {
        public IReadOnlyList<string> AllowedHosts => [];

        public bool AllowInsecureHttp => allowInsecureHttp;

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("10.0.0.5")]);
    }

    private static async Task<BusinessRuleException?> TryCreateWithSecret(
        string endpoint, string? secondary, string? secret, IEndpointNetwork? net)
    {
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        var secrets = Substitute.For<ISecretProvider>();
        secrets.Find(Arg.Any<string>()).Returns(secret);
        user.UserId.Returns(11);
        access.BuildProfileAsync(11, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 11 }.Permission("Integration.Manage").Build());

        var handler = new SaveDataSourceHandler(
            Substitute.For<IDataSourceStore>(), secrets, access, Substitute.For<IUnitOfWork>(),
            Substitute.For<IAuditWriter>(), user, Substitute.For<IClock>(), net);

        try
        {
            await handler.CreateAsync(
                "SRC", new Dictionary<string, string> { ["uk"] = "Джерело" }, ExternalTransport.PiWebApi,
                endpoint, secondary, null, null, null, default);
            return null;
        }
        catch (BusinessRuleException e)
        {
            return e;
        }
    }

    /// <summary>
    /// PT-5 (пентест 2026-11): джерело із секретом у заголовку (<c>Basic</c>/<c>Bearer</c>) не зберігається з адресою
    /// <c>http://</c> — секрет і зібрані значення пішли б мережею відкритим текстом. <c>https://</c>, Negotiate і явний
    /// дозвіл <c>PiWebApi:AllowInsecureHttp = true</c> — проходять.
    /// </summary>
    /// <remarks>Без виправлення перший і другий рядки (відмова) червоні: адреса зберігалась.</remarks>
    [Theory]
    [InlineData("http://pi.corp.local/piwebapi", "Bearer x", false, true)]
    [InlineData("HTTP://pi.corp.local/piwebapi", "Basic dTpw", false, true)]
    [InlineData("https://pi.corp.local/piwebapi", "Bearer x", false, false)]
    [InlineData("http://pi.corp.local/piwebapi", "Negotiate", false, false)]
    [InlineData("http://pi.corp.local/piwebapi", null, false, false)]
    [InlineData("http://pi.corp.local/piwebapi", "Bearer x", true, false)]
    [Trait("Finding", "PT-5")]
    public async Task Секрет_у_заголовку_не_зберігається_з_адресою_http(
        string address, string? secret, bool allowInsecureHttp, bool refusedExpected)
    {
        var refused = await TryCreateWithSecret(address, null, secret, new HttpFlagNetwork(allowInsecureHttp));

        if (!refusedExpected)
        {
            // Політику адреси пройдено. Далі діють інші правила збереження (напр. повторне введення секрету для
            // нової адреси) — їхня відмова тут не предмет; головне, що це НЕ відмова схеми.
            Assert.NotEqual("err.ECR-REQ-0422.dataSourceEndpointScheme", refused?.Details?["messageKey"]);
            return;
        }

        Assert.NotNull(refused);
        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointScheme", refused.Details!["messageKey"]);
        Assert.Equal("endpoint", refused.Details!["field"]);
    }

    [Fact]
    [Trait("Finding", "PT-5")]
    public async Task Секрет_у_заголовку_запасна_адреса_http_теж_відхиляється_і_без_порту_мережі_заборонено()
    {
        var spare = await TryCreateWithSecret(
            "https://pi.corp.local/x", "http://pi2.corp.local/x", "Bearer x", new HttpFlagNetwork(false));
        Assert.Equal("secondaryEndpoint", spare!.Details!["field"]);
        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointScheme", spare.Details!["messageKey"]);

        // Без порту мережі (тестові фабрики) — як за замовчуванням: http із секретом не проходить.
        var noNetwork = await TryCreateWithSecret("http://pi.corp.local/x", null, "Bearer x", net: null);
        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointScheme", noNetwork!.Details!["messageKey"]);
    }

    [Fact]
    public async Task Запасна_адреса_теж_перевіряється()
    {
        var refused = await TryCreate("https://pi.corp.local/x", "http://127.0.0.1/", new FakeNetwork([]));

        Assert.Equal("secondaryEndpoint", refused!.Details!["field"]);
    }

    [Fact]
    public async Task Ім_я_що_розв_язується_у_linklocal_відхиляється_а_приватне_ім_я_дозволене()
    {
        var bad = await TryCreate("https://pi.corp.local/x", null, new FakeNetwork([], "10.0.0.5", "169.254.169.254"));
        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointHostForbidden", bad!.Details!["messageKey"]);

        var loop = await TryCreate("https://pi.corp.local/x", null, new FakeNetwork([], "::ffff:127.0.0.1"));
        Assert.NotNull(loop);

        var ok = await TryCreate("https://pi.corp.local/x", null, new FakeNetwork([], "10.0.0.5"));
        Assert.Null(ok);
    }

    [Fact]
    public async Task Хост_поза_allowlist_відхиляється_обробником()
    {
        var refused = await TryCreate("https://pi.other.local/x", null, new FakeNetwork(["*.corp.local"], "10.0.0.5"));

        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointHostNotAllowed", refused!.Details!["messageKey"]);
    }

    /// <summary>
    /// L3-09: файлові ключі менеджера драйверів ODBC (<c>FILEDSN</c>, <c>SAVEFILE</c>, <c>DRIVER</c> шляхом)
    /// обходили перевірку сервера: рядок без ключа сервера давав порожній перелік хостів, тобто «дозволено».
    /// </summary>
    [Theory]
    [InlineData(@"FILEDSN=\\evil\s\x.dsn")]
    [InlineData(@"filedsn = C:\dsn\x.dsn")]
    [InlineData(@"Driver={PI SQL Client};Server=af.corp.local;SAVEFILE=C:\ProgramData\x.dsn")]
    [InlineData(@"Driver=\\evil\s\odbc.dll;Server=af.corp.local")]
    [InlineData(@"Driver={C:\tmp\evil.dll};Server=af.corp.local")]
    [InlineData("Driver=/tmp/libevil.so;Server=af.corp.local")]
    [InlineData(@"DSN=PiSqlEcr;FileDsn=\\evil\s\x.dsn")]
    [InlineData(@"DSN=PiSqlEcr;File DSN=\\evil\s\x.dsn")]
    public void CheckSqlServerAddress_FileDsnUnc_Відмова(string address)
        => Assert.Equal(EndpointVerdict.Malformed, DataSourceEndpointPolicy.CheckSqlServerAddress(address));

    // ⚠ Лише правила хоста й файлових ключів; білий список драйвера/DSN (SRC-1) — CheckPiSqlClientConnectionString.
    [Theory]
    [InlineData("Driver={PI SQL Client};Server=af.corp.local;Integrated Security=SSPI")]
    [InlineData("DSN=PiSqlEcr")]
    [InlineData("Driver={ODBC Driver 18 for SQL Server};Server=af.corp.local")]
    public void CheckSqlServerAddress_ім_я_драйвера_і_системний_DSN_дозволені(string address)
        => Assert.Equal(EndpointVerdict.Allowed, DataSourceEndpointPolicy.CheckSqlServerAddress(address));

    /// <summary>L3-09 через обробник: відмова 422 з ключем некоректної адреси біля поля.</summary>
    [Fact]
    public async Task Обробник_PiSqlClient_FileDsn_422()
    {
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(11);
        access.BuildProfileAsync(11, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 11 }.Permission("Integration.Manage").Build());

        var handler = new SaveDataSourceHandler(
            Substitute.For<IDataSourceStore>(), Substitute.For<ISecretProvider>(), access,
            Substitute.For<IUnitOfWork>(), Substitute.For<IAuditWriter>(), user, Substitute.For<IClock>(), null);

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => handler.CreateAsync(
                "SQL1", new Dictionary<string, string> { ["uk"] = "AF" }, ExternalTransport.PiSqlClient,
                @"FILEDSN=\\evil\s\x.dsn", null, null, null, null, default));

        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointMalformed", refused.Details!["messageKey"]);
        Assert.Equal("endpoint", refused.Details!["field"]);
    }

    /// <summary>
    /// Рецензія an33b: IMDS AWS по IPv6 <c>fd00:ec2::254</c> (ULA, не fe80::/10) — metadata для всіх трьох
    /// транспортів: PiSqlClient (D-245), Sql (D-279), PI Web API (D-241).
    /// </summary>
    [Theory]
    [InlineData("fd00:ec2::254")]
    [InlineData("FD00:EC2:0:0:0:0:0:254")]
    [InlineData("[fd00:ec2::254]:1433")]
    public void Metadata_AWS_IPv6_відхиляється_всіма_транспортами(string host)
    {
        Assert.Equal(EndpointVerdict.HostForbidden, DataSourceEndpointPolicy.CheckSqlServerAddress(host));
        Assert.Equal(EndpointVerdict.HostForbidden, DataSourceEndpointPolicy.CheckSqlServerAddress($"Driver={{PI SQL Client}};Server={host}"));
        Assert.Equal(EndpointVerdict.HostForbidden, DataSourceEndpointPolicy.CheckSqlClientConnectionString($"Server={host};Integrated Security=true"));

        var bare = host.TrimStart('[').Split(']')[0];
        Assert.Equal(EndpointVerdict.HostForbidden, DataSourceEndpointPolicy.CheckAddress($"https://[{bare}]/piwebapi", false, null));
        Assert.True(DataSourceEndpointPolicy.IsLinkLocal(IPAddress.Parse(bare)));
        Assert.True(DataSourceEndpointPolicy.IsBlocked(IPAddress.Parse(bare)));
    }

    [Theory]
    [InlineData("fd00:ec2::253")]
    [InlineData("fd12:3456::1")]
    public void Інші_ULA_не_metadata(string host)
    {
        Assert.False(DataSourceEndpointPolicy.IsLinkLocal(IPAddress.Parse(host)));
        Assert.Equal(EndpointVerdict.Allowed, DataSourceEndpointPolicy.CheckSqlServerAddress(host));
    }
}
