// tests/Ecr.Application.Tests/Calculations/MethodologySourceChecksTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Errors;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Scripting;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// ✎ hse400-direct-ref P2 (AC-14): <c>DOCVALUE</c> у формулах і скрипті методології при публікації — невідомий шаблон-джерело,
/// таблиця чи рядок і обчислений шаблон відмовляють (422), як у формулах шаблону (P1).
/// </summary>
/// <remarks>
/// Мутація (локально, build OK): <c>MethodologySourceChecks.Find</c> повертає порожньо → червоні всі, крім першого.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Directive", "hse400-direct-ref")]
public sealed class MethodologySourceChecksTests
{
    private static readonly SourceTemplateCatalog Sources = new(
        [new SourceTemplateShape("HSE400", [new SourceTableShape("FG_Internal", ["Density20", "TotalSulphurContent"])])]);

    private static (string, AstNode) Formula(string code, string expression) => (code, Expr.Parse(expression).Expression!.Root);

    private static IEnumerable<(string, AstNode)> Script(string text)
    {
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        Assert.NotNull(compiled.Script);
        return compiled.Script.SourceCalls.Select(call => ("script", call));
    }

    [Fact]
    public void Відомі_шаблон_таблиця_й_рядок_проходять()
    {
        var found = MethodologySourceChecks.Find(
            [Formula("F1", "DOCVALUE('HSE400', 'FG_Internal', 'Density20') * 2"), Formula("F2", "1 + 2")], Sources);

        Assert.Empty(found);
        MethodologySourceChecks.Require(found);
    }

    [Theory]
    [InlineData("DOCVALUE('HSE401', 'FG_Internal', 'Density20')", "expr.sourceTemplateUnknown")]
    [InlineData("DOCVALUE('HSE400', 'FG_Nope', 'Density20')", "expr.sourceTableUnknown")]
    [InlineData("DOCVALUE('HSE400', 'FG_Internal', 'Nope')", "expr.sourceRowUnknown")]
    public void Формула_з_невідомим_посиланням_відмовляє_публікацію(string expression, string key)
    {
        var found = MethodologySourceChecks.Find([Formula("F1", expression)], Sources);

        var (where, diagnostic) = Assert.Single(found);
        Assert.Equal("F1", where);
        Assert.Equal(key, diagnostic.MessageKey);
        var refused = Assert.ThrowsAny<EcrException>(() => MethodologySourceChecks.Require(found));
        Assert.Equal(key, refused.Details!["messageKey"]);
    }

    [Fact]
    public void Скрипт_з_невідомим_рядком_і_обчисленим_шаблоном_відмовляє()
    {
        var found = MethodologySourceChecks.Find(
            Script("""
                   rows from T3_00;
                   output A : one = DOCVALUE("HSE400", "FG_Internal", "Nope");
                   output B : one = DOCVALUE(row.SourceCode, "FG_Internal", "Density20");
                   """),
            Sources);

        Assert.Equal(["expr.sourceRowUnknown", "expr.sourceTemplateMustBeLiteral"], found.Select(f => f.Diagnostic.MessageKey));
    }

    [Fact]
    public void Скрипт_з_відомим_посиланням_проходить()
        => Assert.Empty(MethodologySourceChecks.Find(
            Script("""
                   rows from T3_00;
                   output Density : one = DOCVALUE("HSE400", "FG_Internal", "Density20");
                   """),
            Sources));
}
