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
/// fx-linklocal-resolve: Windows до розв'язання ВЛАСНОГО імені хоста завжди додає зоновані <c>fe80::…%N</c>
/// своїх інтерфейсів. Live: джерело Flert_real (PiSqlClient, <c>AF Server=work_machine</c>) не зберігалось і не
/// проходило «Перевірити з'єднання» — «link-local … refused». Правило імені —
/// <see cref="DataSourceEndpointPolicy.IsResolvedNameForbidden"/>, одне для всіх викликів.
/// </summary>
public sealed class ResolvedNameLinkLocalTests
{
    /// <summary>Точна форма <c>[Dns]::GetHostAddresses('work_machine')</c> з live.</summary>
    private static readonly string[] WorkMachine =
    [
        "192.168.1.73", "192.168.217.1", "192.168.238.1",
        "fe80::1c2b:3a4d:5e6f:7081%12", "fe80::a1b2:c3d4:e5f6:1%7", "fe80::99:88:77:66%19",
    ];

    private const string HumanEndpoint =
        "Driver={PI SQL Client};AF Server=work_machine;AF Database=Flert;Integrated Security=SSPI";

    private static IPAddress[] Ips(params string[] raw) => [.. raw.Select(IPAddress.Parse)];

    // ── Правило (чиста функція) ───────────────────────────────────────────────────────────────────

    [Fact]
    public void Форма_work_machine_v4_і_зоновані_fe80_дозволена_всіма_правилами_виклику()
    {
        // ⛔ Мутація: прибрати фільтр зонованих fe80 (ConnectableAddresses → усі адреси) — червоний.
        Assert.False(DataSourceEndpointPolicy.IsResolvedNameForbidden(Ips(WorkMachine), DataSourceEndpointPolicy.IsLinkLocal));
        Assert.False(DataSourceEndpointPolicy.IsResolvedNameForbidden(Ips(WorkMachine), DataSourceEndpointPolicy.IsBlocked));
        Assert.Equal(3, DataSourceEndpointPolicy.ConnectableAddresses(Ips(WorkMachine)).Count);
    }

    [Theory]
    [InlineData("fe80::1%3")]
    [InlineData("fe80::1%3", "fe80::2%5")]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%3", "fe80::2")]
    public void Лише_link_local_відхиляється(params string[] raw)
    {
        // ⛔ Мутація: прибрати `connectable.Count == 0` — лише зоновані fe80 проходять, червоний.
        Assert.True(DataSourceEndpointPolicy.IsResolvedNameForbidden(Ips(raw), DataSourceEndpointPolicy.IsLinkLocal));
        Assert.True(DataSourceEndpointPolicy.IsResolvedNameForbidden(Ips(raw), DataSourceEndpointPolicy.IsBlocked));
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("169.254.170.2")]
    [InlineData("169.254.1.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fd00:ec2::254%4")]
    public void Metadata_чи_v4_link_local_поруч_із_маршрутизованими_відхиляється(string bad)
    {
        // ⛔ Мутація: прибрати перевірку v4 169.254/0.0.0.0/8 чи metadata у правилі — червоний (правило виклику
        // `_ => false` не рятує: обов'язкові заборони — у самому правилі).
        var mixed = Ips([.. WorkMachine, bad]);

        Assert.True(DataSourceEndpointPolicy.IsResolvedNameForbidden(mixed, _ => false));
        Assert.True(DataSourceEndpointPolicy.IsResolvedNameForbidden(mixed, DataSourceEndpointPolicy.IsLinkLocal));
    }

    [Fact]
    public void Незонована_fe80_з_DNS_поруч_із_маршрутизованими_відхиляється_правилом_виклику()
        => Assert.True(DataSourceEndpointPolicy.IsResolvedNameForbidden(
            Ips("10.0.0.5", "fe80::1"), DataSourceEndpointPolicy.IsLinkLocal));

    [Fact]
    public void Порожнє_розв_язання_не_відмова_рішення_за_викликом()
        => Assert.False(DataSourceEndpointPolicy.IsResolvedNameForbidden([], DataSourceEndpointPolicy.IsLinkLocal));

    // ── AC-0: збереження / «Перевірити з'єднання» джерела людини ─────────────────────────────────

    [Theory]
    [InlineData(ExternalTransport.PiSqlClient, HumanEndpoint)]
    [InlineData(ExternalTransport.Sql, "Server=work_machine;Database=Flert;Integrated Security=SSPI")]
    public async Task AC0_джерело_на_work_machine_зберігається(ExternalTransport transport, string endpoint)
        => Assert.Null(await TryCreate(transport, endpoint, Ips(WorkMachine)));

    [Theory]
    [InlineData("fe80::1%3", "fe80::2%5")]
    [InlineData("192.168.1.73", "169.254.169.254")]
    [InlineData("192.168.1.73", "fe80::1%3", "fd00:ec2::254")]
    public async Task Ім_я_з_забороненим_розв_язанням_відхиляється_обробником(params string[] raw)
    {
        var refused = await TryCreate(ExternalTransport.PiSqlClient, HumanEndpoint, Ips(raw));

        Assert.NotNull(refused);
        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointSqlLinkLocal", refused.Details!["messageKey"]);
    }

    [Fact]
    public async Task PI_Web_API_на_імені_з_зонованими_fe80_зберігається_а_лише_fe80_ні()
    {
        Assert.Null(await TryCreate(ExternalTransport.PiWebApi, "https://work_machine/piwebapi", Ips(WorkMachine)));

        var refused = await TryCreate(ExternalTransport.PiWebApi, "https://work_machine/piwebapi", Ips("fe80::1%3"));
        Assert.Equal("err.ECR-REQ-0422.dataSourceEndpointHostForbidden", refused!.Details!["messageKey"]);
    }

    private sealed class FakeNetwork(IReadOnlyList<IPAddress> resolved) : IEndpointNetwork
    {
        public IReadOnlyList<string> AllowedHosts => [];

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(resolved);
    }

    private static async Task<BusinessRuleException?> TryCreate(
        ExternalTransport transport, string endpoint, IReadOnlyList<IPAddress> resolved)
    {
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(11);
        access.BuildProfileAsync(11, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 11 }.Permission("Integration.Manage").Build());

        var handler = new SaveDataSourceHandler(
            Substitute.For<IDataSourceStore>(), Substitute.For<ISecretProvider>(), access,
            Substitute.For<IUnitOfWork>(), Substitute.For<IAuditWriter>(), user, Substitute.For<IClock>(),
            new FakeNetwork(resolved));

        try
        {
            await handler.CreateAsync(
                "FLERT_REAL", new Dictionary<string, string> { ["uk"] = "Flert_real" }, transport,
                endpoint, null, null, null, null, default);
            return null;
        }
        catch (BusinessRuleException e)
        {
            return e;
        }
    }
}
