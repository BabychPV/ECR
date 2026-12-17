using System.Data;
using Ecr.Adapters.PiAf;
using Ecr.Application.Ports;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// ✎ all1217-pi-data-flow (PI-FLOW v2, людина 17.12): дерево AF у майстрі для БУДЬ-ЯКОГО шаблону й великих баз — елементи
/// за <c>ID</c> (імена повторюються), вузол шаблону без добутку «елементи × атрибути», повні шляхи елемента, реальні
/// значення шаблону. Форми рядків — як на живому PI Flert_real 17.12 (лише читання): шаблон <c>FlareValve_EDV</c> має два
/// елементи <c>1300-EDV-001</c> у різних гілках; <c>[Master].[Element].[ElementHierarchy]</c> дає <c>Path</c> батька
/// з <c>\</c> наприкінці.
/// </summary>
/// <remarks>
/// Мутаційні докази (2026-12-17, worktree all1217-pi-data-flow, кожна окремо, після — відкат):
/// М1 — у <c>ReadTemplateNodeAsync</c> ключ елементів знову за іменем → червоніє
/// <see cref="Елементи_з_однаковим_іменем_і_різним_ID_обидва_у_вузлі"/>;
/// М2 — <c>TemplateCommands</c> повертає <c>TemplateCommand</c> без перевизначення → червоніє
/// <see cref="Вузол_шаблону_без_перевизначення_два_запити_без_добутку"/>;
/// М3 — у <c>ReadTemplatePreviewRowsAsync</c> не фільтрувати за <c>ElementId</c> → червоніє
/// <see cref="Перегляд_шаблону_лише_обраний_елемент_і_імена_атрибутів"/>.
/// </remarks>
public sealed class PiSqlClientDataFlowV2Tests
{
    private const string Requirement = "ФВ-13.13";

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Елементи_з_однаковим_іменем_і_різним_ID_обидва_у_вузлі()
    {
        var a = Guid.Parse("d8460e62-f5a5-11f1-b85a-ac675d0aac34");
        var b = Guid.Parse("de3c5271-f5a5-11f1-b85a-ac675d0aac34");
        using var rows = new DataTable();
        rows.Columns.Add("ElementId", typeof(Guid));
        rows.Columns.Add("ElementName", typeof(string));
        rows.Rows.Add(a, "1300-EDV-001");
        rows.Rows.Add(b, "1300-EDV-001");
        rows.Rows.Add(a, "1300-EDV-001"); // повтор того самого елемента — раз

        var items = await PiSqlClientDataSource.ReadTemplateNodeAsync(rows.CreateDataReader(), "FlareValve_EDV", CancellationToken.None);

        Assert.Equal(
            [PiSqlClientDataSource.ElementNode(a.ToString()), PiSqlClientDataSource.ElementNode(b.ToString())],
            items.Where(i => i.Kind == SourceCatalogKinds.Element).Select(i => i.EntityPath));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Вузол_шаблону_без_перевизначення_два_запити_без_добутку()
    {
        var commands = Adapter().TemplateCommands("PIAF", "FlareValve_EDV", "Flow");

        Assert.Equal([SourceCatalogKinds.TemplateAttribute, SourceCatalogKinds.Element], commands.Select(c => c.Kind));
        Assert.Contains("[AttributeTemplate]", commands[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("[Master].[Element].[Attribute] ", commands[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("[Attribute]", commands[1].Text, StringComparison.Ordinal);
        Assert.All(commands, c => Assert.Equal(["FlareValve_EDV", "%Flow%"], c.Parameters.Select(p => p.Value)));
        Assert.DoesNotContain("FlareValve_EDV", string.Concat(commands.Select(c => c.Text)), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Перевизначений_запит_вузла_шаблону_лишається_одним()
    {
        var commands = Adapter(("PiSqlClient:CatalogTemplateQuery", "SELECT custom WHERE x = ?")).TemplateCommands("PIAF", "T", null);

        Assert.Equal("SELECT custom WHERE x = ?", Assert.Single(commands).Text);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Вузол_з_двох_читань_атрибути_спершу_і_одна_позначка_обрізання()
    {
        var node = PiSqlClientDataSource.TemplateNodeOrdered(
        [
            new SourceEntityDescriptor("E1", null, "?element=1", null, "Element", "1", SourceCatalogKinds.Element),
            PiAfCatalogReader.TruncatedMarker(1),
            new SourceEntityDescriptor("T|A", null, null, null, null, null, SourceCatalogKinds.TemplateAttribute),
            PiAfCatalogReader.TruncatedMarker(1),
        ]);

        Assert.Equal(
            [SourceCatalogKinds.TemplateAttribute, SourceCatalogKinds.Element, SourceCatalogKinds.Truncated],
            node.Select(i => i.Kind));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Шляхи_елемента_повні_найглибший_першим_без_повторів()
    {
        using var rows = new DataTable();
        rows.Columns.Add("Path", typeof(string));
        rows.Columns.Add("Name", typeof(string));
        rows.Rows.Add(@"\Flaring_Aggregate\A Island - HP Flare\", "1300-EDV-001");
        rows.Rows.Add(@"\Flaring\A Island - HP Flare\A-Island\Production Header A1\", "1300-EDV-001");
        rows.Rows.Add(@"\Flaring\A Island - HP Flare\A-Island\Production Header A1", "1300-EDV-001");

        var paths = await PiSqlClientDataSource.ReadElementPathsAsync(rows.CreateDataReader(), CancellationToken.None);

        Assert.Equal(
            [@"\Flaring\A Island - HP Flare\A-Island\Production Header A1\1300-EDV-001", @"\Flaring_Aggregate\A Island - HP Flare\1300-EDV-001"],
            paths);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Команда_шляхів_елемента_ID_параметром()
    {
        var id = Guid.NewGuid();

        var command = Adapter().ElementPathsCommand("PIAF", id.ToString());

        Assert.Equal(PiSqlClientDataSource.DefaultElementPathsQuery, command.Text);
        Assert.Equal([id], command.Parameters.Select(p => p.Value));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Перегляд_шаблону_лише_обраний_елемент_і_імена_атрибутів()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var (_, columns) = PiSqlClientDataSource.TemplateValuesText(
            PiSqlClientDataSource.DefaultTemplateElementValuesQuery, "PIAF", "FlareValve_EDV", ["CalculatedFlow", "Area"], units: false);
        using var rows = new DataTable();
        rows.Columns.Add("ElementId", typeof(Guid));
        rows.Columns.Add("ElementName", typeof(string));
        rows.Columns.Add("ElementID", typeof(Guid));
        rows.Columns.Add("V0", typeof(double));
        rows.Columns.Add("V1", typeof(string));
        rows.Rows.Add(a, "1300-EDV-001", a, 1.5, "A-Island");
        rows.Rows.Add(b, "1300-EDV-001", b, 2.5, "Drilling Island");

        var all = await PiSqlClientDataSource.ReadTemplatePreviewRowsAsync(rows.CreateDataReader(), columns, 5, null, CancellationToken.None);
        var one = await PiSqlClientDataSource.ReadTemplatePreviewRowsAsync(rows.CreateDataReader(), columns, 5, b.ToString(), CancellationToken.None);
        var capped = await PiSqlClientDataSource.ReadTemplatePreviewRowsAsync(rows.CreateDataReader(), columns, 1, null, CancellationToken.None);

        Assert.Equal([PiSqlClientDataSource.PreviewElementColumn, "CalculatedFlow", "Area"], all.Columns.Select(c => c.Name));
        Assert.Equal(2, all.Rows.Count);
        Assert.Equal(["1300-EDV-001", (object?)2.5, "Drilling Island"], Assert.Single(one.Rows));
        Assert.False(one.Truncated);
        Assert.True(capped.Truncated);
        Assert.Single(capped.Rows);
    }

    private static PiSqlClientDataSource Adapter(params (string Key, string? Value)[] values)
    {
        var settings = Substitute.For<ISecretProvider>();
        settings.Find(Arg.Any<string>()).Returns((string?)null);
        foreach (var (key, value) in values)
        {
            settings.Find(key).Returns(value);
        }

        return new PiSqlClientDataSource(Substitute.For<ICollectionStore>(), Substitute.For<ISecretProvider>(), settings);
    }
}
