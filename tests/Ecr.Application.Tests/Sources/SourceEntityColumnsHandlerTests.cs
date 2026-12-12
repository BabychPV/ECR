using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// integ-pi-source-wizard lane 2: <c>PUT /api/v1/sources/{id}/columns</c> — спосіб читання й обрані колонки з ролями цілком.
/// </summary>
public sealed class SourceEntityColumnsHandlerTests
{
    private const int EntityId = 21;

    private static readonly SourceEntityColumnDto[] Flare =
    [
        new("ID", SourceColumnRole.Key, "Подія", "Guid"),
        new("StartTime", SourceColumnRole.Start, "Початок", "DateTime"),
        new("Modified", SourceColumnRole.ChangedAt, "Змінено", "DateTime"),
        new("Volume", SourceColumnRole.Value, "Обʼєм", "Double"),
    ];

    private readonly ICollectionStore _sources = Substitute.For<ICollectionStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly SourceEntity _entity = new(3, "FlareEventFull_Manual_V", RegistrySourceKind.External, SourceEntityKind.TemplateView);

    public SourceEntityColumnsHandlerTests()
    {
        _user.UserId.Returns(9);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.Manage").Build());
        _sources.FindSourceEntityAsync(EntityId, Arg.Any<CancellationToken>()).Returns(_entity);
    }

    private SetSourceEntityColumnsHandler Handler() => new(_sources, _access, _user, _uow, _audit, Substitute.For<IClock>());

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Колонки_зберігаються_ключ_стає_атрибутом_і_пишеться_журнал()
    {
        var dto = await Handler().HandleAsync(EntityId, new SetSourceEntityColumnsCommand(SourceReadMethod.View, null, Flare), default);

        Assert.Equal(SourceReadMethod.View, dto.ReadMethod);
        Assert.Null(dto.KeyAttribute);
        Assert.Equal(Flare, dto.Columns);
        await _sources.Received(1).SaveSourceEntityAsync(
            Arg.Is<SourceEntity>(e => e.Columns.Count == 4 && e.KeyAttribute == null), Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.Operation == SetSourceEntityColumnsHandler.AuditOperation
                && r.NewJson!.Contains("\"columnName\":\"StartTime\"", StringComparison.Ordinal)
                && r.ChangeReason!.Contains(SetSourceEntityColumnsHandler.ReasonKey, StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Повтор_того_самого_набору_без_запису_й_журналу()
    {
        await Handler().HandleAsync(EntityId, new SetSourceEntityColumnsCommand(SourceReadMethod.View, null, Flare), default);
        _audit.ClearReceivedCalls();
        _sources.ClearReceivedCalls();

        await Handler().HandleAsync(EntityId, new SetSourceEntityColumnsCommand(SourceReadMethod.View, null, Flare), default);

        await _audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("DELETE FROM [Master].[Category].[V]")]
    [InlineData("SELECT * INTO t FROM [Master].[Category].[V]")]
    [InlineData("SELECT 1; DROP TABLE t")]
    public async Task Запит_не_лише_SELECT_422_до_збереження(string sql)
    {
        var error = await Assert.ThrowsAsync<DomainException>(() => Handler().HandleAsync(
            EntityId, new SetSourceEntityColumnsCommand(SourceReadMethod.Sql, sql, Flare), default));

        Assert.Equal(SetSourceEntityColumnsHandler.SelectOnlyKey, error.Details!["messageKey"]);
        Assert.Null(_entity.ReadMethod);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Власний_SELECT_зберігається()
    {
        var dto = await Handler().HandleAsync(
            EntityId,
            new SetSourceEntityColumnsCommand(SourceReadMethod.Sql, "SELECT ID, StartTime, Modified, Volume FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", Flare),
            default);

        Assert.Equal(SourceReadMethod.Sql, dto.ReadMethod);
        Assert.StartsWith("SELECT ID", dto.SourceSql, StringComparison.Ordinal);
    }

    /// <summary>✎ lane 3: запит без обох меж періоду читав би все джерело PI — відмова до збереження.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("SELECT ID, StartTime FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart")]
    [InlineData("SELECT ID, StartTime FROM [Master].[Category].[V]")]
    [InlineData("SELECT ID FROM [Master].[Category].[V] -- @PeriodStart @PeriodEnd")]
    public async Task Запит_без_обох_меж_періоду_422_до_збереження(string sql)
    {
        var error = await Assert.ThrowsAsync<DomainException>(() => Handler().HandleAsync(
            EntityId, new SetSourceEntityColumnsCommand(SourceReadMethod.Sql, sql, Flare), default));

        Assert.Equal(SetSourceEntityColumnsHandler.PeriodBoundsKey, error.Details!["messageKey"]);
        Assert.Null(_entity.ReadMethod);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Зміна_ключа_після_синку_422_keyAttributeLocked_і_нічого_не_збережено()
    {
        _entity.SetKeyAttribute("EFID");
        _sources.HasSyncedKeysAsync(_entity.Id, Arg.Any<CancellationToken>()).Returns(true);

        var error = await Assert.ThrowsAsync<DomainException>(() => Handler().HandleAsync(
            EntityId, new SetSourceEntityColumnsCommand(SourceReadMethod.View, null, Flare), default));

        Assert.Equal(SetSourceEntityKeyAttributeHandler.KeyLockedKey, error.Details!["messageKey"]);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Ключ_ID_на_синхронізованій_сутності_без_атрибута_не_змінює_ключ_і_не_дає_422()
    {
        // (a) Сутність уже синхронізована за row.Id (KeyAttribute = null); ключ «ID» — той самий ключ, а не новий атрибут.
        Assert.Null(_entity.KeyAttribute);
        _sources.HasSyncedKeysAsync(_entity.Id, Arg.Any<CancellationToken>()).Returns(true);

        var dto = await Handler().HandleAsync(EntityId, new SetSourceEntityColumnsCommand(SourceReadMethod.View, null, Flare), default);

        Assert.Equal(4, dto.Columns!.Count);
        Assert.Null(_entity.KeyAttribute);
        await _sources.Received(1).SaveSourceEntityAsync(Arg.Is<SourceEntity>(e => ReferenceEquals(e, _entity) && e.KeyAttribute == null), Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("ID")]
    [InlineData("id")]
    public async Task Ключ_ID_синк_бере_row_Id_а_не_значення_колонки(string keyColumn)
    {
        // (b) Синк ключує рядки й події через SourceRowKeys.KeyOf(row, KeyAttribute): з «ID» в атрибуті він шукав би «ID»
        // у Values (там його немає) і губив усі рядки.
        SourceEntityColumnDto[] columns = [Flare[0] with { ColumnName = keyColumn }, .. Flare[1..]];
        await Handler().HandleAsync(EntityId, new SetSourceEntityColumnsCommand(SourceReadMethod.View, null, columns), default);

        var row = new SourceRow("ef-1", "Подія 1", new Dictionary<string, object?> { ["Volume"] = 1.5 });
        Assert.Equal("ef-1", SourceRowKeys.KeyOf(row, _entity.KeyAttribute));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_права_403_а_сутності_немає_404()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.View").Build());
        await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            EntityId, new SetSourceEntityColumnsCommand(SourceReadMethod.View, null, Flare), default));
        await _sources.DidNotReceiveWithAnyArgs().FindSourceEntityAsync(default, default);

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.Manage").Build());
        await Assert.ThrowsAsync<NotFoundException>(() => Handler().HandleAsync(
            404, new SetSourceEntityColumnsCommand(SourceReadMethod.View, null, Flare), default));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Порушений_інваріант_домену_422_без_збереження()
    {
        var error = await Assert.ThrowsAsync<DomainException>(() => Handler().HandleAsync(
            EntityId, new SetSourceEntityColumnsCommand(SourceReadMethod.View, null, Flare[1..]), default));

        Assert.Equal(SourceEntity.ColumnsInvalidKey("Key"), error.Details!["messageKey"]);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
    }
}
