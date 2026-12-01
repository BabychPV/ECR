// tests/Ecr.Application.Tests/Templates/SaveTableRowExclusionHandlerTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// ✎ R3 row-active-condition F2 (AC-1, AC-4): правило таблиці «Rows excluded when» — лише в чернетці версії шаблону, лише
/// колонка-довідник цієї таблиці й записи ЇЇ довідника, з аудитом зміни; опублікована версія незмінна (зміна — новою версією).
/// </summary>
/// <remarks>
/// Мутації (локально, «build OK»): прибрати <c>EnsureStructurallyMutable</c> в обробнику — червоніє «опублікована»; прибрати
/// перевірку довідника записів — червоніє «чужий запис»; прибрати аудит — червоніє «зберігає».
/// </remarks>
public sealed class SaveTableRowExclusionHandlerTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);
    private const int StatusRegistry = 5;

    private readonly ITemplateVersionStore _store = Substitute.For<ITemplateVersionStore>();
    private readonly IMetadataCache _metadataCache = Substitute.For<IMetadataCache>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();
    private readonly TemplateVersion _version;
    private readonly TableDef _table;

    public SaveTableRowExclusionHandlerTests()
    {
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        _store.LockVersionForUpdateAsync(1, Arg.Any<CancellationToken>()).Returns(TemplateVersionStatus.Draft);

        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("S1");
        _table = builder.Table(sheet, "T1");
        builder.Column(_table, "Volume", CellDataType.Decimal);
        builder.Column(_table, "Status", CellDataType.Lookup).SetLookup(StatusRegistry);
        builder.Column(_table, "Fuel", CellDataType.String);
        _version = builder.Version();

        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(SaveTableRowExclusionHandler.Permission).Build());
        _store.GetWithStructureAsync(1, Arg.Any<CancellationToken>()).Returns(_version);
        _store.HasDocumentsAsync(1, Arg.Any<CancellationToken>()).Returns(false);
        _registries.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(0)
                .Select(id => new RegistryEntryStanding(id, id >= 900 ? 6 : StatusRegistry, true, false, null, null))
                .ToList());
    }

    private SaveTableRowExclusionHandler Handler()
        => new(_store, new ChangeClassifier(), _metadataCache, _audit, _uow, _clock, _access, _user, _registries);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC1")]
    public async Task Чернетка_зберігає_правило_з_аудитом_і_скидає_кеш()
    {
        var saved = await Handler().HandleAsync(
            1, "S1", "T1", new SaveTableRowExclusionCommand("Status", [77, 77, 76], EmptyIsExcluded: true, StatusRequired: true),
            CancellationToken.None);

        Assert.NotNull(saved);
        Assert.Equal("Status", saved!.StatusColumnCode);
        Assert.Equal([76L, 77L], saved.CountedEntryIds);
        Assert.True(saved.StatusRequired);
        Assert.Equal(new TableRowExclusion("Status", [76, 77], true, true).ToJson(), _table.RowExclusionJson);
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.EntityType == SaveTableRowExclusionHandler.AuditEntityType
                                               && r.Operation == "Create" && r.OldJson == null && r.NewJson == _table.RowExclusionJson),
            Arg.Any<CancellationToken>());
        await _metadataCache.Received(1).InvalidateAsync(1, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC4")]
    public async Task Опублікована_версія_правила_не_змінює_409()
    {
        _version.Publish(2, Now);

        var error = await Assert.ThrowsAsync<DomainException>(() => Handler().HandleAsync(
            1, "S1", "T1", new SaveTableRowExclusionCommand("Status", [77]), CancellationToken.None));

        Assert.Equal("ECR-TMPL-0409", error.ErrorCode);
        Assert.Null(_table.RowExclusionJson);
        await _audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC1")]
    [InlineData("Fuel", 77L, "err.ECR-TMPL-0422.rowExclusionColumn")]
    [InlineData("Nope", 77L, "err.ECR-TMPL-0422.rowExclusionColumn")]
    [InlineData("Status", 901L, "err.ECR-TMPL-0422.rowExclusionValues")]
    public async Task Колонка_не_довідник_або_чужий_запис_422(string column, long entry, string messageKey)
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(
            1, "S1", "T1", new SaveTableRowExclusionCommand(column, [entry]), CancellationToken.None));

        Assert.Equal("ECR-TMPL-0422", error.ErrorCode);
        Assert.Equal(messageKey, error.Details!["messageKey"]);
        Assert.Null(_table.RowExclusionJson);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC1")]
    public async Task Порожня_колонка_прибирає_правило()
    {
        _table.SetRowExclusion(new TableRowExclusion("Status", [77]));

        var saved = await Handler().HandleAsync(1, "S1", "T1", new SaveTableRowExclusionCommand(null, null), CancellationToken.None);

        Assert.Null(saved);
        Assert.Null(_table.RowExclusionJson);
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.Operation == "Delete" && r.NewJson == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "R3-F2-AC1")]
    public void Правило_розбирається_з_JSON_і_класифікує_статус()
    {
        var rule = TableRowExclusion.Parse("""{"statusColumn":"Land_Status","counted":[77],"emptyExcluded":true,"statusRequired":false}""");

        Assert.NotNull(rule);
        Assert.Equal("Land_Status", rule!.StatusColumnCode);
        Assert.Null(rule.ExcludedBecauseEmpty("77"));
        Assert.False(rule.ExcludedBecauseEmpty("78"));
        Assert.True(rule.ExcludedBecauseEmpty(null));
        Assert.Null(TableRowExclusion.Parse("{bad"));
        Assert.Null((rule with { EmptyIsExcluded = false }).ExcludedBecauseEmpty(null));
    }
}
