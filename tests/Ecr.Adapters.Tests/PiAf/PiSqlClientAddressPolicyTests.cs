using Ecr.Adapters.PiAf;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// L3-09: адаптер PiSqlClient перевіряє адресу ще раз перед з'єднанням — як <c>SqlDataSource</c> (L3-05):
/// джерело, збережене до появи політики (D-245: наявні ретроспективно не перевіряються), не ходить
/// службовим обліковим записом на link-local/metadata.
/// </summary>
/// <remarks>
/// ⚠ Без бази: відмова мусить настати ДО спроби з'єднання. Без фіксу ці тести йдуть у
/// <c>OdbcConnection.OpenAsync</c> (драйвера немає) і падають іншим кодом.
/// </remarks>
public sealed class PiSqlClientAddressPolicyTests
{
    [Theory]
    [InlineData("Driver={PI SQL Client};Server=169.254.169.254")]
    [InlineData("Driver={PI SQL Client};Server=tcp:169.254.169.254,80")]
    [InlineData("Driver={PI SQL Client};Server=2852039166")]
    [InlineData("Driver={PI SQL Client};Server=pi.example;Address=169.254.169.254")]
    [InlineData("Driver={PI SQL Client};Server=metadata.google.internal")]
    public async Task Заборонена_адреса_відмова_до_з_єднання(string endpoint)
    {
        var adapter = new PiSqlClientDataSource(StoreWith(endpoint), Substitute.For<ISecretProvider>());

        var error = await Assert.ThrowsAsync<SourceNotConfiguredException>(
            () => adapter.DiscoverAsync(1, CancellationToken.None));

        Assert.Equal("ECR-INT-0503", error.ErrorCode);
        Assert.Equal("err.ECR-INT-0503.endpointForbidden", error.Details!["messageKey"]);
        Assert.Equal("PIAF", error.Details["dataSource"]);
        Assert.DoesNotContain("169.254", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// SRC-1: рядок, збережений ДО білого списку драйверів, адаптер не передає менеджеру драйверів ODBC — інакше
    /// <c>Driver={SQL Server};…;Trusted_Connection=Yes</c> читав би базу ECR службовим обліковим записом. Відмова — до
    /// з'єднання, окремим ключем, що каже адміністратору виправити поле Endpoint.
    /// </summary>
    /// <remarks>
    /// ⚠ Без фіксу неіснуючий драйвер і DSN доходять до <c>OdbcConnection.OpenAsync</c> (IM002) і падають іншим кодом.
    /// </remarks>
    [Theory]
    [InlineData("Driver={ECR-SRC1-Немає-Драйвера};Server=ecr-sql.invalid;Database=ECR;Trusted_Connection=Yes")]
    [InlineData("DSN=EcrSrc1NoSuchDsn")]
    [InlineData("Driver={SQL Server};Server=ecr-sql.invalid;Database=ECR;Trusted_Connection=Yes")]
    [InlineData("Driver={PI SQL Client};Server=af.invalid;Dri ver={SQL Server}")]
    public async Task Чужий_драйвер_чи_DSN_збереженого_джерела_відмова_до_з_єднання(string endpoint)
    {
        var adapter = new PiSqlClientDataSource(StoreWith(endpoint), Substitute.For<ISecretProvider>());

        var error = await Assert.ThrowsAsync<SourceNotConfiguredException>(
            () => adapter.DiscoverAsync(1, CancellationToken.None));

        Assert.Equal("ECR-INT-0503", error.ErrorCode);
        Assert.Equal("err.ECR-INT-0503.endpointDriverNotAllowed", error.Details!["messageKey"]);
        Assert.Equal("PIAF", error.Details["dataSource"]);
        Assert.DoesNotContain("ecr-sql", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// SRC-7: ім'я сервера розв'язується ще раз перед з'єднанням, як у <c>SqlDataSource</c> (L3-05). Збереження перевірило
    /// ім'я тоді, але DNS міг змінитися (rebinding) — службовий обліковий запис не має піти на link-local/metadata.
    /// </summary>
    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("fd00:ec2::254")]
    [InlineData("0.0.0.0")]
    public async Task Ім_я_що_розв_язується_у_linklocal_відмова_до_з_єднання(string resolvedTo)
    {
        var asked = new List<string>();
        var adapter = new PiSqlClientDataSource(
            StoreWith("Driver={PI SQL Client};AF Server=af.rebind.example;AF Database=ECR"), Substitute.For<ISecretProvider>())
        {
            Resolve = (host, _) =>
            {
                asked.Add(host);
                return Task.FromResult(new[] { System.Net.IPAddress.Parse(resolvedTo) });
            },
        };

        var error = await Assert.ThrowsAsync<SourceNotConfiguredException>(
            () => adapter.DiscoverAsync(1, CancellationToken.None));

        Assert.Equal("err.ECR-INT-0503.endpointForbidden", error.Details!["messageKey"]);
        Assert.Equal(["af.rebind.example"], asked);
        Assert.DoesNotContain("169.254", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Приватна адреса чи ім'я, що не розв'язується, — не відмова політики: з'єднання йде до драйвера (тут — IM002).</summary>
    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData(null)]
    public async Task Приватна_адреса_чи_нерозв_язане_ім_я_не_відмова_політики(string? resolvedTo)
    {
        var adapter = new PiSqlClientDataSource(
            StoreWith("Driver={PI SQL Client};AF Server=af.corp.example;AF Database=ECR"), Substitute.For<ISecretProvider>())
        {
            Resolve = (_, _) => resolvedTo is null
                ? Task.FromException<System.Net.IPAddress[]>(new System.Net.Sockets.SocketException(11001))
                : Task.FromResult(new[] { System.Net.IPAddress.Parse(resolvedTo) }),
        };

        var error = await Record.ExceptionAsync(() => adapter.DiscoverAsync(1, CancellationToken.None));

        Assert.IsNotType<SourceNotConfiguredException>(error);
    }

    private static ICollectionStore StoreWith(string endpoint)
    {
        var store = Substitute.For<ICollectionStore>();

        var source = new DataSource(
            EcrCode.Create("PIAF"),
            new LocalizedText(new Dictionary<string, string> { ["uk"] = "PIAF" }),
            ExternalTransport.PiSqlClient,
            endpoint,
            "PiAf.Primary");

        store.FindDataSourceAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(source);

        return store;
    }
}
