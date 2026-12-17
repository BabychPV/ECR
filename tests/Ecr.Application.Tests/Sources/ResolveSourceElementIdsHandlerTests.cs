// tests/Ecr.Application.Tests/Sources/ResolveSourceElementIdsHandlerTests.cs
using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// ✎ all1217-pi-data-flow: звірка ID елементів AF. AC-0 — два «1300-EDV-001»: ім'я позначається неоднозначним з переліком
/// кандидатів, ID НЕ вгадується; вибір адміністратора — лише з кандидатів. AC-U — інший шаблон: унікальне ім'я → ID.
/// </summary>
/// <remarks>Мутації: (R1) кілька кандидатів → перший (вгадування); (R2) вибір без перевірки кандидатів; (R3) токен ігнорується.</remarks>
public sealed class ResolveSourceElementIdsHandlerTests
{
    private const string Requirement = "ФВ-13.13";
    private const int AirId = 7;
    private const string Duplicate = "1300-EDV-001";

    private readonly ICollectionStore _sources = Substitute.For<ICollectionStore>();
    private readonly IDataSourceStore _dataSources = Substitute.For<IDataSourceStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly ISourceObjectCatalog _catalog = Substitute.For<ISourceObjectCatalog>();
    private readonly List<StructureChangeRecord> _changes = [];

    private readonly SourceEntity _duplicate;
    private readonly SourceEntity _unique;
    private readonly SourceEntity _token;
    private readonly SourceEntity _missing;
    private readonly SourceEntity _template;

    public ResolveSourceElementIdsHandlerTests()
    {
        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(CreateSourceEntityHandler.Permission).Build());
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));
        _audit.WriteStructureChangeAsync(Arg.Do<StructureChangeRecord>(_changes.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        _catalog.Transport.Returns(ExternalTransport.PiSqlClient);

        var source = new DataSource(
            EcrCode.Create("PI_AIR"), new LocalizedText(new Dictionary<string, string> { ["en"] = "PI_AIR" }),
            ExternalTransport.PiSqlClient, "Server=pi", "DataSource.PI_AIR");
        typeof(Entity<int>).GetProperty("Id")!.SetValue(source, AirId);
        _dataSources.FindAsync(AirId, Arg.Any<CancellationToken>()).Returns(source);

        _duplicate = Entity(11, $"{Duplicate}|Flow", SourceEntityKind.Attribute);
        _unique = Entity(12, "0001|Name_En", SourceEntityKind.Attribute);
        _token = Entity(13, "0002");
        _token.Describe(null, "?element=6f1c2d3e-0000-0000-0000-000000000002");
        _missing = Entity(14, "GONE");
        _template = Entity(15, "PermitMetaDataArea|Name_En", SourceEntityKind.TemplateAttribute);

        _sources.ListSourceEntitiesForReclassifyAsync(AirId, Arg.Any<CancellationToken>())
            .Returns([_duplicate, _unique, _token, _missing, _template]);
        _sources.FindSourceEntityAsync(11, Arg.Any<CancellationToken>()).Returns(_duplicate);

        _catalog.FindElementsByNameAsync(AirId, Duplicate, Arg.Any<CancellationToken>()).Returns(
        [
            new SourceElementCandidate("id-a", [$@"\Flaring\North\{Duplicate}"]),
            new SourceElementCandidate("id-b", [$@"\Flaring\South\{Duplicate}"]),
        ]);
        _catalog.FindElementsByNameAsync(AirId, "0001", Arg.Any<CancellationToken>())
            .Returns([new SourceElementCandidate("id-u", [@"\Permits\0001"])]);
        _catalog.FindElementsByNameAsync(AirId, "GONE", Arg.Any<CancellationToken>()).Returns([]);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Пробний_прогін_будує_звіт_без_запису()
    {
        var report = await Handler().HandleAsync(AirId, apply: false, CancellationToken.None);

        Assert.False(report.Applied);
        Assert.Equal(
            [
                (11, SourceElementIdState.Ambiguous, (string?)null, ResolveSourceElementIdsHandler.ReasonAmbiguous),
                (12, SourceElementIdState.Resolved, "id-u", ResolveSourceElementIdsHandler.ReasonUnique),
                (13, SourceElementIdState.Resolved, "6f1c2d3e-0000-0000-0000-000000000002", ResolveSourceElementIdsHandler.ReasonToken),
                (14, SourceElementIdState.NotFound, null, ResolveSourceElementIdsHandler.ReasonNotFound),
            ],
            report.Items.Select(i => (i.SourceEntityId, i.To, i.ElementId, i.Reason)));
        Assert.Equal(["id-a", "id-b"], report.Items[0].Candidates.Select(c => c.ElementId));
        Assert.Equal(SourceElementIdState.Unresolved, _duplicate.ElementIdState);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
        await _catalog.DidNotReceive().FindElementsByNameAsync(AirId, "0002", Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task AC0_запис_позначає_неоднозначне_і_не_вгадує_ID()
    {
        var report = await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);

        Assert.True(report.Applied);
        Assert.Equal((SourceElementIdState.Ambiguous, (string?)null), (_duplicate.ElementIdState, _duplicate.ExternalElementId));
        Assert.Equal((SourceElementIdState.Resolved, "id-u"), (_unique.ElementIdState, _unique.ExternalElementId));
        Assert.Equal(SourceElementIdState.Resolved, _token.ElementIdState);
        Assert.Equal(SourceElementIdState.NotFound, _missing.ElementIdState);
        Assert.Equal(4, _changes.Count);
        Assert.All(_changes, c => Assert.Equal(ResolveSourceElementIdsHandler.AuditOperation, c.Operation));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Каталог_не_відповів_рядок_не_змінюється()
    {
        _catalog.FindElementsByNameAsync(AirId, "0001", Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("pi down"));

        var report = await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);

        var item = Assert.Single(report.Items, i => i.SourceEntityId == 12);
        Assert.Equal(ResolveSourceElementIdsHandler.ReasonCatalogUnavailable, item.Reason);
        Assert.Equal(SourceElementIdState.Unresolved, _unique.ElementIdState);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Вибір_адміністратора_лише_з_кандидатів()
    {
        var ex = await Assert.ThrowsAsync<DomainException>(() => Handler().ChooseAsync(11, "id-zzz", CancellationToken.None));
        Assert.Equal(ResolveSourceElementIdsHandler.ElementIdInvalidKey, ex.Details!["messageKey"]);
        Assert.Equal(SourceElementIdState.Unresolved, _duplicate.ElementIdState);

        var item = await Handler().ChooseAsync(11, " id-b ", CancellationToken.None);

        Assert.Equal(("id-b", SourceElementIdState.Resolved), (item.ElementId, item.To));
        Assert.Equal(("id-b", SourceElementIdState.Resolved), (_duplicate.ExternalElementId, _duplicate.ElementIdState));
        await _sources.Received(1).SaveSourceEntityAsync(_duplicate, Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait("Requirement", Requirement)]
    [InlineData("?element=abc", "abc")]
    [InlineData("?element=", null)]
    [InlineData("?template=X", null)]
    [InlineData(@"\\AF\DB\0001", null)]
    [InlineData(null, null)]
    public void Токен_елемента(string? path, string? expected)
        => Assert.Equal(expected, ResolveSourceElementIdsHandler.TokenId(path));

    private ResolveSourceElementIdsHandler Handler()
        => new(
            _sources, _dataSources, [_catalog], _access, _user, _uow, _audit,
            new TestClock(new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc)),
            new SourceCatalogPolicy(TimeSpan.FromSeconds(30)));

    private static SourceEntity Entity(int id, string code, SourceEntityKind kind = SourceEntityKind.Element)
    {
        var entity = new SourceEntity(AirId, code, RegistrySourceKind.External, kind);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);
        return entity;
    }
}
