// tests/Ecr.Application.Tests/DocumentDependencies/GetDependencyGraphDtoCeilingTests.cs
using Ecr.Application.DocumentDependencies;
using Ecr.Expressions.Binding;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.DocumentDependencies;

/// <summary>
/// F13 (B179 L4): стелі відповіді <c>GET /dependency-graph</c> (правило 6) — ребер не більше <c>MaxEdges</c>, доказів на
/// ребро не більше <c>MaxEvidencePerEdge</c>; <c>truncated</c> і <c>evidenceTotal</c> чесні на межі.
/// </summary>
/// <remarks>
/// Мутації в <c>GetDependencyGraphHandler.ToDto</c>: <c>&gt; MaxEdges</c> → <c>&gt;=</c> - червоний тест на межі 5000;
/// <c>Take(MaxEdges)</c> прибрати - червоний; <c>Take(MaxEvidencePerEdge)</c> прибрати - червоний; <c>e.Evidence.Count</c> →
/// кількість показаних - червоний.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Directive", "B179")]
public sealed class GetDependencyGraphDtoCeilingTests
{
    /// <summary>Одне джерело читають <paramref name="consumers"/> шаблонів: рівно стільки ребер <c>documentReference</c>.</summary>
    private static DependencyGraphSnapshot Graph(int consumers, int readsPerConsumer = 1)
    {
        var codes = Enumerable.Range(1, consumers + 1).ToDictionary(i => i, i => "T" + i);
        var reads = new List<TemplateDocumentRead>();
        var id = 1;
        for (var consumer = 2; consumer <= consumers + 1; consumer++)
        {
            for (var r = 0; r < readsPerConsumer; r++)
            {
                reads.Add(new TemplateDocumentRead(consumer, consumer * 10, 1, PeriodScope.Month, id++, "ast", "t"));
            }
        }

        return DependencyGraphAssembler.Assemble(new DependencyGraphInputs(
            "r", codes, new Dictionary<int, string>(), new Dictionary<int, string>(), [], [], [], [], [])
        {
            TemplateDocumentReads = reads,
        });
    }

    [Fact]
    public void Рівно_стеля_ребер_не_урізано_а_на_одне_більше_урізано()
    {
        var exact = GetDependencyGraphHandler.ToDto(Graph(GetDependencyGraphHandler.MaxEdges));
        Assert.Equal(GetDependencyGraphHandler.MaxEdges, exact.Edges.Count);
        Assert.False(exact.Truncated);

        var over = GetDependencyGraphHandler.ToDto(Graph(GetDependencyGraphHandler.MaxEdges + 1));
        Assert.Equal(GetDependencyGraphHandler.MaxEdges, over.Edges.Count);
        Assert.True(over.Truncated);
    }

    [Fact]
    public void Докази_на_ребро_урізано_до_стелі_а_evidenceTotal_каже_скільки_всього()
    {
        var total = GetDependencyGraphHandler.MaxEvidencePerEdge + 5;
        var dto = GetDependencyGraphHandler.ToDto(Graph(consumers: 1, readsPerConsumer: total));

        var edge = Assert.Single(dto.Edges);
        Assert.Equal(GetDependencyGraphHandler.MaxEvidencePerEdge, edge.Evidence.Count);
        Assert.Equal(total, edge.EvidenceTotal);
    }
}
