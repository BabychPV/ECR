using System.Reflection;
using Ecr.Domain.Enums;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Expressions.Tests.Functions;

/// <summary>F159: <c>#N/A</c> of a registry search says which registry was searched and for what. Synthetic data only.</summary>
public sealed class RegistryMissTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData("REGFIND('STREAMS', 'Gas B')", "STREAMS", "Gas B")]
    [InlineData("REGFIELD(REGFIND('STREAMS', 'Gas B'), 'PREFIX')", "STREAMS", "Gas B")]
    [InlineData("1 + REGFIELD(REGFIND('RATES', 2026, 'Gas B'), 'RATE') * 2", "RATES", "2026, Gas B")]
    [InlineData("REGFIELD(REGFIND('STREAMS', REGFIELD(REGFIND('STREAMS', 'Gas C'), 'PREFIX')), 'PREFIX')", "STREAMS", "Gas C")]
    public void A_search_that_finds_nothing_is_named_by_the_error_of_the_formula(string formula, string registry, string value)
    {
        var result = Eval(formula);

        Assert.Equal(ExpressionErrors.NotAvailable, result.ErrorCode);
        Assert.Equal((registry, value), MissOf(result));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData("1 / 0")]
    [InlineData("IFERROR(REGFIND('STREAMS', 'Gas B'), 1) / 0", ExpressionDialect.Template)]
    [InlineData("REGFIND('NOWHERE', 'Gas B')")]
    [InlineData("REGFIND('STREAMS', 'Gas A')")]
    public void Another_error_and_a_found_record_name_no_search(string formula, ExpressionDialect dialect = ExpressionDialect.Methodology)
        => Assert.Null(MissOf(Eval(formula, dialect)));

    /// <summary>The key comes from a registry, so the error stays the plain one; also through a condition and for each row of an aggregate.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData("REGFIND('STREAMS', REGFIELD(REGFIND('STREAMS', 'Gas A'), 'PREFIX'))", ExpressionDialect.Methodology)]
    [InlineData("regfind('STREAMS', regfield(regfind('STREAMS', 'Gas A'), 'PREFIX'))", ExpressionDialect.Template)]
    [InlineData("REGFIND('RATES', 2026, IFERROR(REGFIELD(REGFIND('STREAMS', 'Gas A'), 'PREFIX'), 'none'))", ExpressionDialect.Template)]
    [InlineData("REGCOUNT('STREAMS', REGFIND('STREAMS', ROW.PREFIX) = 1)", ExpressionDialect.Methodology)]
    public void A_search_inside_a_search_keeps_the_short_text(string formula, ExpressionDialect dialect)
    {
        var result = Eval(formula, dialect);

        Assert.Equal(ExpressionErrors.NotAvailable, result.ErrorCode);
        Assert.Null(MissOf(result));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void A_long_value_is_cut_to_a_hundred_characters()
    {
        var miss = MissOf(Eval($"REGFIND('STREAMS', '{new string('x', 500)}')"));

        Assert.Equal(("STREAMS", new string('x', 99) + "\u2026"), miss);
    }

    // By name, so that the case is red and not a compile error on a base without the property.
    private static (string Registry, string Value)? MissOf(ExpressionValue result)
    {
        var miss = typeof(ExpressionValue).GetProperty("Miss", BindingFlags.Public | BindingFlags.Instance)?.GetValue(result);
        return miss is null
            ? null
            : ((string)miss.GetType().GetProperty("RegistryCode")!.GetValue(miss)!, (string)miss.GetType().GetMethod("KeyText")!.Invoke(miss, null)!);
    }

    private static ExpressionValue Eval(string formula, ExpressionDialect dialect = ExpressionDialect.Methodology)
    {
        var snapshot = new InMemoryRegistrySnapshot()
            .AddRegistry("STREAMS", ["TEXT", "PREFIX"], primaryKey: ["TEXT"])
            .AddRegistry("RATES", ["YEAR", "STREAM", "RATE"], primaryKey: ["YEAR", "STREAM"])
            .AddEntry("STREAMS", 601, "S1", new() { ["TEXT"] = ExpressionValue.Text("Gas A"), ["PREFIX"] = ExpressionValue.Text("PRE_A") });

        return Expr.Eval(formula, snapshot.Attach(new TestEvaluationContext()), dialect);
    }
}
