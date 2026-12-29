// tests/Ecr.Expressions.Tests/Functions/SourceDocumentFunctionTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Functions;
using Ecr.Expressions.Parsing;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Expressions.Tests.Functions;

/// <summary>
/// ✎ hse400-direct-ref P1 (AC-1, AC-6, AC-10): <c>DOCVALUE('HSE400', таблиця, рядок)</c> в обох діалектах — рік з періоду,
/// місяць з колонки (інакше з місячного періоду), проєкт — лише підготовлений набір документа прогону.
/// </summary>
/// <remarks>
/// Мутаційні докази (лише цей клас): брати місяць лише з періоду (ігнорувати <c>SourceMonth</c>) — червоніє
/// <see cref="Місяць_береться_з_колонки_формули_а_рік_з_періоду"/>; повертати <c>null</c> замість <c>#N/A</c> на відсутнє
/// значення — червоніє <see cref="Документ_є_а_значення_немає_дає_NA_як_REGFIND"/>.
/// </remarks>
public sealed class SourceDocumentFunctionTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "hse400-direct-ref-AC-1")]
    public void Каталоги_обох_діалектів_знають_DOCVALUE_з_трьома_аргументами()
    {
        var template = new FunctionRegistry().GetSignature("DOCVALUE");
        var methodology = DialectCatalog.Find("DOCVALUE");

        Assert.NotNull(template);
        Assert.NotNull(methodology);
        Assert.Equal((3, 3), (template.MinArgs, template.MaxArgs));
        Assert.Equal((3, 3), (methodology.MinArgs, methodology.MaxArgs));
        Assert.True(DialectCatalog.IsAllowedIn("DOCVALUE", NumericMode.Legacy));
        Assert.True(Expr.Parse("DOCVALUE('HSE400', 'FG_Internal', 'Density20')", ExpressionDialect.Template).IsSuccess);
        Assert.True(Expr.Parse("DOCVALUE('HSE400', 'FG_Internal', 'Density20')", ExpressionDialect.Methodology).IsSuccess);

        // AC-5/AC-6: у формулі немає ні року, ні місяця, ні документа, ні проєкту.
        Assert.False(Expr.Parse("DOCVALUE('HSE400', 2026, 1, 'FG_Internal', 'Density20')", ExpressionDialect.Template).IsSuccess);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "hse400-direct-ref-AC-6")]
    public void Місяць_береться_з_колонки_формули_а_рік_з_періоду()
    {
        var context = Context(year: 2026, month: 1);
        context.SourceMonth = 3;

        Assert.Equal(0.83m, Eval("DOCVALUE('HSE400', 'FG_Internal', 'Density20')", context).AsNumber());

        // Не місячна колонка — місяць місячного періоду.
        context.SourceMonth = null;
        Assert.Equal(0.81m, Eval("DOCVALUE('HSE400', 'fg_internal', 'density20')", context).AsNumber());

        // Той самий вираз у 2027 році читає документ 2027 року (новий рік — без правки формул, AC-5).
        var next = Context(year: 2027, month: 1);
        Assert.Equal(0.91m, Eval("DOCVALUE('HSE400', 'FG_Internal', 'Density20')", next).AsNumber());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "hse400-direct-ref-AC-6")]
    public void Методологія_читає_той_самий_документ_місяцем_періоду()
    {
        var context = Context(year: 2026, month: 3);

        var value = Expr.Eval("DOCVALUE('HSE400', 'FG_Internal', 'Density20') * 2", context, ExpressionDialect.Methodology);

        Assert.Equal(1.66m, value.AsNumber());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "hse400-direct-ref-AC-10")]
    public void Прогін_без_документа_дає_null_з_причиною_немає_проєкту()
    {
        var context = new TestEvaluationContext();

        var (value, miss) = SourceDocumentForms.Explain(
            [ExpressionValue.Text("HSE400"), ExpressionValue.Text("FG_Internal"), ExpressionValue.Text("Density20")], context);

        Assert.True(value.IsNull);
        Assert.Equal(SourceDocumentMiss.NoProject, miss);
        Assert.True(Eval("DOCVALUE('HSE400', 'FG_Internal', 'Density20')", context).IsNull);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "hse400-direct-ref-AC-4")]
    public void Проєкт_без_HSE400_дає_null_з_причиною_і_записує_її()
    {
        var lookup = new PreparedSourceDocuments(7, 2026, new Dictionary<string, SourceDocumentData?> { ["HSE400"] = null });
        var context = new TestEvaluationContext { SourceDocuments = lookup };

        var (value, miss) = SourceDocumentForms.Explain(
            [ExpressionValue.Text("HSE400"), ExpressionValue.Text("FG_Internal"), ExpressionValue.Text("Density20")], context);

        Assert.True(value.IsNull);
        Assert.Equal(SourceDocumentMiss.NoSourceDocument, miss);
        Assert.Equal(["HSE400"], lookup.MissingTemplates);
        Assert.Contains(("HSE400", SourceDocumentMiss.NoSourceDocument), lookup.Misses);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "hse400-direct-ref-AC-6")]
    public void Документ_є_а_значення_немає_дає_NA_як_REGFIND()
    {
        var context = Context(year: 2026, month: 2);

        Assert.Equal(ExpressionErrors.NotAvailable, Eval("DOCVALUE('HSE400', 'FG_Internal', 'Density20')", context).ErrorCode);
        Assert.Equal(ExpressionErrors.NotAvailable, Eval("DOCVALUE('HSE400', 'LPG_HMB', 'Density20')", Context(2026, 1)).ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "hse400-direct-ref-AC-6")]
    public void Річний_період_без_місячної_колонки_не_має_місяця()
    {
        var context = Context(year: 2026, month: 1);
        context.Period = new PeriodContext(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), CalendarMode.Actual, 2026, 1);

        var (value, miss) = SourceDocumentForms.Explain(
            [ExpressionValue.Text("HSE400"), ExpressionValue.Text("FG_Internal"), ExpressionValue.Text("Density20")], context);

        Assert.True(value.IsNull);
        Assert.Equal(SourceDocumentMiss.NoMonth, miss);

        context.SourceMonth = 1;
        Assert.Equal(0.81m, Eval("DOCVALUE('HSE400', 'FG_Internal', 'Density20')", context).AsNumber());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Помилка_аргументу_поширюється_а_null_аргумент_дає_null()
    {
        var context = Context(2026, 1);

        Assert.Equal(ExpressionErrors.DivideByZero, Eval("DOCVALUE('HSE400', 'FG_Internal', IF(1/0 > 0, 'A', 'B'))", context).ErrorCode);
        Assert.True(Eval("DOCVALUE('HSE400', NULL, 'Density20')", context).IsNull);
        Assert.Equal(ExpressionErrors.BadValue, Eval("DOCVALUE('HSE400', 'FG_Internal', 5)", context).ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "hse400-direct-ref-AC-5")]
    public void Перевірка_відхиляє_невідомий_шаблон_таблицю_рядок_і_обчислений_шаблон()
    {
        var sources = new SourceTemplateCatalog(
            [new SourceTemplateShape("HSE400", [new SourceTableShape("FG_Internal", ["Density20", "H2S_V2"])])]);

        Assert.Empty(Check("DOCVALUE('HSE400', 'FG_Internal', 'Density20')", sources));
        Assert.Empty(Check("DOCVALUE('hse400', 'fg_internal', 'h2s_v2')", sources));

        // Таблиця обчислена (потік рядка) — лише рантайм, як ключі REGFIND.
        Assert.Empty(Check("DOCVALUE('HSE400', [Stream], 'Density20')", sources));

        Assert.Equal("expr.sourceTemplateUnknown", Assert.Single(Check("DOCVALUE('LAND', 'FG_Internal', 'Density20')", sources)));
        Assert.Equal("expr.sourceTableUnknown", Assert.Single(Check("DOCVALUE('HSE400', 'FG_Nope', 'Density20')", sources)));
        Assert.Equal("expr.sourceRowUnknown", Assert.Single(Check("DOCVALUE('HSE400', 'FG_Internal', 'Nope')", sources)));
        Assert.Equal("expr.sourceTemplateMustBeLiteral", Assert.Single(Check("DOCVALUE([Stream], 'FG_Internal', 'Density20')", sources)));

        // Без структури джерела — лише літерал шаблону.
        Assert.Empty(Check("DOCVALUE('LAND', 'FG_Internal', 'Density20')", null));
    }

    /// <summary>
    /// integ-source-doc-reader-generic (Q3): a table of a source template that has no month columns cannot be read by DOCVALUE;
    /// the check says so instead of "no such table" (and the calculation no longer reads nothing silently).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "integ-source-doc-reader-generic")]
    public void A_source_table_without_month_columns_is_rejected_with_a_clear_error()
    {
        var sources = new SourceTemplateCatalog(
            [new SourceTemplateShape("SRC_A", [new SourceTableShape("T_MONTHS", ["Ind"])], ["T_PLAIN"])]);

        Assert.Empty(Check("DOCVALUE('SRC_A', 'T_MONTHS', 'Ind')", sources));
        Assert.Equal("expr.sourceTableNoMonthColumns", Assert.Single(Check("DOCVALUE('src_a', 't_plain', 'Ind')", sources)));
        Assert.Equal("expr.sourceTableUnknown", Assert.Single(Check("DOCVALUE('SRC_A', 'T_NOPE', 'Ind')", sources)));
    }

    /// <summary>F332: DOCVALUE takes stored cells, and a month column that a methodology fills has none.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "F332")]
    public void A_source_table_with_months_that_a_methodology_fills_is_rejected()
    {
        var sources = new SourceTemplateCatalog([new SourceTemplateShape("SRC_A", [new SourceTableShape("T_RESULT", ["Ind"], ["M01"])])]);

        Assert.Equal("expr.sourceTableResultColumns", Assert.Single(Check("DOCVALUE('SRC_A', 'T_RESULT', 'Ind')", sources)));
    }

    /// <summary>Проєкт 7: HSE400 за 2026 (січень, березень) і 2027 (січень).</summary>
    private static TestEvaluationContext Context(int year, int month)
    {
        var data = new Dictionary<string, SourceDocumentData?>(StringComparer.OrdinalIgnoreCase)
        {
            ["HSE400"] = year == 2026
                ? new SourceDocumentData([
                    new SourceDocumentValue(1, "FG_Internal", "Density20", 0.81m),
                    new SourceDocumentValue(3, "FG_Internal", "Density20", 0.83m),
                ])
                : new SourceDocumentData([new SourceDocumentValue(1, "FG_Internal", "Density20", 0.91m)]),
        };

        return new TestEvaluationContext
        {
            SourceDocuments = new PreparedSourceDocuments(7, year, data),
            Period = new PeriodContext(
                new DateOnly(year, month, 1), new DateOnly(year, month, DateTime.DaysInMonth(year, month)),
                CalendarMode.Actual, year, (byte)month),
        };
    }

    private static ExpressionValue Eval(string expression, IEvaluationContext context)
        => Expr.Eval(expression, context, ExpressionDialect.Template);

    private static List<string?> Check(string expression, ISourceTemplateShapes? sources)
    {
        var parsed = Expr.Parse(expression, ExpressionDialect.Template);
        Assert.True(parsed.IsSuccess, expression);
        var diagnostics = new List<ExpressionDiagnostic>();
        new TypeChecker().Check(parsed.Expression!.Root, new Types(sources), diagnostics);
        return [.. diagnostics.Select(d => d.MessageKey)];
    }

    private sealed class Types(ISourceTemplateShapes? sources) : ITypeContext
    {
        public ISourceTemplateShapes? SourceTemplates => sources;

        public ExpressionValueType GetReferenceType(CellReferenceNode reference) => ExpressionValueType.Text;

        public ExpressionValueType GetColumnType(int tableDefId, int columnDefId) => ExpressionValueType.Null;

        public ExpressionValueType GetArgumentType(string name) => ExpressionValueType.Null;
    }
}
