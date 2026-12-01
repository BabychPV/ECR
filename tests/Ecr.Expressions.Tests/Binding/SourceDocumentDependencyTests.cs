using Ecr.Expressions.Binding;
using Ecr.Expressions.Parsing;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Expressions.Tests.Binding;

/// <summary>
/// ✎ hse400-direct-ref P2 (DESIGN §3): <c>DOCVALUE('HSE400', …)</c> дає ребро залежності виду 6 (документ шаблону-джерела) —
/// з нього граф залежностей документів знає споживача без довідника.
/// </summary>
/// <remarks>
/// Мутація (локально, build OK): прибрати гілку DOCVALUE у <c>DependencyExtractor.Visit</c> → обидва перші тести червоні.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait("Directive", "hse400-direct-ref")]
public sealed class SourceDocumentDependencyTests
{
    private static readonly RangeExpander Expander = new();

    private static IReadOnlyList<ExtractedDependency> Extract(string expression)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Fuel");
        builder.Table(sheet, "Main");
        var extractor = new DependencyExtractor(new ReferenceResolver(builder.Build()), Expander);
        var diagnostics = new List<ExpressionDiagnostic>();
        return extractor.Extract(Expr.Parse(expression).Expression!.Root, currentTableDefId: 1, currentRowKey: null, diagnostics: diagnostics);
    }

    [Fact]
    public void DOCVALUE_з_літералом_дає_ребро_виду_6_з_кодом_шаблону()
    {
        var edge = Assert.Single(Extract("DOCVALUE('HSE400', 'FG_Internal', 'Density20') * 2"),
            d => d.DependsOnKind == DependencyExtractor.KindSourceDocument);

        Assert.Equal("HSE400", edge.RowKey);
        Assert.Null(edge.TableDefId);
        Assert.Null(edge.ColumnDefId);
    }

    [Fact]
    public void Кілька_DOCVALUE_одного_шаблону_одне_ребро_незалежно_від_регістру()
    {
        var edges = Extract("DOCVALUE('HSE400', 'FG_Internal', 'Density20') + docvalue('hse400', 'FG_External', 'Density20')")
            .Where(d => d.DependsOnKind == DependencyExtractor.KindSourceDocument)
            .ToList();

        Assert.Single(edges);
    }

    [Fact]
    public void Обчислений_шаблон_ребра_не_дає()
    {
        Assert.DoesNotContain(
            Extract("DOCVALUE(CONCAT('HSE', '400'), 'FG_Internal', 'Density20')"),
            d => d.DependsOnKind == DependencyExtractor.KindSourceDocument);
    }
}
