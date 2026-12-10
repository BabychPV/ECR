// tests/Ecr.Application.Tests/DocumentDependencies/CollectionGraphTests.cs
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.DocumentDependencies;

/// <summary>
/// PI-FLOW-B (<c>D-600</c>): <see cref="CollectionGraph.Append"/> — вузли <c>source</c> / <c>sourceEntity</c> (вид і власник)
/// і ребра <c>collects</c> «джерело → сутність → шаблон / довідник»; ціль, якої немає серед вузлів, додається; спільна стеля
/// ребер чесна.
/// </summary>
/// <remarks>
/// Мутації в <c>CollectionGraph.Append</c>: не додавати ребро «джерело → сутність» - червоний перший тест; не додавати вузол
/// відсутньої цілі - червоний другий; <c>room</c> = <c>MaxEdges</c> (без урахування наявних) - червоний тест стелі.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "D-600")]
public sealed class CollectionGraphTests
{
    private static DependencyGraphDto Empty(params DependencyNodeDto[] nodes)
        => new("r", nodes, [], [], [], [], [], false);

    private static CollectionLinks Links(params CollectLink[] links)
        => new(
            [new CollectionSourceNode(7, "PI_AIR"), new CollectionSourceNode(8, "IDLE")],
            [
                new CollectionEntityNode(70, 7, SourceEntityKind.TemplateAttribute, "Flare_T", "Volume"),
                new CollectionEntityNode(71, 7, SourceEntityKind.Element, null, "0001"),
            ],
            links);

    [Fact]
    public void Джерело_і_сутності_стають_вузлами_з_видом_і_власником_а_зв_язки_ребрами_collects()
    {
        var graph = CollectionGraph.Append(
            Empty(new DependencyNodeDto("template", 1, "HSE400"), new DependencyNodeDto("registry", 2, "Flares")),
            Links(
                new CollectLink(70, CollectTarget.Template, 1, "HSE400", "entityFieldMap", 501, "T.Vol ← Value"),
                new CollectLink(70, CollectTarget.Template, 1, "HSE400", "entityFieldMap", 500, "T.Vol2 ← Value"),
                new CollectLink(71, CollectTarget.Registry, 2, "Flares", "registrySync", 71, null)));

        // Джерело без сутностей (IDLE) у граф не потрапляє.
        Assert.Single(graph.Nodes, n => n.Kind == "source");
        var entity = Assert.Single(graph.Nodes, n => n.Kind == "sourceEntity" && n.Id == 70);
        Assert.Equal(("TemplateAttribute", "Flare_T", "Volume"), (entity.EntityKind, entity.OwnerCode, entity.Code));

        Assert.All(graph.Edges, e => Assert.Equal(CollectionGraph.Collects, e.Kind));
        Assert.Contains(graph.Edges, e => e is { FromKind: "source", FromId: 7, ToKind: "sourceEntity", ToId: 70 });
        Assert.Contains(graph.Edges, e => e is { FromKind: "source", FromId: 7, ToKind: "sourceEntity", ToId: 71 });
        Assert.Contains(graph.Edges, e => e is { FromKind: "sourceEntity", FromId: 71, ToKind: "registry", ToId: 2 });

        // Два мапінги однієї пари «сутність → шаблон» — одне ребро з двома доказами за порядком Id.
        var into = Assert.Single(graph.Edges, e => e is { FromKind: "sourceEntity", FromId: 70, ToKind: "template", ToId: 1 });
        Assert.Equal([500, 501], into.Evidence.Select(v => v.Id));
        Assert.Equal(2, into.EvidenceTotal);
        Assert.Equal(("all", 0), (into.Scope, into.MonthMask));
        Assert.False(graph.Truncated);
    }

    [Fact]
    public void Ціль_якої_немає_серед_вузлів_додається_вузлом_а_наявна_не_дублюється()
    {
        var graph = CollectionGraph.Append(
            Empty(new DependencyNodeDto("template", 1, "HSE400")),
            Links(
                new CollectLink(70, CollectTarget.Template, 1, "HSE400", "entityFieldMap", 1, null),
                new CollectLink(70, CollectTarget.Template, 3, "LAND", "sourceEventMap", 2, "Events")));

        Assert.Single(graph.Nodes, n => n is { Kind: "template", Id: 1 });
        Assert.Equal("LAND", Assert.Single(graph.Nodes, n => n is { Kind: "template", Id: 3 }).Code);
    }

    [Fact]
    public void Ребра_збору_не_перевищують_спільної_стелі_і_урізання_чесне()
    {
        var existing = Enumerable.Range(0, GetDependencyGraphHandler.MaxEdges - 1)
            .Select(i => new DependencyEdgeDto("writesInto", "methodology", i, "template", 1, "all", 0, [], 0))
            .ToList();
        var graph = CollectionGraph.Append(
            Empty() with { Edges = existing },
            Links(new CollectLink(70, CollectTarget.Template, 1, "HSE400", "entityFieldMap", 1, null)));

        Assert.Equal(GetDependencyGraphHandler.MaxEdges, graph.Edges.Count);
        Assert.True(graph.Truncated);

        var roomy = CollectionGraph.Append(Empty() with { Edges = existing.Skip(10).ToList() }, Links());
        Assert.False(roomy.Truncated);
    }
}
