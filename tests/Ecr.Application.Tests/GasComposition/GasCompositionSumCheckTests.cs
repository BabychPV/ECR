using Ecr.Application.GasComposition;
using Xunit;

namespace Ecr.Application.Tests.GasComposition;

/// <summary>
/// The allowed deviation of the sum of the components comes from the rule of the registry of cases, found by what it does (it adds up the
/// mol % of the composition to 100) and not by its code. Mutations: look for the code <c>SUM_100</c>, take the first rule instead of the
/// strictest, or a tolerance of one's own without a rule - red.
/// </summary>
public sealed class GasCompositionSumCheckTests
{
    private const string Rule = """{"template":"childSum","child":"PARTS","field":"MOL_PCT","target":100,"tolerance":0.5}""";

    [Fact]
    [Trait("Requirement", "D-195")]
    public void The_rule_is_found_by_what_it_adds_up_and_not_by_its_code()
        => Assert.Equal(new GasSumCheckDto("CASES", "ANY_NAME", 0.5m, 90m), Check(("ANY_NAME", Rule)));

    [Fact]
    [Trait("Requirement", "D-195")]
    public void Of_several_rules_the_strictest_counts()
        => Assert.Equal(
            new GasSumCheckDto("CASES", "B", 0.1m, 90m),
            Check(("A", Rule), ("B", Rule.Replace("0.5", "0.1", StringComparison.Ordinal))));

    [Theory]
    [Trait("Requirement", "D-195")]
    [InlineData(null)]
    [InlineData("""{"field":"T_C"}""")]
    [InlineData("""{"template":"childSum","child":"OTHER","field":"MOL_PCT","target":100,"tolerance":0.5}""")]
    [InlineData("""{"template":"childSum","child":"PARTS","field":"MASS","target":100,"tolerance":0.5}""")]
    [InlineData("""{"template":"childSum","child":"PARTS","field":"MOL_PCT","target":1,"tolerance":0.5}""")]
    public void Another_rule_gives_no_tolerance(string? parameters)
        => Assert.Equal(new GasSumCheckDto("CASES", null, null, 90m), Check(("SUM_100", parameters)));

    /// <summary>It is not taken for zero: the rule is named without a tolerance, and nothing is compared.</summary>
    [Theory]
    [Trait("Requirement", "D-195")]
    [InlineData("-1")]
    [InlineData("null")]
    [InlineData("\"abc\"")]
    [InlineData("\"0,5\"")]
    public void A_rule_whose_tolerance_is_not_a_number_is_named_and_compares_nothing(string tolerance)
    {
        var broken = Rule.Replace("0.5", tolerance, StringComparison.Ordinal);

        Assert.Equal(new GasSumCheckDto("CASES", "SUM", null, 90m), Check(("SUM", broken)));
        Assert.Equal(new GasSumCheckDto("CASES", "Z", 0.5m, 90m), Check(("SUM", broken), ("Z", Rule)));
    }

    [Fact]
    [Trait("Requirement", "D-195")]
    public void Without_the_parameter_the_tolerance_is_zero()
        => Assert.Equal(
            new GasSumCheckDto("CASES", "SUM", 0m, 90m), Check(("SUM", Rule.Replace(",\"tolerance\":0.5", string.Empty, StringComparison.Ordinal))));

    /// <summary>The limit of the rule that counts; one that a save would refuse is not used.</summary>
    [Theory]
    [Trait("Requirement", "D-195")]
    [InlineData("95", 95)]
    [InlineData("\"92\"", 92)]
    [InlineData("0", 90)]
    [InlineData("100", 90)]
    [InlineData("\"abc\"", 90)]
    public void The_limit_of_an_incomplete_sum_is_the_one_of_the_rule(string limit, int expected)
        => Assert.Equal(
            new GasSumCheckDto("CASES", "SUM", 0.5m, expected),
            Check(("SUM", Rule.Replace("0.5", $"0.5,\"incompleteBelow\":{limit}", StringComparison.Ordinal))));

    [Theory]
    [Trait("Requirement", "D-195")]
    [InlineData(99.5, 0.5, false)]
    [InlineData(100.5, 0.5, false)]
    [InlineData(99.49, 0.5, true)]
    [InlineData(100.51, 0.5, true)]
    [InlineData(99.49, null, false)]
    [InlineData(0.0, 0.5, true)]
    [InlineData(0.0, null, true)]
    public void A_version_is_a_finding_beyond_the_tolerance_or_without_a_composition(double sum, double? tolerance, bool expected)
        => Assert.Equal(expected, GasCompositionRules.Deviates((decimal)sum, (decimal?)tolerance));

    private static GasSumCheckDto Check(params (string Code, string? ParametersJson)[] rules)
        => GasCompositionRules.SumCheckOf("CASES", "PARTS", rules);
}
