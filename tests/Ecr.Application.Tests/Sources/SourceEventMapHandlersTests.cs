// tests/Ecr.Application.Tests/Sources/SourceEventMapHandlersTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// Перелік, читання й створення мапінгу подій джерела (HSE301 A6): права й грант проєкту, валідація цілей, слід у
/// журналі структурних змін.
/// </summary>
/// <remarks>
/// ⚠ Обробники без бази; що запис справді проходить крізь індекси EF, доводить <c>SourceEventsApiTests</c>
/// (Ecr.Api.Tests) на реальному SQL Server.
/// </remarks>
public sealed class SourceEventMapHandlersTests : SourceEventMapTestBase
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Directive", "HSE301-A6")]
    public async Task Створення_мапінгу_пише_слід_у_журнал_структурних_змін_з_новим_станом_і_відповіддю_з_полями()
    {
        var dto = await Create().HandleAsync(Command(), default);

        Assert.Equal((77, EntityId, DocumentId, TableId, true), (dto.Id, dto.SourceEntityId, dto.DocumentId, dto.TableDefId, dto.IsActive));
        Assert.Equal(["$start", "$end", "$name", "Category"], dto.Fields.Select(f => f.SourceAttribute));
        await Audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.EntityType == "ext.SourceEventMap" && r.Operation == CreateSourceEventMapHandler.AuditOperation
                && r.EntityId == 77 && r.OldJson == null && r.ChangedByUserId == Actor
                && r.NewJson!.Contains("\"$start\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Directive", "HSE301-A6")]
    public async Task Явна_відповідність_значення_лягає_у_відповідь_і_лише_з_довідника_колонки()
    {
        var withMap = Command(category: Category(SourceEventValueKind.ValueMap, new SourceEventValueInput("зима", 501)));
        var dto = await Create().HandleAsync(withMap, default);

        var value = Assert.Single(dto.Fields.Single(f => f.SourceAttribute == "Category").Values);
        Assert.Equal(("зима", 501L), (value.SourceValue, value.RegistryEntryId));

        // Запис іншого довідника — 404, а не мовчазна відповідність, що ніколи не спрацює.
        var foreign = await Assert.ThrowsAsync<NotFoundException>(() => Create().HandleAsync(
            Command(category: Category(SourceEventValueKind.ValueMap, new SourceEventValueInput("літо", 888))), default));
        Assert.Equal("err.ECR-INT-0405.registryEntry", foreign.Details!["messageKey"]);

        var missing = await Assert.ThrowsAsync<NotFoundException>(() => Create().HandleAsync(
            Command(category: Category(SourceEventValueKind.ValueMap, new SourceEventValueInput("літо", 999))), default));
        Assert.Equal("err.ECR-INT-0405.registryEntry", missing.Details!["messageKey"]);
    }

    [Theory]
    [InlineData(GrantLevel.Write)]
    [InlineData(GrantLevel.Read)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Directive", "HSE301-A6")]
    public async Task Без_гранта_Manage_на_проєкт_документа_403_і_нічого_не_записано(GrantLevel level)
    {
        Profile(level);

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => Create().HandleAsync(Command(), default));

        Assert.Equal("err.ECR-AUTH-0403.noProjectManageGrant", denied.Details!["messageKey"]);
        await Store.DidNotReceiveWithAnyArgs().AddMapAsync(default!, default);
        await Audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
    }

    /// <summary>
    /// S18: документ проєкту, якого користувач не бачить (без гранта чи із забороною), — та сама 404
    /// <c>ECR-DOC-0404</c>, що й неіснуючий, а не 403 з номером чужого проєкту.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Directive", "S18")]
    public async Task Документ_невидимого_проєкту_це_та_сама_404_що_й_неіснуючий()
    {
        Store.FindDocumentAsync(DocumentId + 1, Arg.Any<CancellationToken>()).Returns((EventMapDocumentInfo?)null);
        var missing = await Assert.ThrowsAsync<NotFoundException>(
            () => Create().HandleAsync(Command() with { DocumentId = DocumentId + 1 }, default));

        Profile(GrantLevel.None);
        var hidden = await Assert.ThrowsAsync<NotFoundException>(() => Create().HandleAsync(Command(), default));

        Access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = Actor }.Permission("Integration.Manage")
                .Grant(ResourceKind.Project, ProjectId, GrantLevel.Manage).Deny(ResourceKind.Project, ProjectId).Build());
        var denied = await Assert.ThrowsAsync<NotFoundException>(() => Create().HandleAsync(Command(), default));

        foreach (var ex in new[] { hidden, denied })
        {
            Assert.Equal(missing.ErrorCode, ex.ErrorCode);
            Assert.Equal(missing.Details!["messageKey"], ex.Details!["messageKey"]);
            Assert.False(ex.Details.ContainsKey("projectId"));
        }

        await Store.DidNotReceiveWithAnyArgs().AddMapAsync(default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Directive", "S18")]
    public async Task Мапінг_документа_невидимого_проєкту_не_читається_ні_переліком_ні_карткою()
    {
        Access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Actor }.Permission("Integration.View").Build());
        Store.FindMapAsync(77, Arg.Any<CancellationToken>()).Returns(NewMap());
        Store.ListMapsAsync(Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns([NewMap()]);

        var reader = new ListSourceEventMapsHandler(Store, Access, User);
        Assert.Empty(await reader.ListAsync(null, default));
        var hidden = await Assert.ThrowsAsync<NotFoundException>(() => reader.GetAsync(77, default));
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => reader.GetAsync(404, default));

        Assert.Equal(missing.Details!["messageKey"], hidden.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Directive", "HSE301-A6")]
    public async Task Читання_мапінгів_доступне_View_а_без_права_403()
    {
        Access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Actor }.Permission("Integration.View").Grant(ResourceKind.Project, ProjectId, GrantLevel.Read).Build());
        Store.FindMapAsync(77, Arg.Any<CancellationToken>()).Returns(NewMap());
        Store.ListMapsAsync(Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns([NewMap()]);

        var reader = new ListSourceEventMapsHandler(Store, Access, User);
        Assert.Single(await reader.ListAsync(null, default));
        Assert.Equal(77, (await reader.GetAsync(77, default)).Id);
        await Assert.ThrowsAsync<NotFoundException>(() => reader.GetAsync(404, default));

        Access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Actor }.Permission("System.ViewHealth").Build());
        await Assert.ThrowsAsync<AccessDeniedException>(() => reader.ListAsync(null, default));
        await Assert.ThrowsAsync<AccessDeniedException>(() => reader.GetAsync(77, default));
    }

    /// <summary>A table of another template is named only to somebody who may read templates.</summary>
    [Theory]
    [InlineData(true, "Flare events (FLARE_EVENTS)")]
    [InlineData(false, null)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_table_of_another_template_is_named_to_a_reader_of_templates(bool readsTemplates, string? expected)
    {
        var profile = new AccessBuilder { UserId = Actor }.Permission("Integration.Manage").Grant(ResourceKind.Project, ProjectId, GrantLevel.Manage);
        Access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns((readsTemplates ? profile.Permission("Template.View") : profile).Build());
        Store.FindTargetTableAsync(TableId, Arg.Any<CancellationToken>()).Returns(new EventMapTableInfo(Table, VersionId + 1));

        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(() => Create().HandleAsync(Command(), default));

        Assert.Equal(expected, Assert.IsType<LocalizedText>(refusal.Details!["tableName"]).Get("en"));
    }

    /// <summary>A month column is named when it is a column of the table of the map; of another table the answer keeps the code.</summary>
    [Theory]
    [InlineData(TableId, "January (M01)")]
    [InlineData(TableId + 1, null)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_refused_month_column_is_named_within_the_table_of_the_map(int tableDefId, string? expected)
    {
        var month = new ColumnDef(
            tableDefId, EcrCode.Create("M01"), new LocalizedText(new Dictionary<string, string> { ["en"] = "January" }), 5, CellDataType.Decimal);
        month.SetMonth(true, 1);
        SetId(month, 5);
        Columns[5] = month;

        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Create().HandleAsync(Command() with { Fields = [.. Command().Fields, Field(5, "Volume")] }, default));

        Assert.Equal("err.ECR-INT-0422.eventMapMonthColumn", refusal.Details!["messageKey"]);
        Assert.Equal(expected, Assert.IsType<LocalizedText>(refusal.Details["targetColumnName"]).Get("en"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Directive", "HSE301-A6")]
    public async Task Відмови_валідації_цілей_не_пишуть_нічого()
    {
        // Немає обов'язкового $end — відмова домену (ECR-INT-0422), з ключем.
        var noEnd = Command() with { Fields = Command().Fields.Where(f => f.SourceAttribute != "$end").ToList() };
        var domain = await Assert.ThrowsAsync<DomainException>(() => Create().HandleAsync(noEnd, default));
        Assert.Equal("err.ECR-INT-0422.eventMapStartEndRequired", domain.Details!["messageKey"]);

        // Не динамічна таблиця.
        Table = NewTable(TableRowMode.Fixed);
        var fixedTable = await Assert.ThrowsAsync<DomainException>(() => Create().HandleAsync(Command(), default));
        Assert.Equal("err.ECR-INT-0422.eventMapTargetNotDynamic", fixedTable.Details!["messageKey"]);
        Table = NewTable(TableRowMode.Dynamic);

        // Таблиця іншої версії шаблону, ніж у проєкту документа.
        Store.FindTargetTableAsync(TableId, Arg.Any<CancellationToken>()).Returns(new EventMapTableInfo(Table, VersionId + 1));
        var version = await Assert.ThrowsAsync<BusinessRuleException>(() => Create().HandleAsync(Command(), default));
        Assert.Equal("err.ECR-INT-0422.eventMapTableNotInDocument", version.Details!["messageKey"]);
        Store.FindTargetTableAsync(TableId, Arg.Any<CancellationToken>()).Returns(new EventMapTableInfo(Table, VersionId));

        // Другий мапінг тієї самої трійки.
        Store.MapExistsAsync(EntityId, DocumentId, TableId, Arg.Any<CancellationToken>()).Returns(true);
        var duplicate = await Assert.ThrowsAsync<BusinessRuleException>(() => Create().HandleAsync(Command(), default));
        Assert.Equal(("ECR-INT-0409", "err.ECR-INT-0409.eventMapExists"), (duplicate.ErrorCode, duplicate.Details!["messageKey"]));
        Store.MapExistsAsync(EntityId, DocumentId, TableId, Arg.Any<CancellationToken>()).Returns(false);

        // Невідомі сутність, документ, таблиця, колонка.
        await Assert.ThrowsAsync<NotFoundException>(() => Create().HandleAsync(Command() with { SourceEntityId = 404 }, default));
        await Assert.ThrowsAsync<NotFoundException>(() => Create().HandleAsync(Command() with { DocumentId = 404 }, default));
        await Assert.ThrowsAsync<NotFoundException>(() => Create().HandleAsync(Command() with { TableDefId = 404 }, default));
        var column = Command() with { Fields = [.. Command().Fields, new SourceEventFieldInput(404, "X", SourceEventAttributeScope.Event, SourceEventValueKind.Direct, null, null, null)] };
        var unknown = await Assert.ThrowsAsync<NotFoundException>(() => Create().HandleAsync(column, default));
        Assert.Equal("err.ECR-INT-0405.column", unknown.Details!["messageKey"]);

        await Store.DidNotReceiveWithAnyArgs().AddMapAsync(default!, default);
        await Audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
    }

    /// <summary>The time windows fill every row of the column, those of the events too. A mapping has a row of its own: no conflict.</summary>
    /// <param name="kind">What fills the column already.</param>
    /// <param name="refused">Whether the event mapping is refused.</param>
    [Theory]
    [InlineData(CellFillerKind.RowWindow, true)]
    [InlineData(CellFillerKind.Mapping, false)]
    [InlineData(CellFillerKind.Events, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "one-writer-of-a-cell")]
    public async Task Events_are_refused_only_on_a_column_with_time_windows(CellFillerKind kind, bool refused)
    {
        var fillers = Substitute.For<ICellFillers>();
        fillers.FindAsync(Arg.Any<IReadOnlyCollection<int>>(), null, Arg.Any<CancellationToken>()).Returns([new CellFiller(1, "VOLUME", null, kind)]);

        var refusal = await Record.ExceptionAsync(() => Create(fillers: fillers).HandleAsync(Command(), default));

        Assert.Equal(
            refused ? "err.ECR-INT-0409.columnFilledByRowWindow" : null,
            (refusal as BusinessRuleException)?.Details!["messageKey"]);
        await Store.Received(refused ? 0 : 1).AddMapAsync(Arg.Any<Ecr.Domain.Entities.External.SourceEventMap>(), Arg.Any<CancellationToken>());

        // Asked under the lock: otherwise two people in the same moment both pass.
        Received.InOrder(() =>
        {
            _ = fillers.HoldAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
            _ = fillers.FindAsync(Arg.Any<IReadOnlyCollection<int>>(), null, Arg.Any<CancellationToken>());
        });
    }

    private CreateSourceEventMapHandler Create(
        Ecr.Application.Permits.Groups.ILookupTargetResolver? groups = null, ICellFillers? fillers = null)
        => new(Store, Sources, Access, User, Uow, Audit, Clock, groups, fillers: fillers);

    /// <summary>
    /// PRMG: ціль колонки Category - ГРУПА (RegistryId) зі складом [RegistryId + 1]: явна відповідність на запис реєстру-члена
    /// (888) приймається, на запис поза складом - 404 як і раніше.
    /// Мутація: повернути пряме порівняння `column.LookupRegistryDefId != registryDefId` у BuildSpecsAsync - перший виклик 404.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "PRMG")]
    public async Task Явна_відповідність_на_запис_реєстру_члена_групи_приймається_а_поза_складом_ні()
    {
        var groups = new FakePermitGroupResolver().WithGroup(RegistryId, [RegistryId + 1]);

        var member = await Create(groups).HandleAsync(
            Command(category: Category(SourceEventValueKind.ValueMap, new SourceEventValueInput("зима", 888))), default);
        Assert.Equal(888L, Assert.Single(member.Fields.Single(f => f.SourceAttribute == "Category").Values).RegistryEntryId);

        groups.WithGroup(RegistryId, [RegistryId + 2]);
        var outside = await Assert.ThrowsAsync<NotFoundException>(() => Create(groups).HandleAsync(
            Command(category: Category(SourceEventValueKind.ValueMap, new SourceEventValueInput("літо", 888))), default));
        Assert.Equal("err.ECR-INT-0405.registryEntry", outside.Details!["messageKey"]);
    }

    /// <summary>Збіг реєстру цілі (501) - резолвер груп не кличеться (Land: 0 звернень).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "PRMG")]
    public async Task Явна_відповідність_зі_збігом_реєстру_цілі_не_кличе_резолвер_груп()
    {
        var groups = new FakePermitGroupResolver { ThrowOnUse = true };

        await Create(groups).HandleAsync(
            Command(category: Category(SourceEventValueKind.ValueMap, new SourceEventValueInput("зима", 501))), default);

        Assert.Equal(0, groups.Calls);
        Assert.Equal(0, groups.EnsureFreshCalls);
    }
}
