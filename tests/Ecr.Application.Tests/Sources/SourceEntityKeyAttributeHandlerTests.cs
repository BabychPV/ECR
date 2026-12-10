using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// PI-FLOW-C2 (AC-8): атрибут бізнес-ключа змінюється після заведення — <c>PUT /api/v1/sources/{id}/key-attribute</c>.
/// </summary>
/// <remarks>
/// Мутаційні докази (2026-12-10, worktree <c>integ-pi-data-flow-c2</c>, кожна окремо, збірка зелена, після — відкат):
/// Е1 — прибрати <c>entity.SetKeyAttribute(keyAttribute)</c> → червоніють «задається», «знімається» і «422»;
/// Е2 — прибрати перевірку права → червоніє «без права»;
/// Е3 — прибрати «без змін — без запису» → червоніє «повтор без журналу».
/// </remarks>
public sealed class SourceEntityKeyAttributeHandlerTests
{
    private const int EntityId = 11;

    private readonly ICollectionStore _sources = Substitute.For<ICollectionStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly SourceEntity _entity = new(3, "PermitMetaDataArea_V", RegistrySourceKind.External, SourceEntityKind.TemplateView);

    public SourceEntityKeyAttributeHandlerTests()
    {
        _user.UserId.Returns(9);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.Manage").Build());
        _sources.FindSourceEntityAsync(EntityId, Arg.Any<CancellationToken>()).Returns(_entity);
    }

    private SetSourceEntityKeyAttributeHandler Handler()
        => new(_sources, _access, _user, _uow, _audit, Substitute.For<IClock>());

    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Атрибут_ключа_задається_зберігається_і_пишеться_в_журнал()
    {
        var dto = await Handler().HandleAsync(EntityId, " IssueId ", CancellationToken.None);

        Assert.Equal("IssueId", dto.KeyAttribute);
        await _sources.Received(1).SaveSourceEntityAsync(
            Arg.Is<SourceEntity>(e => e.KeyAttribute == "IssueId"), Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.Operation == SetSourceEntityKeyAttributeHandler.AuditOperation
                && r.OldJson!.Contains("\"keyAttribute\":null", StringComparison.Ordinal)
                && r.NewJson!.Contains("\"keyAttribute\":\"IssueId\"", StringComparison.Ordinal)
                && r.ChangeReason!.Contains(SetSourceEntityKeyAttributeHandler.ReasonKey, StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Null_знімає_ключ_а_повтор_того_самого_без_журналу()
    {
        _entity.SetKeyAttribute("IssueId");

        var dto = await Handler().HandleAsync(EntityId, null, CancellationToken.None);
        Assert.Null(dto.KeyAttribute);
        await _audit.ReceivedWithAnyArgs(1).WriteStructureChangeAsync(default!, default);

        _audit.ClearReceivedCalls();
        _sources.ClearReceivedCalls();
        await Handler().HandleAsync(EntityId, null, CancellationToken.None);
        await _audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
    }

    [Theory]
    [Trait("Requirement", "ФВ-13.13")]
    [InlineData("  ")]
    [InlineData("x129")]
    public async Task Порожній_чи_задовгий_422_і_не_пише(string keyAttribute)
    {
        var value = keyAttribute == "x129" ? new string('x', SourceEntity.MaxKeyAttributeLength + 1) : keyAttribute;

        var error = await Assert.ThrowsAsync<DomainException>(() => Handler().HandleAsync(EntityId, value, CancellationToken.None));

        Assert.Equal("err.ECR-REQ-0422.keyAttributeInvalid", error.Details!["messageKey"]);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
    }

    /// <summary>
    /// Самоогляд C2: за ключем уже синхронізовано записи довідника / подій — зміна ключа зробила б їх «зниклими» й завела
    /// дублікати. 422 <c>keyAttributeLocked</c>, нічого не пишемо. Мутація: прибрати перевірку
    /// <c>HasSyncedKeysAsync</c> у обробнику → червоне.
    /// </summary>
    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Після_синку_ключ_не_змінюється_422_і_не_пише()
    {
        _sources.HasSyncedKeysAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);

        var error = await Assert.ThrowsAsync<DomainException>(() => Handler().HandleAsync(EntityId, "IssueId", CancellationToken.None));

        Assert.Equal(SetSourceEntityKeyAttributeHandler.KeyLockedKey, error.Details!["messageKey"]);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
    }

    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Без_права_403_і_неіснуюча_сутність_404()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = 9 }.Build());
        await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(EntityId, "IssueId", CancellationToken.None));
        await _sources.DidNotReceiveWithAnyArgs().FindSourceEntityAsync(default, default);

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.Manage").Build());
        await Assert.ThrowsAsync<NotFoundException>(() => Handler().HandleAsync(404, "IssueId", CancellationToken.None));
    }
}
