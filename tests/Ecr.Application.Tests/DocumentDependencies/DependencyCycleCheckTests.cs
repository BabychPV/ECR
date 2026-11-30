// tests/Ecr.Application.Tests/DocumentDependencies/DependencyCycleCheckTests.cs
using Ecr.Application.DocumentDependencies;
using Ecr.Domain.Entities.Configuration;
using Ecr.Expressions.Binding;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.DocumentDependencies;

/// <summary>
/// B179 L3: «що, якби» публікації версії шаблону над графом — відмова лише на НОВИЙ цикл через сам шаблон, без бази.
/// </summary>
/// <remarks>
/// Мутації (локально, P4): ребра нової версії не додаються → <see cref="Нова_версія_що_читає_власний_документ_замикає_петлю"/>
/// і <see cref="Цикл_через_інший_шаблон_і_методологію_дає_повний_шлях"/> червоні; будь-який наявний цикл блокує →
/// <see cref="Чужий_наявний_цикл_не_блокує"/> червоний.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Directive", "B179")]
public sealed class DependencyCycleCheckTests
{
    // 20 LAND читає документ 10 HSE400; методологія 7 читає документ LAND і пише в 50; 30 — чужа петля (читає власний документ).
    private static DependencyGraphSnapshot Graph(params TemplateDocumentRead[] reads)
        => DependencyGraphAssembler.Assemble(new DependencyGraphInputs(
            "r",
            new Dictionary<int, string> { [10] = "HSE400", [20] = "LAND_UI", [30] = "X", [40] = "Y", [50] = "REPORT" },
            new Dictionary<int, string>(),
            new Dictionary<int, string> { [7] = "C05" },
            [],
            [],
            [new MethodologyTemplateWrite(7, 50, 900, "t")],
            [],
            [])
        {
            TemplateDocumentReads =
            [
                new TemplateDocumentRead(20, 2000, 10, PeriodScope.Month, 1, "formulaDependency", "t"),
                new TemplateDocumentRead(30, 3000, 30, PeriodScope.All, 2, "formulaDependency", "t"),
                .. reads,
            ],
            MethodologyDocumentReads = [new MethodologyDocumentRead(7, 70, 20, "M", PeriodScope.Month)],
        });

    private static string Path(DependencyGraphSnapshot graph, IReadOnlyList<DependencyNodeRef>? cycle)
        => cycle is null ? "—" : DependencyCycleCheck.Describe(graph, cycle);

    [Fact]
    public void Нова_версія_що_читає_власний_документ_замикає_петлю()
    {
        var graph = Graph();

        Assert.Equal("HSE400 → HSE400", Path(graph, DependencyCycleCheck.ForTemplatePublish(graph, 10, [10])));
    }

    [Fact]
    public void Цикл_через_інший_шаблон_і_методологію_дає_повний_шлях()
    {
        // HSE400 → LAND_UI → (методологія) C05 → REPORT → HSE400.
        var graph = Graph();

        Assert.Equal(
            "HSE400 → LAND_UI → C05 → REPORT → HSE400",
            Path(graph, DependencyCycleCheck.ForTemplatePublish(graph, 10, [50])));
    }

    [Fact]
    public void Версія_без_циклу_і_шаблон_що_вже_лежав_на_циклі_проходять()
    {
        var graph = Graph();
        Assert.Null(DependencyCycleCheck.ForTemplatePublish(graph, 10, [40]));

        // Цикл HSE400 → LAND_UI → C05 → REPORT → HSE400 уже є: нова версія LAND_UI його не створює
        // (виправлення чи косметична публікація такого шаблону не блокуються; цикл — зауваження графа).
        var withCycle = Graph(new TemplateDocumentRead(10, 1000, 50, PeriodScope.All, 3, "formulaDependency", "t"));
        Assert.Contains(withCycle.Cycles, c => c.Contains(20));
        Assert.Null(DependencyCycleCheck.ForTemplatePublish(withCycle, 20, [10]));
    }

    [Fact]
    public void Чужий_наявний_цикл_не_блокує()
    {
        var graph = Graph();
        Assert.NotEmpty(graph.Cycles); // X → X

        Assert.Null(DependencyCycleCheck.ForTemplatePublish(graph, 40, [10, 20]));
    }
}
