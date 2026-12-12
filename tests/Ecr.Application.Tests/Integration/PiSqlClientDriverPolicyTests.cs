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

/// <summary>
/// SRC-1 (аудит джерел 2026-12): адреса PiSqlClient — рядок ODBC, і менеджер драйверів запускає БУДЬ-ЯКИЙ встановлений
/// драйвер, названий у <c>Driver=</c>. Без білого списку право <c>Integration.Manage</c> означало б
/// «<c>Driver={SQL Server};Server=&lt;SQL ECR&gt;;Database=ECR;Trusted_Connection=Yes</c>» — і власний SELECT майстра читав би
/// базу ECR службовим обліковим записом. Дозволено лише драйвер PI SQL Client (і те, що адміністратор явно додав
/// конфігурацією), <c>DSN=</c> — лише з білого списку конфігурації.
/// </summary>
/// <remarks>
/// Мутація (доказ): прибрати виклик <see cref="DataSourceEndpointPolicy.CheckPiSqlClientConnectionString"/> в обробнику —
/// червоніє <see cref="Обробник_відмовляє_чужому_драйверу_422"/>.
/// </remarks>
public sealed class PiSqlClientDriverPolicyTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("Driver={PI SQL Client};AF Server=af.corp.local;AF Database=ECR;Integrated Security=SSPI")]
    [InlineData("Driver=PI SQL Client;AF Server=af.corp.local;AF Database=ECR")]
    [InlineData("driver={pi sql client};AF Server=af.corp.local")]
    [InlineData("Driver={ PI SQL Client };Server=af.corp.local;Integrated Security=SSPI")]
    [InlineData("AF Server=af.corp.local;Driver={PI SQL Client}")]
    public void Драйвер_PI_SQL_Client_дозволено(string address)
        => Assert.Equal(EndpointVerdict.Allowed, DataSourceEndpointPolicy.CheckPiSqlClientConnectionString(address));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("Driver={SQL Server};Server=ecr-sql;Database=ECR;Trusted_Connection=Yes")]
    [InlineData("Driver={ODBC Driver 18 for SQL Server};Server=ecr-sql;Database=ECR;Trusted_Connection=Yes")]
    [InlineData("Driver={Microsoft Access Driver (*.mdb, *.accdb)};Server=x")]
    [InlineData("Driver={PI SQL Client 2};AF Server=af")]
    [InlineData("Driver={PI SQL};AF Server=af")]
    [InlineData("AF Server=af.corp.local;AF Database=ECR")]
    [InlineData("DSN=PiSqlEcr")]
    [InlineData("DSN=PiSqlEcr;Driver={PI SQL Client}")]
    [InlineData("Driver={PI SQL Client};Dri ver={SQL Server};Server=x")]
    [InlineData("af.corp.local")]
    public void Інший_драйвер_DSN_чи_без_драйвера_відмова(string address)
        => Assert.Equal(EndpointVerdict.DriverNotAllowed, DataSourceEndpointPolicy.CheckPiSqlClientConnectionString(address));

    /// <summary>
    /// Небезпечні ключі ті самі, що для SqlClient (D-279), плюс файлові ключі ODBC (<c>DBQ</c>, <c>DefaultDir</c>): навіть
    /// із дозволеним драйвером вони в адресі джерела не мають сенсу.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(@"Driver={PI SQL Client};AF Server=af;DBQ=\\evil\s\x.mdb")]
    [InlineData(@"Driver={PI SQL Client};AF Server=af;DefaultDir=\\evil\s")]
    [InlineData(@"Driver={PI SQL Client};AF Server=af;Default Dir=C:\x")]
    [InlineData(@"Driver={PI SQL Client};AF Server=af;AttachDBFilename=\\evil\s\x.mdf")]
    [InlineData("Driver={PI SQL Client};AF Server=af;Authentication=ActiveDirectoryManagedIdentity")]
    [InlineData("Driver={PI SQL Client};AF Server=af;ServerSPN=cifs/dc01")]
    [InlineData("Driver={PI SQL Client};AF Server=af;Enclave Attestation Url=attest.example")] // з `://` — уже Scheme
    [InlineData("Driver={PI SQL Client};AF Server=af;User Instance=true")]
    [InlineData(@"Driver={PI SQL Client};AF Server=af;Server Certificate=\\evil\s\c.cer")]
    public void Небезпечний_ключ_відмова(string address)
        => Assert.Equal(EndpointVerdict.ForbiddenOption, DataSourceEndpointPolicy.CheckPiSqlClientConnectionString(address));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("Driver={PI SQL Client};Server=169.254.169.254", EndpointVerdict.HostForbidden)]
    [InlineData(@"FILEDSN=\\evil\s\x.dsn", EndpointVerdict.Malformed)]
    [InlineData(@"Driver={C:\tmp\evil.dll};Server=af", EndpointVerdict.Malformed)]
    [InlineData("Driver={PI SQL Client;Server=af", EndpointVerdict.Malformed)]
    [InlineData("tcp://af", EndpointVerdict.Scheme)]
    [InlineData("", EndpointVerdict.Malformed)]
    public void Попередні_правила_адреси_діють_і_далі(string address, EndpointVerdict expected)
        => Assert.Equal(expected, DataSourceEndpointPolicy.CheckPiSqlClientConnectionString(address));

    /// <summary>Білий список розширює лише адміністратор машини конфігурацією: додатковий драйвер і системний DSN.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Конфігурація_додає_драйвер_і_DSN()
    {
        Assert.Equal(
            EndpointVerdict.Allowed,
            DataSourceEndpointPolicy.CheckPiSqlClientConnectionString("Driver={PI SQL Client x64};AF Server=af", ["{PI SQL Client x64}"], null));
        Assert.Equal(
            EndpointVerdict.Allowed,
            DataSourceEndpointPolicy.CheckPiSqlClientConnectionString("DSN=pisqlecr", null, ["PiSqlEcr"]));
        Assert.Equal(
            EndpointVerdict.DriverNotAllowed,
            DataSourceEndpointPolicy.CheckPiSqlClientConnectionString("DSN=Other", null, ["PiSqlEcr"]));
        // Порожні записи конфігурації нічого не дозволяють.
        Assert.Equal(
            EndpointVerdict.DriverNotAllowed,
            DataSourceEndpointPolicy.CheckPiSqlClientConnectionString("DSN=", null, ["", " "]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Обробник_відмовляє_чужому_драйверу_422()
    {
        var refused = await TryCreate("Driver={SQL Server};Server=ecr-sql;Database=ECR;Trusted_Connection=Yes", null, new FakeNetwork());

        Assert.NotNull(refused);
        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointDriverNotAllowed", refused.Details!["messageKey"]);
        Assert.Equal("endpoint", refused.Details["field"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Обробник_перевіряє_і_запасну_адресу()
    {
        var refused = await TryCreate(
            "Driver={PI SQL Client};AF Server=af;AF Database=ECR",
            "Driver={SQL Server};Server=ecr-sql;Database=ECR;Trusted_Connection=Yes",
            new FakeNetwork());

        Assert.NotNull(refused);
        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointDriverNotAllowed", refused.Details!["messageKey"]);
        Assert.Equal("secondaryEndpoint", refused.Details["field"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Обробник_небезпечний_ключ_422_і_DSN_з_конфігурації_дозволено()
    {
        var forbidden = await TryCreate(@"Driver={PI SQL Client};AF Server=af;DBQ=\\evil\s\x.mdb", null, new FakeNetwork());
        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointSqlForbiddenOption", forbidden!.Details!["messageKey"]);

        Assert.NotNull(await TryCreate("DSN=PiSqlEcr", null, new FakeNetwork()));
        Assert.Null(await TryCreate("DSN=PiSqlEcr", null, new FakeNetwork { Dsns = ["PiSqlEcr"] }));
        Assert.Null(await TryCreate("Driver={PI SQL Client};AF Server=af;AF Database=ECR;Integrated Security=SSPI", null, new FakeNetwork()));
    }

    private sealed class FakeNetwork : IEndpointNetwork
    {
        public IReadOnlyList<string> AllowedHosts { get; } = [];

        public IReadOnlyList<string> Dsns { get; init; } = [];

        public IReadOnlyList<string> PiSqlClientAllowedDsns => Dsns;

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("10.0.0.5")]);
    }

    private static async Task<BusinessRuleException?> TryCreate(string endpoint, string? spare, FakeNetwork net)
    {
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(11);
        access.BuildProfileAsync(11, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 11 }.Permission("Integration.Manage").Build());

        var handler = new SaveDataSourceHandler(
            Substitute.For<IDataSourceStore>(), Substitute.For<ISecretProvider>(), access,
            Substitute.For<IUnitOfWork>(), Substitute.For<IAuditWriter>(), user, Substitute.For<IClock>(), net);

        try
        {
            await handler.CreateAsync(
                "SQL1", new Dictionary<string, string> { ["uk"] = "AF" }, ExternalTransport.PiSqlClient,
                endpoint, spare, null, null, null, default);
            return null;
        }
        catch (BusinessRuleException e)
        {
            return e;
        }
    }
}
