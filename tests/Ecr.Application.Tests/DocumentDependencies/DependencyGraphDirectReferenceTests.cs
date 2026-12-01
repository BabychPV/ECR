// tests/Ecr.Application.Tests/DocumentDependencies/DependencyGraphDirectReferenceTests.cs
using Ecr.Application.DocumentDependencies;
using Ecr.Domain.Entities.Configuration;
using Ecr.Expressions.Binding;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.DocumentDependencies;

/// <summary>
/// ✎ hse400-direct-ref P2 (DESIGN §3, AC-3/AC-7): пряме посилання <c>DOCVALUE</c> — ребро графа «шаблон-джерело → споживач»
/// без довідника; зв'язка B80 (до P4) і пряме посилання — ребра поряд.
/// </summary>
/// <remarks>
/// Мутації (локально, build OK): прибрати цикл прямих джерел у <c>DependencyGraphAssembler.Collapse</c> →
/// <see cref="Пряме_посилання_формулою_і_методологією_дає_ребро_без_зв_язки"/> і
/// <see cref="Зв_язка_і_пряме_посилання_одного_джерела_два_ребра_зі_спільною_власністю_версій"/> червоні; власність версій перетином
/// (як до P2) → <see cref="Зв_язка_і_пряме_посилання_одного_джерела_два_ребра_зі_спільною_власністю_версій"/> червоний (v25 втрачає
/// звуження до власника місяця).
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Directive", "hse400-direct-ref")]
public sealed class DependencyGraphDirectReferenceTests
{
    private static readonly IReadOnlyDictionary<int, string> Templates =
        new Dictionary<int, string> { [10] = "HSE400", [20] = "LAND_UI", [30] = "OTHER" };

    [Fact]
    public void Пряме_посилання_формулою_і_методологією_дає_ребро_без_зв_язки()
    {
        // Land (20) читає HSE400 (10) формулою місячної колонки 3 (власник місяця) і методологією C05 (7, пише в Other 30).
        var graph = DependencyGraphAssembler.Assemble(new DependencyGraphInputs(
            "r", Templates, new Dictionary<int, string>(), new Dictionary<int, string> { [7] = "C05" },
            [], [], [], [new MethodologyTemplateWrite(7, 30, 900, "t")], [], [])
        {
            TemplateDocumentReads = [new TemplateDocumentRead(20, 250, 10, PeriodScope.FixedMonth(3), 5000, "formulaDependency", "T/M3", MonthOwned: true)],
            MethodologyDocumentReads = [new MethodologyDocumentRead(7, 70, 10, string.Empty, PeriodScope.Month)],
        });

        var land = Assert.Single(graph.ConsumersOf(10), d => d.ConsumerTemplateId == 20);
        Assert.True(land.Direct);
        Assert.Null(land.BindingId);
        Assert.Null(land.RegistryDefId);
        Assert.True(land.ProjectScoped);
        Assert.True(land.ViaTemplateFormula);
        Assert.True(land.MonthOwned);
        Assert.Equal([250], land.OwnedVersions);
        Assert.Equal(PeriodScope.FixedMonth(3), land.Scope);

        var other = Assert.Single(graph.ConsumersOf(10), d => d.ConsumerTemplateId == 30);
        Assert.True(other.Direct && other.ViaMethodology && !other.ViaTemplateFormula);
        Assert.Equal(PeriodScope.Month, other.MethodologyScope);

        Assert.Contains(graph.Edges, e => e.Kind == DependencyEdgeKind.DocumentReference
                                          && e.From == new DependencyNodeRef(DependencyNodeKind.Template, 10)
                                          && e.To == new DependencyNodeRef(DependencyNodeKind.Template, 20));
        Assert.Contains(graph.Edges, e => e.Kind == DependencyEdgeKind.DocumentReference
                                          && e.To == new DependencyNodeRef(DependencyNodeKind.Methodology, 7));
        Assert.Equal("10|20,30", string.Join('|', graph.Levels.Select(l => string.Join(',', l))));
    }

    [Fact]
    public void Зв_язка_і_пряме_посилання_одного_джерела_два_ребра_зі_спільною_власністю_версій()
    {
        // AC-7: Land v24 (240) читає склад через довідник зв'язки (REGFIND, власник місяця), v25 (250) — DOCVALUE напряму.
        var graph = DependencyGraphAssembler.Assemble(new DependencyGraphInputs(
            "r", Templates, new Dictionary<int, string> { [100] = "LAND_HSE400_COMPOSITION" }, new Dictionary<int, string>(),
            [new SourceBindingRow(1, 10, 100, DocumentSourceState.Any)],
            [new TemplateRegistryRead(20, 240, 100, PeriodScope.FixedMonth(3), 4000, "formulaDependency", "t", MonthOwned: true)],
            [], [], [], [])
        {
            TemplateDocumentReads = [new TemplateDocumentRead(20, 250, 10, PeriodScope.FixedMonth(3), 5000, "formulaDependency", "t", MonthOwned: true)],
        });

        var bound = Assert.Single(graph.ConsumersOf(10), d => d.BindingId == 1);
        Assert.Equal(100, bound.RegistryDefId);
        Assert.False(bound.Direct || bound.ProjectScoped);
        var direct = Assert.Single(graph.ConsumersOf(10), d => d.BindingId is null);
        Assert.True(direct.Direct && direct.ProjectScoped);
        Assert.Equal(-10, direct.EdgeKey);

        // Версія читає одним способом — другого ребра вона не псує: обидві звужуються до власника місяця.
        Assert.All(graph.ConsumersOf(10), d => Assert.Equal([240, 250], d.OwnedVersions));
        Assert.All(graph.ConsumersOf(10), d => Assert.True(d.MonthOwned));
    }

    [Fact]
    public void Версія_з_невласним_читанням_будь_якого_джерела_не_звужується()
    {
        var graph = DependencyGraphAssembler.Assemble(new DependencyGraphInputs(
            "r", Templates, new Dictionary<int, string> { [100] = "COMP" }, new Dictionary<int, string>(),
            [new SourceBindingRow(1, 10, 100, DocumentSourceState.Any)],
            [new TemplateRegistryRead(20, 250, 100, PeriodScope.FixedMonth(3), 4000, "formulaDependency", "t", MonthOwned: true)],
            [], [], [], [])
        {
            TemplateDocumentReads = [new TemplateDocumentRead(20, 250, 10, PeriodScope.Month, 5000, "ast", "t")],
        });

        Assert.All(graph.ConsumersOf(10), d => Assert.Empty(d.OwnedVersions!));
        Assert.Contains(graph.ConsumersOf(10), d => !d.MonthOwned);
    }

    [Fact]
    public void Новий_DOCVALUE_що_замикає_цикл_відмовляє_а_без_нього_ні()
    {
        // Land (20) читає HSE400 (10) напряму; нова версія HSE400 читала б Land — цикл 10 → 20 → 10.
        var graph = DependencyGraphAssembler.Assemble(new DependencyGraphInputs(
            "r", Templates, new Dictionary<int, string>(), new Dictionary<int, string>(), [], [], [], [], [], [])
        {
            TemplateDocumentReads = [new TemplateDocumentRead(20, 250, 10, PeriodScope.Month, 5000, "ast", "t")],
        });

        Assert.NotNull(DependencyCycleCheck.ForTemplatePublish(graph, 10, [], [20]));
        Assert.Null(DependencyCycleCheck.ForTemplatePublish(graph, 10, [], [30]));

        // Петля: шаблон читає власний документ.
        Assert.NotNull(DependencyCycleCheck.ForTemplatePublish(graph, 30, [], [30]));
    }

    [Fact]
    public void Дто_графа_несе_вид_documentReference_і_ознаку_Direct()
    {
        var graph = DependencyGraphAssembler.Assemble(new DependencyGraphInputs(
            "r", Templates, new Dictionary<int, string>(), new Dictionary<int, string>(), [], [], [], [], [], [])
        {
            TemplateDocumentReads = [new TemplateDocumentRead(20, 250, 10, PeriodScope.Month, 5000, "ast", "t")],
        });

        var dto = GetDependencyGraphHandler.ToDto(graph);
        Assert.Contains(dto.Edges, e => e.Kind == "documentReference" && e.FromKind == "template" && e.FromId == 10);
        var link = Assert.Single(dto.TemplateDependencies);
        Assert.True(link.Direct);
        Assert.Null(link.BindingId);
    }
}
