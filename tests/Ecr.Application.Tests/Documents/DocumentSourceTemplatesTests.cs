using Ecr.Application.DocumentDependencies;
using Ecr.Application.Documents.Sources;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ no-hardcode-templates PR9d (людина 14.12: «надалі ми не маємо мати хардкоду»): шаблони-джерела документа — з графа
/// залежностей (прямі ребра DOCVALUE), а не код шаблону в клієнті. Коди — синтетичні (AC-U: будь-який шаблон-джерело).
/// </summary>
/// <remarks>
/// Мутації (build OK): прибрати фільтр <c>d.Direct</c> — червоне «лише прямі»; прибрати фільтр споживача — червоне «чужий
/// споживач»; прибрати <c>Order()</c> — червоне «за Id».
/// </remarks>
public sealed class DocumentSourceTemplatesTests
{
    private static DependencyNode Template(int id, string code) => new(new DependencyNodeRef(DependencyNodeKind.Template, id), code);

    private static DependencyGraphSnapshot Graph(params TemplateDependency[] dependencies)
        => new(
            "r1",
            [Template(1, "CONSUMER_Q"), Template(5, "SRC_GAS_Z"), Template(3, "SRC_FUEL_Y"), Template(8, "LINKED_ONLY"),
             Template(9, "OTHER_CONSUMER")],
            [],
            dependencies,
            [],
            [],
            []);

    private static TemplateDependency Edge(int source, int consumer, bool direct)
        => new(source, consumer, Ecr.Expressions.Binding.PeriodScope.Month, ViaTemplateFormula: true, ViaMethodology: false, Direct: direct);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Лише_прямі_ребра_споживача_за_Id_шаблону()
    {
        var graph = Graph(
            Edge(5, 1, direct: true),
            Edge(3, 1, direct: true),
            Edge(8, 1, direct: false),
            Edge(5, 9, direct: true),
            Edge(5, 1, direct: true));

        var result = GetDocumentSourceTemplatesHandler.Of(graph, 1);

        Assert.Equal([(3, "SRC_FUEL_Y"), (5, "SRC_GAS_Z")], result.Select(r => (r.TemplateId, r.TemplateCode)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Документ_без_джерел_порожньо()
    {
        Assert.Empty(GetDocumentSourceTemplatesHandler.Of(Graph(Edge(5, 9, direct: true)), 1));
    }
}
