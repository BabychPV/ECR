// tests/Ecr.Application.Tests/Sources/ReclassifySourceEntitiesHandlerTests.cs
using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// AC-R (DESIGN-PI-FLOW §1 «Перенесення наявних»): команда перекласифікації наявних сутностей збору — пробний прогін
/// нічого не змінює; запис класифікує кожен клас рядків PI_AIR; каталог недоступний — рядки <c>x|y</c> не чіпаються.
/// </summary>
/// <remarks>
/// Мутація (збирається): у <c>Decide</c> перевірку <c>templates.Contains(owner)</c> замінити на <c>false</c> —
/// червоніє «запис класифікує кожен клас» (<c>PermitMetaDataArea|Name_En</c> стає Attribute, а не TemplateAttribute).
/// </remarks>
public sealed class ReclassifySourceEntitiesHandlerTests
{
    private const int AirId = 7;
    private const int WebId = 8;

    private readonly ICollectionStore _sources = Substitute.For<ICollectionStore>();
    private readonly IDataSourceStore _dataSources = Substitute.For<IDataSourceStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly ISourceCatalogReader _catalog = Substitute.For<ISourceCatalogReader>();
    private readonly List<StructureChangeRecord> _changes = [];
    private readonly List<SourceEntity> _air = [];

    private readonly SourceEntity _attrOfElement;
    private readonly SourceEntity _attrOfTemplate;
    private readonly SourceEntity _eventTemplate;
    private readonly SourceEntity _element;
    private readonly SourceEntity _template;
    private readonly SourceEntity _alreadyAttribute;

    public ReclassifySourceEntitiesHandlerTests()
    {
        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(CreateSourceEntityHandler.Permission).Build());
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));
        _audit.WriteStructureChangeAsync(Arg.Do<StructureChangeRecord>(_changes.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        Source(AirId, "PI_AIR", ExternalTransport.PiSqlClient);
        Source(WebId, "PI_WEB", ExternalTransport.PiWebApi);

        _element = Entity(11, AirId, "0001");
        _attrOfElement = Entity(12, AirId, "0001|Name_En");
        _template = Entity(13, AirId, "PermitMetaDataArea", SourceEntityKind.ElementTemplate);
        _attrOfTemplate = Entity(14, AirId, "PermitMetaDataArea|Name_En");
        _eventTemplate = Entity(15, AirId, "FlaringEvent");
        _alreadyAttribute = Entity(16, AirId, "0002|Flow", SourceEntityKind.Attribute);
        _air.AddRange([_element, _attrOfElement, _template, _attrOfTemplate, _eventTemplate, _alreadyAttribute]);

        _sources.ListSourceEntitiesForReclassifyAsync(AirId, Arg.Any<CancellationToken>()).Returns(_air);
        _sources.ListEventMappedSourceEntityIdsAsync(AirId, Arg.Any<CancellationToken>()).Returns([15]);
        _sources.ListEntityIdsLastChangedByOperationAsync(AirId, ReclassifySourceEntitiesHandler.AuditOperation, Arg.Any<CancellationToken>())
            .Returns([13, 16, 17, 18, 12, 14, 15]);
        _catalog.AttributesAsync(AirId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
        _catalog.BrowseAsync(AirId, null, Arg.Any<CancellationToken>()).Returns(
        [
            new SourceEntityDescriptor("PermitMetaDataArea", "PermitMetaDataArea", null, null, null, Kind: SourceCatalogKinds.ElementTemplate),
            new SourceEntityDescriptor("0001", "0001", @"\\AF\ECR_01_Air\0001", null, null),
        ]);
    }

    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task Пробний_прогін_звітує_але_нічого_не_змінює()
    {
        var report = await Handler().HandleAsync(AirId, apply: false, CancellationToken.None);

        Assert.False(report.Applied);
        Assert.Equal(SourceEntityKind.Attribute, Item(report, 12).ToKind);
        Assert.Equal(SourceEntityKind.Element, _attrOfElement.Kind);
        Assert.Equal(SourceEntityKind.Element, _attrOfTemplate.Kind);
        Assert.Equal(SourceEntityKind.Element, _eventTemplate.Kind);
        await _uow.DidNotReceiveWithAnyArgs().ExecuteInTransactionAsync(default!, default);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
        Assert.Empty(_changes);
    }

    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task Запис_класифікує_кожен_клас_рядків_PI_AIR_і_пише_журнал()
    {
        var report = await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);

        Assert.True(report.Applied);

        // 0001|Name_En: 0001 — елемент, не шаблон → атрибут елемента, власник — наявний елемент 0001.
        Assert.Equal(SourceEntityKind.Attribute, _attrOfElement.Kind);
        Assert.Equal(11, _attrOfElement.OwnerEntityId);
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonElementAttribute, Item(report, 12).Reason);

        // PermitMetaDataArea|Name_En: шаблон у корені каталогу → атрибут шаблону, власник — наявний рядок шаблону.
        Assert.Equal(SourceEntityKind.TemplateAttribute, _attrOfTemplate.Kind);
        Assert.Equal(13, _attrOfTemplate.OwnerEntityId);
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonElementTemplate, Item(report, 14).Reason);

        // Рядок мапінгу подій → шаблон подій.
        Assert.Equal(SourceEntityKind.EventTemplate, _eventTemplate.Kind);
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonEventMap, Item(report, 15).Reason);

        // Без `|` — лишається елементом; уже класифіковані — не в звіті й не змінені.
        Assert.Equal(SourceEntityKind.Element, _element.Kind);
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonStaysElement, Item(report, 11).Reason);
        Assert.DoesNotContain(report.Items, i => i.Id is 13 or 16);
        Assert.Equal(SourceEntityKind.Attribute, _alreadyAttribute.Kind);

        // ФВ-12.10: по запису на кожен змінений рядок, одна транзакція.
        Assert.Equal([12, 14, 15], _changes.Select(c => c.EntityId).Order());
        Assert.All(_changes, c => Assert.Equal(ReclassifySourceEntitiesHandler.AuditOperation, c.Operation));
        await _uow.ReceivedWithAnyArgs(1).ExecuteInTransactionAsync(default!, default);
    }

    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task PI_Web_API_шлях_з_атрибутом_лишається_елементом_і_каталог_не_читається()
    {
        var path = Entity(21, WebId, @"\\AF\DB\El|attr");
        _sources.ListSourceEntitiesForReclassifyAsync(WebId, Arg.Any<CancellationToken>()).Returns([path]);
        _sources.ListEventMappedSourceEntityIdsAsync(WebId, Arg.Any<CancellationToken>()).Returns([]);

        var report = await Handler().HandleAsync(WebId, apply: true, CancellationToken.None);

        Assert.Equal(SourceEntityKind.Element, path.Kind);
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonStaysElement, Assert.Single(report.Items).Reason);
        Assert.False(report.Applied);
        await _catalog.DidNotReceiveWithAnyArgs().BrowseAsync(default, default, default);
        Assert.Empty(_changes);
    }

    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task Каталог_недоступний_рядки_x_y_не_змінюються_а_подія_класифікується()
    {
        _catalog.BrowseAsync(AirId, null, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("PI мовчить"));

        var report = await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);

        Assert.Equal(SourceEntityKind.Element, _attrOfElement.Kind);
        Assert.Equal(SourceEntityKind.Element, _attrOfTemplate.Kind);
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonCatalogUnavailable, Item(report, 12).Reason);
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonCatalogUnavailable, Item(report, 14).Reason);
        Assert.Equal(SourceEntityKind.Element, Item(report, 14).ToKind);

        // Правило мапінгу подій від каталогу не залежить.
        Assert.Equal(SourceEntityKind.EventTemplate, _eventTemplate.Kind);
        Assert.Equal([15], _changes.Select(c => c.EntityId));
    }

    /// <summary>
    /// Самоогляд #1092: і шаблон, і елемент кореня звуться `PermitMetaDataArea` — `x|y` міг означати атрибут ОДНОГО
    /// елемента; не вгадуємо, рядок лишається елементом із причиною <c>conflict</c>.
    /// Мутація: прибрати перевірку <c>ambiguous</c> у <c>Decide</c> → червоне.
    /// </summary>
    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task Шаблон_і_елемент_з_одним_іменем_x_y_не_стає_атрибутом_шаблону()
    {
        _catalog.BrowseAsync(AirId, null, Arg.Any<CancellationToken>()).Returns(
        [
            new SourceEntityDescriptor("PermitMetaDataArea", "PermitMetaDataArea", null, null, null, Kind: SourceCatalogKinds.ElementTemplate),
            new SourceEntityDescriptor("PermitMetaDataArea", "PermitMetaDataArea", @"\\AF\ECR_01_Air\PermitMetaDataArea", null, null, Kind: SourceCatalogKinds.Element),
            new SourceEntityDescriptor("0001", "0001", @"\\AF\ECR_01_Air\0001", null, null),
        ]);

        var report = await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);

        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonConflict), (Item(report, 14).ToKind, Item(report, 14).Reason));
        Assert.Equal(SourceEntityKind.Element, _attrOfTemplate.Kind);
        Assert.DoesNotContain(_changes, c => c.EntityId == 14);
        Assert.Equal(SourceEntityKind.Attribute, Item(report, 12).ToKind);
    }

    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task Зайнята_цільова_пара_вид_код_дає_conflict_і_рядок_не_змінюється()
    {
        // Атрибут 0001|Name_En уже заведено окремим рядком виду Attribute (UQ_SourceEntity: DataSourceId, Kind, Code).
        _air.Add(Entity(17, AirId, "0001|Name_En", SourceEntityKind.Attribute));

        var report = await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);

        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonConflict, Item(report, 12).Reason);
        Assert.Equal(SourceEntityKind.Element, Item(report, 12).ToKind);
        Assert.Equal(SourceEntityKind.Element, _attrOfElement.Kind);
        Assert.DoesNotContain(_changes, c => c.EntityId == 12);
    }

    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task L1092_зворотний_хід_пробний_нічого_не_змінює_запис_повертає_все_в_Element_без_власника()
    {
        // L-рев'ю #1092: перекласифікація могла тихо загубити збір — потрібен зворотний хід.
        // Мутації: PlanRevert без перевірки зайнятої пари → 17 теж Element (дубль UQ), тест червоний;
        // Classify(Element, owner) замість null → OwnerEntityId 13 лишається, тест червоний.
        var withOwner = Entity(18, AirId, "PermitMetaDataArea|Code", SourceEntityKind.TemplateAttribute);
        withOwner.Classify(SourceEntityKind.TemplateAttribute, 13);
        var clash = Entity(17, AirId, "0001|Name_En", SourceEntityKind.Attribute); // 12 уже Element з тим самим кодом
        _air.AddRange([clash, withOwner]);

        var dry = await Handler().HandleAsync(AirId, apply: false, revert: true, CancellationToken.None);

        Assert.False(dry.Applied);
        Assert.Equal(SourceEntityKind.TemplateAttribute, withOwner.Kind);
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
        Assert.Empty(_changes);

        var report = await Handler().HandleAsync(AirId, apply: true, revert: true, CancellationToken.None);

        Assert.True(report.Applied);
        Assert.Equal([13, 16, 17, 18], report.Items.Select(i => i.Id).Order());
        foreach (var entity in new[] { _template, _alreadyAttribute, withOwner })
        {
            Assert.Equal(SourceEntityKind.Element, entity.Kind);
            Assert.Null(entity.OwnerEntityId);
            Assert.Equal(ReclassifySourceEntitiesHandler.ReasonRevert, Item(report, entity.Id).Reason);
        }

        Assert.Equal(SourceEntityKind.Attribute, clash.Kind);
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonConflict, Item(report, 17).Reason);
        Assert.Equal(SourceEntityKind.Attribute, Item(report, 17).ToKind);
        Assert.Equal([13, 16, 18], _changes.Select(c => c.EntityId).Order());
        await _uow.ReceivedWithAnyArgs(1).ExecuteInTransactionAsync(default!, default);
    }

    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task L1092_перекласифікація_і_зворотний_хід_повертають_рядки_PI_AIR_у_вихідний_стан()
    {
        await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);
        Assert.Equal(SourceEntityKind.EventTemplate, _eventTemplate.Kind);

        await Handler().HandleAsync(AirId, apply: true, revert: true, CancellationToken.None);

        foreach (var entity in new[] { _attrOfElement, _attrOfTemplate, _eventTemplate })
        {
            Assert.Equal(SourceEntityKind.Element, entity.Kind);
            Assert.Null(entity.OwnerEntityId);
        }
    }

    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task L1092_зворотний_хід_не_чіпає_рядок_створений_після_перекласифікації()
    {
        // fx-low-followups-1312 (огляд #1092 LOW): TemplateAttribute, створений новим інтерфейсом (остання структурна зміна —
        // не ReclassifySourceEntity), після revert лишається. Мутація: PlanRevert без reclassified.Contains → id 19 стає Element.
        var fromNewUi = Entity(19, AirId, "PermitMetaDataArea|Code", SourceEntityKind.TemplateAttribute);
        _air.Add(fromNewUi);

        var report = await Handler().HandleAsync(AirId, apply: true, revert: true, CancellationToken.None);

        Assert.Equal(SourceEntityKind.TemplateAttribute, fromNewUi.Kind);
        Assert.DoesNotContain(report.Items, i => i.Id == 19);
        Assert.DoesNotContain(_changes, c => c.EntityId == 19);
        Assert.Equal(SourceEntityKind.Element, _template.Kind);
    }

    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task L1092_елемент_з_іменем_шаблону_знайдений_запитом_за_іменем_робить_x_y_неоднозначним()
    {
        // fx-low-followups-1312 (огляд #1092 LOW): корінь PI SQL Client елементів не містить — елемент з іменем шаблону
        // шукається запитом «атрибути елемента за іменем». Мутація: прибрати цикл AttributesAsync у TemplatesAsync → 14 стає TemplateAttribute.
        _catalog.AttributesAsync(AirId, "PermitMetaDataArea", Arg.Any<CancellationToken>()).Returns(
            [new SourceEntityDescriptor("Name_En", "Name_En", null, null, null)]);

        var report = await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);

        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonConflict), (Item(report, 14).ToKind, Item(report, 14).Reason));
        Assert.Equal(SourceEntityKind.Element, _attrOfTemplate.Kind);
    }

    [Fact]
    [Trait("Card", "PI-FLOW-A")]
    public async Task L1092_запит_елемента_за_іменем_упав_x_y_лишається_неоднозначним()
    {
        _catalog.AttributesAsync(AirId, "PermitMetaDataArea", Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("RTQP down"));

        var report = await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);

        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonConflict, Item(report, 14).Reason);
        Assert.Equal(SourceEntityKind.Element, _attrOfTemplate.Kind);
    }

    /// <summary>
    /// fx-reclassify-detect-views (рішення людини 16.12): рядок <c>Element</c> PI SQL Client, чий код — вʼюха кореня каталогу
    /// (той самий корінь, що показує майстер «+ Add PI data»), стає <see cref="SourceEntityKind.TemplateView"/> з причиною
    /// <c>view</c>, без власника і без способу читання (його задає крок колонок майстра); зворотний хід повертає в Element.
    /// Мутація (збирається): у <c>Decide</c> гілку вʼюхи замінити на <c>staysElement</c> → червоне.
    /// </summary>
    [Fact]
    [Trait("Card", "fx-reclassify-detect-views")]
    public async Task Вʼюха_кореня_каталогу_стає_TemplateView_і_зворотний_хід_повертає_елемент()
    {
        var daily = Entity(31, AirId, "DailyReport_V");
        var auto = Entity(32, AirId, "EventsAuto_V");
        _air.AddRange([daily, auto]);
        _catalog.BrowseAsync(AirId, null, Arg.Any<CancellationToken>()).Returns(
        [
            new SourceEntityDescriptor("PermitMetaDataArea", "PermitMetaDataArea", null, null, null, Kind: SourceCatalogKinds.ElementTemplate),
            new SourceEntityDescriptor("0001", "0001", @"\\AF\ECR_01_Air\0001", null, null),
            new SourceEntityDescriptor("DailyReport_V", "DailyReport_V", null, null, null, Kind: SourceCatalogKinds.TemplateView),
            new SourceEntityDescriptor("EventsAuto_V", "EventsAuto_V", null, null, null, Kind: SourceCatalogKinds.TemplateView),
        ]);

        var dry = await Handler().HandleAsync(AirId, apply: false, CancellationToken.None);
        Assert.Equal((SourceEntityKind.TemplateView, "view"), (Item(dry, 31).ToKind, Item(dry, 31).Reason));
        Assert.Equal(SourceEntityKind.Element, daily.Kind);

        var report = await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);

        foreach (var view in new[] { daily, auto })
        {
            Assert.Equal(SourceEntityKind.TemplateView, view.Kind);
            Assert.Null(view.OwnerEntityId);
            Assert.Null(view.ReadMethod);
            Assert.Equal("view", Item(report, view.Id).Reason);
        }

        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonStaysElement), (Item(report, 11).ToKind, Item(report, 11).Reason));
        Assert.Contains(_changes, c => c.EntityId == 31);

        _sources.ListEntityIdsLastChangedByOperationAsync(AirId, ReclassifySourceEntitiesHandler.AuditOperation, Arg.Any<CancellationToken>())
            .Returns([31, 32]);
        await Handler().HandleAsync(AirId, apply: true, revert: true, CancellationToken.None);

        Assert.Equal((SourceEntityKind.Element, SourceEntityKind.Element), (daily.Kind, auto.Kind));
    }

    /// <summary>
    /// AC-U: те саме правило на іншому з'єднанні й інших кодах (без суфікса <c>_V</c>): вʼюха — TemplateView; ім'я, що є і
    /// вʼюхою, і елементом (запит атрибутів за іменем щось повернув) або і шаблоном, — <c>conflict</c>; запит за іменем упав —
    /// <c>catalogUnavailable</c>; не вʼюха — <c>staysElement</c>.
    /// </summary>
    [Fact]
    [Trait("Card", "fx-reclassify-detect-views")]
    public async Task AC_U_інше_зʼєднання_вʼюха_за_каталогом_без_правила_імені()
    {
        const int otherId = 9;
        Source(otherId, "PI_OTHER", ExternalTransport.PiSqlClient);
        var summary = Entity(41, otherId, "Emissions Summary");
        var plain = Entity(42, otherId, "Unit42");
        var twin = Entity(43, otherId, "Boiler");
        var templ = Entity(44, otherId, "Stack");
        var down = Entity(45, otherId, "Flow Totals");
        var suffixOnly = Entity(46, otherId, "Looks_V");
        _sources.ListSourceEntitiesForReclassifyAsync(otherId, Arg.Any<CancellationToken>()).Returns([summary, plain, twin, templ, down, suffixOnly]);
        _sources.ListEventMappedSourceEntityIdsAsync(otherId, Arg.Any<CancellationToken>()).Returns([]);
        _catalog.BrowseAsync(otherId, null, Arg.Any<CancellationToken>()).Returns(
        [
            new SourceEntityDescriptor("Stack", "Stack", null, null, null, Kind: SourceCatalogKinds.ElementTemplate),
            new SourceEntityDescriptor("Emissions Summary", "Emissions Summary", null, null, null, Kind: SourceCatalogKinds.TemplateView),
            new SourceEntityDescriptor("Boiler", "Boiler", null, null, null, Kind: SourceCatalogKinds.TemplateView),
            new SourceEntityDescriptor("Stack", "Stack", null, null, null, Kind: SourceCatalogKinds.TemplateView),
            new SourceEntityDescriptor("Flow Totals", "Flow Totals", null, null, null, Kind: SourceCatalogKinds.TemplateView),
        ]);
        _catalog.AttributesAsync(otherId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
        _catalog.AttributesAsync(otherId, "Boiler", Arg.Any<CancellationToken>())
            .Returns([new SourceEntityDescriptor("Temp", "Temp", null, null, null)]);
        _catalog.AttributesAsync(otherId, "Flow Totals", Arg.Any<CancellationToken>()).Throws(new TimeoutException("RTQP"));

        var report = await Handler().HandleAsync(otherId, apply: true, CancellationToken.None);

        Assert.Equal((SourceEntityKind.TemplateView, "view"), (Item(report, 41).ToKind, Item(report, 41).Reason));
        Assert.Equal(SourceEntityKind.TemplateView, summary.Kind);
        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonStaysElement), (Item(report, 42).ToKind, Item(report, 42).Reason));
        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonConflict), (Item(report, 43).ToKind, Item(report, 43).Reason));
        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonConflict), (Item(report, 44).ToKind, Item(report, 44).Reason));
        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonCatalogUnavailable), (Item(report, 45).ToKind, Item(report, 45).Reason));
        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonStaysElement), (Item(report, 46).ToKind, Item(report, 46).Reason));
        Assert.Equal([41], _changes.Select(c => c.EntityId));
    }

    /// <summary>Каталог не прочитався — рядок без <c>|</c> на PI SQL Client лишається елементом з причиною <c>catalogUnavailable</c>.</summary>
    [Fact]
    [Trait("Card", "fx-reclassify-detect-views")]
    public async Task Каталог_недоступний_рядок_без_риски_лишається_з_catalogUnavailable()
    {
        _catalog.BrowseAsync(AirId, null, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("PI мовчить"));

        var report = await Handler().HandleAsync(AirId, apply: true, CancellationToken.None);

        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonCatalogUnavailable), (Item(report, 11).ToKind, Item(report, 11).Reason));
        Assert.Equal(SourceEntityKind.Element, _element.Kind);
    }

    /// <summary>
    /// Корінь обрізано (понад стелю рівня) і вʼюхи в ньому немає — пошук на боці джерела за кодом (той самий, що в майстрі)
    /// знаходить її точним збігом імені.
    /// </summary>
    [Fact]
    [Trait("Card", "fx-reclassify-detect-views")]
    public async Task Обрізаний_корінь_вʼюху_знаходить_пошук_за_кодом()
    {
        var searchable = Substitute.For<ISearchableSourceCatalogReader>();
        var late = Entity(51, AirId, "ZZ_Late");
        _air.Add(late);
        searchable.BrowseAsync(AirId, null, Arg.Any<CancellationToken>()).Returns(
        [
            new SourceEntityDescriptor("PermitMetaDataArea", "PermitMetaDataArea", null, null, null, Kind: SourceCatalogKinds.ElementTemplate),
            new SourceEntityDescriptor(SourceCatalogKinds.TruncatedCode, "1000", null, null, null, Kind: SourceCatalogKinds.Truncated),
        ]);
        searchable.BrowseAsync(AirId, Arg.Is<string?>(p => p == null), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns([]);
        searchable.BrowseAsync(AirId, Arg.Is<string?>(p => p == null), Arg.Is<string?>("ZZ_Late"), Arg.Any<CancellationToken>()).Returns(
        [
            new SourceEntityDescriptor("ZZ_Late_Old", "ZZ_Late_Old", null, null, null, Kind: SourceCatalogKinds.TemplateView),
            new SourceEntityDescriptor("ZZ_Late", "ZZ_Late", null, null, null, Kind: SourceCatalogKinds.TemplateView),
        ]);
        searchable.AttributesAsync(AirId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);

        var report = await Handler(searchable).HandleAsync(AirId, apply: false, CancellationToken.None);

        Assert.Equal((SourceEntityKind.TemplateView, "view"), (Item(report, 51).ToKind, Item(report, 51).Reason));
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonStaysElement, Item(report, 11).Reason);
    }

    /// <summary>
    /// ✎ debts-1216 (огляд #1274 MED): пробний прогін і запис рахують одним правилом, а відповідь, що прийшла вже ПІСЛЯ межі
    /// очікування (читач проковтнув скасування й віддав порожньо), — «не знаємо» (catalogUnavailable, без змін), а не інша
    /// класифікація: інакше вʼюха з елементом-двійником у записі стала б TemplateView, хоча перегляд показав conflict.
    /// </summary>
    [Fact]
    [Trait("Card", "fx-reclassify-detect-views")]
    public async Task Відповідь_після_межі_очікування_не_дає_іншої_класифікації_ніж_перегляд()
    {
        const int otherId = 9;
        Source(otherId, "PI_OTHER", ExternalTransport.PiSqlClient);
        var twin = Entity(43, otherId, "Boiler");
        _sources.ListSourceEntitiesForReclassifyAsync(otherId, Arg.Any<CancellationToken>()).Returns([twin]);
        _sources.ListEventMappedSourceEntityIdsAsync(otherId, Arg.Any<CancellationToken>()).Returns([]);
        _catalog.BrowseAsync(otherId, null, Arg.Any<CancellationToken>()).Returns(
            [new SourceEntityDescriptor("Boiler", "Boiler", null, null, null, Kind: SourceCatalogKinds.TemplateView)]);
        var time = new Ecr.Application.Tests.Integration.ManualTimeProvider();
        var policy = new SourceCatalogPolicy(TimeSpan.FromSeconds(10)) { Time = time };
        var late = false;
        _catalog.AttributesAsync(otherId, "Boiler", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (!late)
            {
                return Task.FromResult<IReadOnlyList<SourceEntityDescriptor>>([new SourceEntityDescriptor("Temp", "Temp", null, null, null)]);
            }

            time.Advance(policy.Timeout);
            return Task.FromResult<IReadOnlyList<SourceEntityDescriptor>>([]);
        });

        var preview = await Handler(policy: policy).HandleAsync(otherId, apply: false, CancellationToken.None);
        late = true;
        var applied = await Handler(policy: policy).HandleAsync(otherId, apply: true, CancellationToken.None);

        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonConflict, Item(preview, 43).Reason);
        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonCatalogUnavailable), (Item(applied, 43).ToKind, Item(applied, 43).Reason));
        Assert.Equal(SourceEntityKind.Element, twin.Kind);
        Assert.Empty(_changes);
    }

    /// <summary>✎ debts-1216 (огляд #1274 LOW): імена PI нечутливі до регістру — код рядка й вʼюха каталогу з іншим регістром збігаються.</summary>
    [Fact]
    [Trait("Card", "fx-reclassify-detect-views")]
    public async Task Вʼюха_каталогу_збігається_з_кодом_без_урахування_регістру()
    {
        const int otherId = 9;
        Source(otherId, "PI_OTHER", ExternalTransport.PiSqlClient);
        var summary = Entity(41, otherId, "emissions summary");
        var twin = Entity(43, otherId, "BOILER");
        _sources.ListSourceEntitiesForReclassifyAsync(otherId, Arg.Any<CancellationToken>()).Returns([summary, twin]);
        _sources.ListEventMappedSourceEntityIdsAsync(otherId, Arg.Any<CancellationToken>()).Returns([]);
        _catalog.BrowseAsync(otherId, null, Arg.Any<CancellationToken>()).Returns(
        [
            new SourceEntityDescriptor("Emissions Summary", "Emissions Summary", null, null, null, Kind: SourceCatalogKinds.TemplateView),
            new SourceEntityDescriptor("Boiler", "Boiler", null, null, null, Kind: SourceCatalogKinds.TemplateView),
            new SourceEntityDescriptor("Boiler", "Boiler", null, null, null, Kind: SourceCatalogKinds.ElementTemplate),
        ]);
        _catalog.AttributesAsync(otherId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);

        var report = await Handler().HandleAsync(otherId, apply: false, CancellationToken.None);

        Assert.Equal((SourceEntityKind.TemplateView, ReclassifySourceEntitiesHandler.ReasonView), (Item(report, 41).ToKind, Item(report, 41).Reason));
        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonConflict), (Item(report, 43).ToKind, Item(report, 43).Reason));
    }

    /// <summary>
    /// ✎ debts-1216 (огляд #1274 LOW): драйвер без метаданих Views віддає корінь без вʼюх — рядок без <c>|</c> отримує явне
    /// «не знаємо» (catalogUnavailable), а не staysElement; рядки <c>x|y</c> класифікуються як і раніше.
    /// </summary>
    [Fact]
    [Trait("Card", "fx-reclassify-detect-views")]
    public async Task Драйвер_без_метаданих_вʼюх_дає_catalogUnavailable_для_рядка_без_риски()
    {
        var viewless = Substitute.For<IViewListingSourceCatalogReader>();
        viewless.BrowseAsync(AirId, null, Arg.Any<CancellationToken>()).Returns(
        [
            new SourceEntityDescriptor("PermitMetaDataArea", "PermitMetaDataArea", null, null, null, Kind: SourceCatalogKinds.ElementTemplate),
        ]);
        viewless.AttributesAsync(AirId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
        viewless.ListsViewsAsync(AirId, Arg.Any<CancellationToken>()).Returns(false);

        var report = await Handler(viewless).HandleAsync(AirId, apply: false, CancellationToken.None);

        Assert.Equal((SourceEntityKind.Element, ReclassifySourceEntitiesHandler.ReasonCatalogUnavailable), (Item(report, 11).ToKind, Item(report, 11).Reason));
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonElementTemplate, Item(report, 14).Reason);

        viewless.ListsViewsAsync(AirId, Arg.Any<CancellationToken>()).Returns(true);
        var listed = await Handler(viewless).HandleAsync(AirId, apply: false, CancellationToken.None);
        Assert.Equal(ReclassifySourceEntitiesHandler.ReasonStaysElement, Item(listed, 11).Reason);
    }

    private static SourceEntityReclassifyItem Item(SourceEntityReclassifyReport report, int id)
        => Assert.Single(report.Items, i => i.Id == id);

    private ReclassifySourceEntitiesHandler Handler(ISourceCatalogReader? catalog = null, SourceCatalogPolicy? policy = null)
        => new(
            _sources, _dataSources, _access, _user, _uow, _audit,
            new TestClock(new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc)), catalog ?? _catalog,
            policy ?? new SourceCatalogPolicy(TimeSpan.FromSeconds(30)));

    private void Source(int id, string code, ExternalTransport transport)
    {
        var source = new DataSource(
            EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }),
            transport, transport == ExternalTransport.PiWebApi ? "https://pi/piwebapi" : "Server=pi", "DataSource." + code);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(source, id);
        _dataSources.FindAsync(id, Arg.Any<CancellationToken>()).Returns(source);
    }

    private static SourceEntity Entity(
        int id, int dataSourceId, string code, SourceEntityKind kind = SourceEntityKind.Element)
    {
        var entity = new SourceEntity(dataSourceId, code, RegistrySourceKind.External, kind);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);
        return entity;
    }
}
