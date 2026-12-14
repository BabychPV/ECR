using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Expressions.Tests.Binding;

/// <summary>
/// ✎ no-hardcode PR3 (DESIGN §3): таблиця джерела <c>DOCVALUE</c> — з AST. Тексти — синтетичні, тієї самої форми, що в
/// методологіях Land (міст складу: <c>REGFIELD(REGFIND('R', …), 'F')</c>; умова «Fuel gas») і FLERT (літерал потоку).
/// </summary>
/// <remarks>
/// Мутації (локально, build OK): гілка довідника в <c>TableOf</c> → «усі таблиці» — червоний тест моста; без дописаних ребер
/// в <c>Attach</c> — червоний тест двох таблиць; SortOrder нових ребер від 0 — червоний тест позицій.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait("Directive", "no-hardcode-templates")]
public sealed class SourceTableReadsTests
{
    private const string Template = "SRCT";

    private static IReadOnlyList<SourceTableRead> Reads(string expression, ExpressionDialect dialect = ExpressionDialect.Template)
        => SourceTableReads.Of(Expr.Parse(expression, dialect).Expression!.Root);

    [Fact]
    public void Літерал_таблиці_як_у_FLERT()
    {
        var read = Assert.Single(Reads($"DOCVALUE('{Template}', 'FG_A', 'CO2_mass') * 2"));

        Assert.Equal((Template, FormulaDependency.SourceTableLiteral, "FG_A"), (read.TemplateCode, read.Kind, read.TableCode));
    }

    [Fact]
    public void Міст_Land_через_довідник_дає_R_і_F()
    {
        var read = Assert.Single(Reads(
            $"DOCVALUE('{Template}', REGFIELD(REGFIND('STREAM_R', 'Fuel gas'), 'PREFIX'), 'Density20')", ExpressionDialect.Methodology));

        Assert.Equal(
            (FormulaDependency.SourceTableRegistry, (string?)null, "STREAM_R", "PREFIX"),
            (read.Kind, read.TableCode, read.RegistryCode, read.RegistryField));
    }

    [Fact]
    public void Умова_з_невідомою_гілкою_усі_таблиці_а_з_літералами_обидві()
    {
        Assert.Equal(
            FormulaDependency.SourceTableAny,
            Assert.Single(Reads($"DOCVALUE('{Template}', 1 > 0 ? 'FG_I' : CONCAT('FG_', 'X'), 'Methane')")).Kind);

        Assert.Equal(
            "FG_A,FG_B",
            string.Join(',', Reads($"DOCVALUE('{Template}', 1 > 0 ? 'FG_A' : 'FG_B', 'Methane')").Select(r => r.TableCode).Order()));
    }

    [Fact]
    public void Повтори_без_регістру_одне_читання_обчислений_шаблон_жодного()
    {
        Assert.Single(Reads($"DOCVALUE('{Template}', 'FG_A', 'X') + docvalue('srct', 'fg_a', 'Y')"));
        Assert.Empty(Reads("DOCVALUE(CONCAT('SR', 'CT'), 'FG_A', 'X')"));
    }

    [Fact]
    public void Ребро_шаблону_отримує_перше_читання_решта_нові_ребра_після_найбільшої_позиції()
    {
        var reads = Reads($"[Main].[R1].[C1] + DOCVALUE('{Template}', 'FG_A', 'X') + DOCVALUE('{Template}', 'FG_B', 'X')");
        var edges = new List<FormulaDependency>
        {
            FormulaDependency.ForFormula(7, 0, 1, "R1", 1, null, null, 0),
            FormulaDependency.ForFormula(7, FormulaDependency.SourceDocumentKind, null, Template, null, null, null, 1),
            FormulaDependency.ForFormula(7, 0, 1, "R2", 1, null, null, 2),
        };

        var added = SourceTableReads.Attach(edges, reads, (template, order) => FormulaDependency.ForFormula(
            7, FormulaDependency.SourceDocumentKind, null, template, null, null, null, order));

        Assert.Equal([0, 1, 2, 3], edges.Select(e => e.SortOrder).ToArray());
        Assert.Equal("FG_A", edges[1].SourceTableCode);
        Assert.Equal("FG_B", Assert.Single(added).SourceTableCode);
        Assert.All(edges.Where(e => e.DependsOnKind == FormulaDependency.SourceDocumentKind),
            e => Assert.Equal(FormulaDependency.SourceTableLiteral, e.SourceTableKind));
    }
}
