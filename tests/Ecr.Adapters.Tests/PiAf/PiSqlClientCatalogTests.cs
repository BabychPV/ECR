using System.Data;
using Ecr.Adapters.PiAf;
using Ecr.Application.Ports;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// PI-FLOW-A (<c>D-597</c>): ієрархічний каталог PI SQL Client — шаблон → елементи й атрибути шаблону → атрибути
/// елемента з власником у підписі.
/// </summary>
/// <remarks>
/// Рядки — у формі відповідей RTQP на <c>ECR_01_Air</c> (шаблони й імена — з експорту чинного рішення та зі скріна
/// колеги людини 09.12: <c>PermitMetaDataArea</c>, елементи <c>0001</c>/<c>0004</c>, атрибути <c>Name_En</c>,
/// <c>On_Offshore</c>, <c>Region</c>); живого PI з машини розробки немає (RTQP :5464/:5465 не відповідає).
/// <para>
/// Мутаційні докази (прогнано 2026-12-09 у власному worktree, кожна окремо, після — відкат):
/// М1 — у <c>ReadElementAttributesAsync</c> шлях = ім'я елемента (як у плаского каталогу) → червоніє
/// <see cref="Атрибут_елемента_адресою_збору_елемент_атрибут_і_власником_у_підписі"/>;
/// М2 — у <c>ReadTemplateNodeAsync</c> прибрати дедуплікацію атрибутів шаблону → червоніє
/// <see cref="Вузол_шаблону_кожен_атрибут_шаблону_один_раз_з_власником"/>;
/// М3 — у <c>BrowseAsync</c> прибрати ранній вихід для вузла елемента → червоніє
/// <see cref="Вузол_елемента_і_атрибути_шаблону_без_звернення_до_джерела"/>.
/// </para>
/// </remarks>
public sealed class PiSqlClientCatalogTests
{
    private const string Requirement = "ФВ-13.13";

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Корінь_шаблони_відкриваються_шаблони_подій_ні()
    {
        using var templates = Names("TemplateName");
        templates.Rows.Add("PermitMetaDataArea");
        templates.Rows.Add(DBNull.Value);
        using var events = Names("TemplateName");
        events.Rows.Add("HSE_401_Air");

        var et = await PiSqlClientDataSource.ReadRootNamesAsync(
            templates.CreateDataReader(), SourceCatalogKinds.ElementTemplate, CancellationToken.None);
        var eft = await PiSqlClientDataSource.ReadRootNamesAsync(
            events.CreateDataReader(), SourceCatalogKinds.EventTemplate, CancellationToken.None);

        var template = Assert.Single(et);
        Assert.Equal(
            ("PermitMetaDataArea", "?template=PermitMetaDataArea", SourceCatalogKinds.ElementTemplate),
            (template.Code, template.EntityPath, template.Kind));

        // Шаблон подій адресується іменем (вкладка подій), не відкривається: шляху немає.
        var eventTemplate = Assert.Single(eft);
        Assert.Equal(("HSE_401_Air", null, SourceCatalogKinds.EventTemplate), (eventTemplate.Code, eventTemplate.EntityPath, eventTemplate.Kind));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Вʼюха_підписана_своїм_шаблоном()
    {
        using var views = Names("ViewName", "TemplateName");
        views.Rows.Add("HSE_401_Air_V", "HSE_401_Air");

        var view = Assert.Single(await PiSqlClientDataSource.ReadRootNamesAsync(
            views.CreateDataReader(), SourceCatalogKinds.TemplateView, CancellationToken.None));

        Assert.Equal(("HSE_401_Air_V", "HSE_401_Air › HSE_401_Air_V", null), (view.Code, view.DisplayName, view.EntityPath));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Вузол_шаблону_кожен_атрибут_шаблону_один_раз_з_власником()
    {
        // Колега людини: «Name_En повторюється стільки разів, скільки елементів».
        using var rows = Attributes(withTemplate: false);
        // ✎ all1217-pi-data-flow: рядки одного елемента несуть ОДИН ID (як у RTQP); елементи тепер розрізняються за ID.
        foreach (var element in new[] { "0001", "0004" })
        {
            var id = Guid.NewGuid();
            rows.Rows.Add(element, "Name_En", DBNull.Value, "String", id);
            rows.Rows.Add(element, "On_Offshore", DBNull.Value, "String", id);
        }

        var items = await PiSqlClientDataSource.ReadTemplateNodeAsync(rows.CreateDataReader(), "PermitMetaDataArea", CancellationToken.None);

        var attributes = items.Where(i => i.Kind == SourceCatalogKinds.TemplateAttribute).ToList();
        Assert.Equal(["PermitMetaDataArea › Name_En", "PermitMetaDataArea › On_Offshore"], attributes.Select(a => a.DisplayName));

        // ⛔ Q2: атрибут шаблону не є адресою збору — шляху немає, код несе власника.
        Assert.All(attributes, a => Assert.Null(a.EntityPath));
        Assert.Equal("PermitMetaDataArea|Name_En", attributes[0].Code);

        var elements = items.Where(i => i.Kind == SourceCatalogKinds.Element).ToList();
        Assert.Equal([("0001", "PermitMetaDataArea › 0001"), ("0004", "PermitMetaDataArea › 0004")],
            elements.Select(e => (e.Code, e.DisplayName)));
        Assert.All(elements, e => Assert.NotNull(e.ExternalId));

        // ✎ Огляд #1089: вузол елемента — за його ID (імена елементів AF не унікальні). ✎ Огляд #1092: цей шлях —
        // навігаційний токен (`?…`), НЕ адреса збору; ідентичність елемента для збору — Code (ім'я).
        Assert.All(elements, e => Assert.Equal(PiSqlClientDataSource.ElementNode(e.ExternalId!), e.EntityPath));
        Assert.All(elements, e => Assert.StartsWith("?", e.EntityPath, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Атрибут_елемента_адресою_збору_елемент_атрибут_і_власником_у_підписі()
    {
        using var rows = Attributes(withTemplate: true);
        rows.Rows.Add("PermitMetaDataArea", "0001", "Name_En", DBNull.Value, "String", Guid.NewGuid());
        rows.Rows.Add("PermitMetaDataArea", "0001", "Region", "km2", "Double", Guid.NewGuid());

        // Той самий елемент у другій гілці AF (імена елементів у AF не унікальні) — кожен атрибут раз.
        rows.Rows.Add("PermitMetaDataArea", "0001", "Name_En", DBNull.Value, "String", Guid.NewGuid());

        var items = await PiSqlClientDataSource.ReadElementAttributesAsync(rows.CreateDataReader(), CancellationToken.None);

        Assert.Equal(
            [
                ("0001|Name_En", "0001|Name_En", "PermitMetaDataArea › 0001 › Name_En", (string?)null),
                ("0001|Region", "0001|Region", "PermitMetaDataArea › 0001 › Region", "km2"),
            ],
            items.Select(i => (i.Code, i.EntityPath, i.DisplayName, i.SourceUnitSymbol)));
        Assert.All(items, i => Assert.Equal(SourceCatalogKinds.Attribute, i.Kind));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Вузол_елемента_і_атрибути_шаблону_без_звернення_до_джерела()
    {
        // Дітей у вузла елемента немає, атрибути шаблону віддає вже BrowseAsync — третього звернення до PI не треба.
        var store = Substitute.For<ICollectionStore>();
        var adapter = new PiSqlClientDataSource(store, Substitute.For<ISecretProvider>(), Substitute.For<ISecretProvider>());

        Assert.Empty(await adapter.BrowseAsync(1, "0001", CancellationToken.None));
        Assert.Empty(await adapter.AttributesAsync(1, "?template=PermitMetaDataArea", CancellationToken.None));
        await store.DidNotReceiveWithAnyArgs().FindDataSourceAsync(default, default);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Порядок_рівня_шаблони_вʼюхи_події_атрибути_шаблону_елементи()
    {
        string[] kinds =
        [
            SourceCatalogKinds.Attribute, SourceCatalogKinds.Element, SourceCatalogKinds.TemplateAttribute,
            SourceCatalogKinds.EventTemplate, SourceCatalogKinds.TemplateView, SourceCatalogKinds.ElementTemplate,
        ];

        Assert.Equal(
            [
                SourceCatalogKinds.ElementTemplate, SourceCatalogKinds.TemplateView, SourceCatalogKinds.EventTemplate,
                SourceCatalogKinds.TemplateAttribute, SourceCatalogKinds.Element, SourceCatalogKinds.Attribute,
            ],
            kinds.OrderBy(SourceCatalogKinds.Rank));
    }

    private static DataTable Names(params string[] columns)
    {
        var table = new DataTable();
        foreach (var column in columns)
        {
            table.Columns.Add(column, typeof(string));
        }

        return table;
    }

    private static DataTable Attributes(bool withTemplate)
    {
        var table = new DataTable();
        if (withTemplate)
        {
            table.Columns.Add("TemplateName", typeof(string));
        }

        table.Columns.Add("ElementName", typeof(string));
        table.Columns.Add("AttributeName", typeof(string));
        table.Columns.Add("Uom", typeof(string));
        table.Columns.Add("DataType", typeof(string));
        table.Columns.Add("ElementId", typeof(Guid));
        return table;
    }
}
