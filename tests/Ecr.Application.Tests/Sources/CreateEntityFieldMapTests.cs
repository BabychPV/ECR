// tests/Ecr.Application.Tests/Sources/CreateEntityFieldMapTests.cs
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
/// Заведення мапінгу поля джерела (Прогалина 1 директиви паритету зі старою
/// системою).
/// </summary>
/// <remarks>
/// ⛔ До <see cref="CreateEntityFieldMapHandler"/> <see cref="EntityFieldMap"/>
/// заводився лише двома статичними фабриками домену, і обидві викликалися
/// виключно з тестів — жодного шляху АПІ не було. Тести тут доводять саме
/// ЦЕЙ шлях: право, існування сутностей-цілей і сам запис.
/// </remarks>
public sealed class CreateEntityFieldMapTests
{
    private const int SourceEntityId = 5;

    /// <summary>Довідник, до якого прив'язана сутність у тестах мапінгу на поле реєстру.</summary>
    private const int BoundRegistryId = 70;

    /// <summary>Поле прив'язаного довідника.</summary>
    private const int OwnFieldId = 200;

    /// <summary>Поле СУСІДНЬОГО довідника.</summary>
    private const int ForeignFieldId = 300;

    /// <summary>Два проєкти колонки — навмисно не за зростанням id.</summary>
    private static readonly int[] UnorderedProjects = [42, 41];

    private readonly ICollectionStore _sources = Substitute.For<ICollectionStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IClock _clock = Substitute.For<IClock>();

    public CreateEntityFieldMapTests()
    {
        _user.UserId.Returns(9);

        // Підробка UoW виконує замикання транзакції, інакше запис і журнал (ФВ-12.10) не запустилися б.
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.Manage").Build());

        _sources.FindSourceEntityAsync(SourceEntityId, Arg.Any<CancellationToken>())
            .Returns(new SourceEntity(1, "AF01", RegistrySourceKind.External));

        _sources.ColumnDefExistsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);

        // Типово колонку не використовує жоден проєкт — мапінг нікого не зачіпає (S3).
        _sources.FindProjectIdsUsingColumnAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<int>());
        _sources.FindRegistryFieldOwnerAsync(OwnFieldId, Arg.Any<CancellationToken>()).Returns(BoundRegistryId);
        _sources.FindRegistryFieldOwnerAsync(ForeignFieldId, Arg.Any<CancellationToken>()).Returns(BoundRegistryId + 1);
        _sources.UnitExistsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);

        // ⚠ Повертає той самий об'єкт: обробник читає з нього Id/поля щойно
        // створеного мапінгу для DTO відповіді, так само як інші стори
        // повертають агрегат, з яким щойно працювали.
        _sources.AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<EntityFieldMap>());
    }

    private CreateEntityFieldMapHandler Handler() => new(_sources, _access, _user, _uow, _audit, _clock);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-12.10")]
    public async Task ФВ_12_10_створення_мапінгу_пише_запис_журналу_з_новим_станом_а_відмова_ні()
    {
        await Handler().HandleAsync(SourceEntityId, ColumnCommand(), CancellationToken.None);

        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.EntityType == "ext.EntityFieldMap" && r.Operation == CreateEntityFieldMapHandler.AuditOperation
                && r.OldJson == null && r.NewJson!.Contains("Flare_01_CO", StringComparison.Ordinal)
                && r.NewJson.Contains("\"targetKind\":\"Column\"", StringComparison.Ordinal)
                && r.ChangedByUserId == 9),
            Arg.Any<CancellationToken>());

        _audit.ClearReceivedCalls();
        await Assert.ThrowsAsync<NotFoundException>(
            () => Handler().HandleAsync(999, ColumnCommand(), CancellationToken.None));
        await _audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "D-3")]
    public async Task D3_мапінг_пари_що_вже_є_відхиляється_409_до_запису_а_нова_пара_проходить()
    {
        _sources.FieldMapExistsAsync(SourceEntityId, "Flare_01_CO", Arg.Any<CancellationToken>()).Returns(true);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(SourceEntityId, ColumnCommand(), CancellationToken.None));

        Assert.Equal(ErrorCodes.EntityFieldMapStateConflict, ex.ErrorCode);
        Assert.Equal(CreateEntityFieldMapHandler.DuplicateKey, ex.Details!["messageKey"]);
        await _sources.DidNotReceiveWithAnyArgs().AddFieldMapAsync(default!, default);

        // Контроль: інше поле тієї ж сутності заводиться.
        await Handler().HandleAsync(SourceEntityId, ColumnCommand(sourceField: "Flare_02_CO"), CancellationToken.None);
        await _sources.Received(1).AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The mapping that fills the cell was saved after the check and before the transaction. One of the same field is the duplicate, as when it
    /// comes later; one of another field is named as what fills the cell.
    /// </summary>
    /// <remarks>Mutation: leave out the last argument of <c>HoldFreeAsync</c> - the first one is red.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "D-3")]
    [InlineData(true, CreateEntityFieldMapHandler.DuplicateKey)]
    [InlineData(false, "err.ECR-INT-0409.cellFilledByMapping")]
    public async Task A_mapping_saved_after_the_check_is_refused_as_one_saved_before_it(bool sameField, string messageKey)
    {
        var saved = false;
        _sources.FieldMapExistsAsync(SourceEntityId, "Flare_01_CO", Arg.Any<CancellationToken>()).Returns(_ => saved && sameField);
        var fillers = Substitute.For<ICellFillers>();
        fillers.HoldAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            saved = true;
            return Task.CompletedTask;
        });
        fillers.FindAsync(Arg.Any<IReadOnlyCollection<int>>(), "R1", Arg.Any<CancellationToken>())
            .Returns([new CellFiller(100, "CO", "R1", CellFillerKind.Mapping)]);
        var handler = new CreateEntityFieldMapHandler(_sources, _access, _user, _uow, _audit, _clock, fillers: fillers);

        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(() => handler.HandleAsync(
            SourceEntityId,
            new CreateEntityFieldMapCommand("Flare_01_CO", FieldTargetKind.Column, 100, null, null, null, "R1", AggregationKind.Sum),
            CancellationToken.None));

        Assert.Equal((ErrorCodes.EntityFieldMapStateConflict, messageKey), (refusal.ErrorCode, refusal.Details!["messageKey"]));
        await _sources.DidNotReceiveWithAnyArgs().AddFieldMapAsync(default!, default);
    }

    /// <summary>A new mapping may not write a retired registry field; the answer is read under the registry row lock.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task A_mapping_onto_a_retired_registry_field_is_refused()
    {
        EntityBoundTo(BoundRegistryId);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.Manage").Permission("Registry.EditData").Build());
        _sources.LockRegistryFieldIsRetiredAsync(OwnFieldId, Arg.Any<CancellationToken>()).Returns(true);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(SourceEntityId, RegistryCommand(), CancellationToken.None));

        Assert.Equal("err.ECR-REG-0422.retiredFieldMapping", ex.Details!["messageKey"]);
        await _audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
    }

    /// <summary>Сутність джерела, прив'язана до <paramref name="registryDefId"/>.</summary>
    private void EntityBoundTo(int? registryDefId)
    {
        var entity = new SourceEntity(1, "AF01", RegistrySourceKind.External);
        entity.BindRegistry(registryDefId);

        _sources.FindSourceEntityAsync(SourceEntityId, Arg.Any<CancellationToken>()).Returns(entity);
    }

    private static CreateEntityFieldMapCommand RegistryCommand(
        int fieldId = OwnFieldId, string? targetRowKey = null, AggregationKind? aggregation = null)
        => new("Permit_Limit", FieldTargetKind.RegistryField, null, fieldId, null, null, targetRowKey, aggregation);

    private static CreateEntityFieldMapCommand ColumnCommand(
        string sourceField = "Flare_01_CO",
        int? targetColumnDefId = 100,
        int? sourceUnitId = null,
        int? targetUnitId = null,
        string? targetRowKey = null,
        AggregationKind? aggregation = null)
        => new(sourceField, FieldTargetKind.Column, targetColumnDefId, null, sourceUnitId, targetUnitId, targetRowKey, aggregation);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-13.11")]
    public async Task Мапінг_на_колонку_заводиться_і_повертається()
    {
        var dto = await Handler().HandleAsync(SourceEntityId, ColumnCommand(), CancellationToken.None);

        Assert.Equal("Flare_01_CO", dto.SourceField);
        Assert.Equal(FieldTargetKind.Column, dto.TargetKind);
        Assert.Equal(100, dto.TargetColumnDefId);
        Assert.Null(dto.TargetRegistryFieldDefId);
        Assert.True(dto.IsActive);

        await _sources.Received(1).AddFieldMapAsync(
            Arg.Is<EntityFieldMap>(m =>
                m.SourceEntityId == SourceEntityId
                && m.SourceField == "Flare_01_CO"
                && m.TargetColumnDefId == 100),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-13.11")]
    public async Task S3_мапінг_на_колонку_проєкту_без_гранта_Manage_дає_403_і_нічого_не_пише()
    {
        // ⛔ Колонку використовують два проєкти; на 41 грант є, на 42 — лише Write.
        // Integration.Manage без Manage-гранта на КОЖЕН проєкт не дає права
        // писати збором у його документи.
        _sources.FindProjectIdsUsingColumnAsync(100, Arg.Any<CancellationToken>()).Returns(UnorderedProjects);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Integration.Manage")
                .Grant(ResourceKind.Project, 41, GrantLevel.Manage)
                .Grant(ResourceKind.Project, 42, GrantLevel.Write)
                .Build());

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(SourceEntityId, ColumnCommand(), CancellationToken.None));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
        Assert.Equal("err.ECR-AUTH-0403.noProjectManageGrant", denied.Details!["messageKey"]);
        Assert.Equal("42", denied.Details!["projectId"]);
        await _sources.DidNotReceive().AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-13.11")]
    public async Task S3_мапінг_на_колонку_з_грантом_Manage_на_всі_проєкти_заводиться()
    {
        _sources.FindProjectIdsUsingColumnAsync(100, Arg.Any<CancellationToken>()).Returns(UnorderedProjects);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Integration.Manage")
                .Grant(ResourceKind.Project, 41, GrantLevel.Manage)
                .Grant(ResourceKind.Project, 42, GrantLevel.Manage)
                .Build());

        var dto = await Handler().HandleAsync(SourceEntityId, ColumnCommand(), CancellationToken.None);

        Assert.Equal(100, dto.TargetColumnDefId);
        await _sources.Received(1).AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-8.11")]
    public async Task Мапінг_на_поле_реєстру_заводиться()
    {
        EntityBoundTo(BoundRegistryId);

        // L4-07: запис збором у довідник вимагає ще й права на дані довідника.
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.Manage").Permission("Registry.EditData").Build());

        var dto = await Handler().HandleAsync(SourceEntityId, RegistryCommand(), CancellationToken.None);

        Assert.Equal(FieldTargetKind.RegistryField, dto.TargetKind);
        Assert.Equal(OwnFieldId, dto.TargetRegistryFieldDefId);
        Assert.Null(dto.TargetColumnDefId);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-8.11")]
    [InlineData("Permit_01", AggregationKind.Sum)]
    [InlineData("Permit_01", null)]
    [InlineData(null, AggregationKind.Last)]
    public async Task Мапінг_на_поле_реєстру_з_рядком_чи_агрегацією_відхиляється(
        string? targetRowKey, AggregationKind? aggregation)
    {
        // ⚠ Мутаційно НЕ доведено (класифікатор / рішення людини 2026-09-28).
        // Очікування, не перевірене прогоном: без перевірки `TargetRowKey/Aggregation`
        // у гілці RegistryField `CreateEntityFieldMapHandler.BuildTargetAsync`
        // перший і третій рядки дійшли б до запису, другий упав би доменним
        // ECR-INT-0422 замість 422 REQ.
        EntityBoundTo(BoundRegistryId);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                SourceEntityId, RegistryCommand(targetRowKey: targetRowKey, aggregation: aggregation),
                CancellationToken.None));

        Assert.Equal(ErrorCodes.RequestInvalid, ex.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.entityFieldMapRegistryFieldMaterialization", ex.Details!["messageKey"]);
        await _sources.DidNotReceive().AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-8.11")]
    public async Task Мапінг_на_поле_чужого_довідника_відхиляється()
    {
        // ⚠ Мутаційно НЕ доведено (класифікатор / рішення людини 2026-09-28).
        // Очікування, не перевірене прогоном: без порівняння
        // `entity.RegistryDefId != owner` мапінг на поле сусіднього довідника
        // заводився б, і синхронізація писала б у чужі записи.
        EntityBoundTo(BoundRegistryId);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(SourceEntityId, RegistryCommand(ForeignFieldId), CancellationToken.None));

        Assert.Equal(ErrorCodes.RequestInvalid, ex.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.entityFieldMapRegistryFieldForeign", ex.Details!["messageKey"]);
        Assert.Equal("300", ex.Details!["registryFieldDefId"]);
        await _sources.DidNotReceive().AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-8.11")]
    public async Task Мапінг_на_поле_реєстру_з_неприв_язаної_сутності_відхиляється()
    {
        // Сутність за замовчуванням конструктора класу — без довідника.
        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(SourceEntityId, RegistryCommand(), CancellationToken.None));

        Assert.Equal(ErrorCodes.RequestInvalid, ex.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.entityFieldMapRegistryNotBound", ex.Details!["messageKey"]);
        await _sources.DidNotReceive().AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-8.11")]
    public async Task Мапінг_на_колонку_не_вимагає_прив_язки_до_довідника()
    {
        // Контроль: нове правило стосується ЛИШЕ цілі RegistryField — колонка
        // з рядком і агрегацією від неприв'язаної сутності заводиться як раніше.
        var dto = await Handler().HandleAsync(
            SourceEntityId, ColumnCommand(targetRowKey: "Flare_01", aggregation: AggregationKind.Sum),
            CancellationToken.None);

        Assert.Equal("Flare_01", dto.TargetRowKey);
    }

    /// <summary>
    /// F1-02 (аудит 9): форма шле мапінг без одиниць; у колонку з одиницею (ФВ-16.1) він лягає з
    /// ціллю = одиницею колонки і ОГОЛОШЕНОЮ одиницею джерела = тією ж — перший збір звірить її з UOM
    /// атрибута й поставить мапінг на паузу, якщо в PI інша (ФВ-16.9).
    /// </summary>
    /// <remarks>
    /// МУТАЦІЙНИЙ ДОКАЗ: прибрати гілку <c>FindColumnUnitIdAsync</c> в <c>ApplyUnitsAsync</c> —
    /// обидві одиниці <c>null</c>, тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F1-02")]
    public async Task Мапінг_без_одиниць_у_колонку_з_одиницею_бере_одиницю_колонки_для_джерела_й_цілі()
    {
        _sources.FindColumnUnitIdAsync(100, Arg.Any<CancellationToken>()).Returns(12);

        var dto = await Handler().HandleAsync(SourceEntityId, ColumnCommand(), CancellationToken.None);

        Assert.Equal(12, dto.SourceUnitId);
        Assert.Equal(12, dto.TargetUnitId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F1-02")]
    public async Task Названа_одиниця_джерела_лишається_а_ціль_за_замовчуванням_одиниця_колонки()
    {
        _sources.FindColumnUnitIdAsync(100, Arg.Any<CancellationToken>()).Returns(12);

        var dto = await Handler().HandleAsync(SourceEntityId, ColumnCommand(sourceUnitId: 11), CancellationToken.None);

        Assert.Equal(11, dto.SourceUnitId);
        Assert.Equal(12, dto.TargetUnitId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F1-02")]
    public async Task Ціль_не_одиниця_колонки_відхиляється_до_запису()
    {
        _sources.FindColumnUnitIdAsync(100, Arg.Any<CancellationToken>()).Returns(12);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                SourceEntityId, ColumnCommand(sourceUnitId: 11, targetUnitId: 13), CancellationToken.None));

        Assert.Equal(ErrorCodes.RequestInvalid, error.ErrorCode);
        Assert.Equal(CreateEntityFieldMapHandler.TargetNotColumnUnitKey, error.Details!["messageKey"]);
        await _sources.DidNotReceive().AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F1-02")]
    public async Task Колонка_без_одиниці_мапінг_без_одиниць_як_раніше()
    {
        var dto = await Handler().HandleAsync(SourceEntityId, ColumnCommand(), CancellationToken.None);

        Assert.Null(dto.SourceUnitId);
        Assert.Null(dto.TargetUnitId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Одиниці_межі_ставляться_коли_названі()
    {
        var dto = await Handler().HandleAsync(
            SourceEntityId, ColumnCommand(sourceUnitId: 11, targetUnitId: 12), CancellationToken.None);

        Assert.Equal(11, dto.SourceUnitId);
        Assert.Equal(12, dto.TargetUnitId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Матеріалізація_з_рядком_і_агрегацією_ставиться()
    {
        var dto = await Handler().HandleAsync(
            SourceEntityId,
            ColumnCommand(targetRowKey: "Flare_01", aggregation: AggregationKind.Sum),
            CancellationToken.None);

        Assert.Equal("Flare_01", dto.TargetRowKey);
        Assert.Equal(AggregationKind.Sum, dto.Aggregation);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ECR-INT-0422")]
    public async Task Рядок_без_агрегації_відхиляється_доменом()
    {
        // ⛔ Мутаційний доказ: домен (EntityFieldMap.SetMaterialization) сам
        // відхиляє рядок-адресат без способу згортання — обробник цю
        // перевірку НЕ дублює, а лише пробрасує обидва значення разом. Тест
        // ловить регресію, якби хтось "спростив" виклик до одного параметра.
        var command = ColumnCommand(targetRowKey: "Flare_01", aggregation: null);

        var ex = await Assert.ThrowsAsync<DomainException>(
            () => Handler().HandleAsync(SourceEntityId, command, CancellationToken.None));

        Assert.Equal("ECR-INT-0422", ex.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Право_перевіряється_першим()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Build());

        await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(SourceEntityId, ColumnCommand(), CancellationToken.None));

        await _sources.DidNotReceive().FindSourceEntityAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ECR-INT-0404")]
    public async Task Неіснуюча_сутність_джерела_відхиляється()
    {
        _sources.FindSourceEntityAsync(SourceEntityId, Arg.Any<CancellationToken>())
            .Returns((SourceEntity?)null);

        var ex = await Assert.ThrowsAsync<NotFoundException>(
            () => Handler().HandleAsync(SourceEntityId, ColumnCommand(), CancellationToken.None));

        Assert.Equal(ErrorCodes.SourceEntityNotFound, ex.ErrorCode);
        Assert.Equal("err.ECR-INT-0404.sourceEntity", ex.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ECR-INT-0405")]
    public async Task Неіснуюча_колонка_ціль_відхиляється()
    {
        _sources.ColumnDefExistsAsync(100, Arg.Any<CancellationToken>()).Returns(false);

        var ex = await Assert.ThrowsAsync<NotFoundException>(
            () => Handler().HandleAsync(SourceEntityId, ColumnCommand(), CancellationToken.None));

        Assert.Equal(ErrorCodes.EntityFieldMapTargetNotFound, ex.ErrorCode);
        Assert.Equal("err.ECR-INT-0405.column", ex.Details!["messageKey"]);
        Assert.Equal("100", ex.Details!["columnDefId"]);

        // ⛔ Запис не мав статися: перевірка цілі йде ДО AddFieldMapAsync, а не
        // «спробувати й відкотити» — сховище не має транзакції для одного INSERT.
        await _sources.DidNotReceive().AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ECR-INT-0405")]
    public async Task Неіснуюче_поле_реєстру_ціль_відхиляється()
    {
        EntityBoundTo(BoundRegistryId);
        _sources.FindRegistryFieldOwnerAsync(OwnFieldId, Arg.Any<CancellationToken>()).Returns((int?)null);

        var ex = await Assert.ThrowsAsync<NotFoundException>(
            () => Handler().HandleAsync(SourceEntityId, RegistryCommand(), CancellationToken.None));

        Assert.Equal(ErrorCodes.EntityFieldMapTargetNotFound, ex.ErrorCode);
        Assert.Equal("err.ECR-INT-0405.registryField", ex.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ECR-UOM-0404")]
    public async Task Неіснуюча_одиниця_відхиляється()
    {
        _sources.UnitExistsAsync(11, Arg.Any<CancellationToken>()).Returns(false);

        var ex = await Assert.ThrowsAsync<NotFoundException>(
            () => Handler().HandleAsync(
                SourceEntityId, ColumnCommand(sourceUnitId: 11), CancellationToken.None));

        Assert.Equal(ErrorCodes.UnitNotFound, ex.ErrorCode);
        Assert.Equal("err.ECR-UOM-0404.unitId", ex.Details!["messageKey"]);
        Assert.Equal("11", ex.Details!["id"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ECR-REQ-0422")]
    public async Task Колонка_без_targetColumnDefId_відхиляється()
    {
        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(SourceEntityId, ColumnCommand(targetColumnDefId: null), CancellationToken.None));

        Assert.Equal(ErrorCodes.RequestInvalid, ex.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.entityFieldMapColumnRequired", ex.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ECR-REQ-0422")]
    public async Task Мапінг_на_колонку_з_targetRegistryFieldDefId_відхиляється()
    {
        var command = new CreateEntityFieldMapCommand(
            "Flare_01_CO", FieldTargetKind.Column, 100, 200, null, null, null, null);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(SourceEntityId, command, CancellationToken.None));

        Assert.Equal(ErrorCodes.RequestInvalid, ex.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.entityFieldMapColumnExtraField", ex.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ECR-REQ-0422")]
    public async Task Порожнє_поле_джерела_відхиляється()
    {
        // ⛔ Мутаційний доказ (`err.ECR-REQ-0422.entityFieldMapSourceField`):
        // прибери `messageKey` з кидка в `CreateEntityFieldMapHandler.HandleAsync`
        // — це твердження, і лише воно, червоніє; ErrorCode лишається тим самим.
        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(SourceEntityId, ColumnCommand(sourceField: "  "), CancellationToken.None));

        Assert.Equal(ErrorCodes.RequestInvalid, ex.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.entityFieldMapSourceField", ex.Details!["messageKey"]);
    }
}
