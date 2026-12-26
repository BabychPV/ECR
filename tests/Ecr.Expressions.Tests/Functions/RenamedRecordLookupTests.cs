using Ecr.Domain.Enums;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Expressions.Tests.Functions;

/// <summary>
/// What a formula says that knows a registry record by its name, after somebody renames the record. ⚠ This is the present behaviour written down,
/// not a wish: such a formula reads the name as a text, and nothing links the text to the record.
/// </summary>
public sealed class RenamedRecordLookupTests
{
    private const long Fuel = 501;

    private const string Name = "REGFIELD(@Fuel, 'NAME')";

    /// <summary>The name is the key of a second registry: no number, and the cell says why.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData("Gas A", "PRE_A")]
    [InlineData("Gas A (new)", null)]
    public void A_name_that_is_the_key_of_another_registry_finds_nothing_after_a_rename(string name, string? found)
    {
        var value = Eval($"REGFIELD(REGFIND('STREAMS', {Name}), 'PREFIX')", name);

        Assert.Equal(found is null ? ExpressionErrors.NotAvailable : null, value.IsError ? value.ErrorCode : null);
        Assert.Equal(found, value.IsError ? null : value.Value);
    }

    /// <summary>The name is compared with a text: another branch is taken and a number stands there as if nothing had happened.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData("Gas A", 0)]
    [InlineData("Gas A (new)", 7)]
    public void A_name_that_is_compared_with_a_text_takes_the_other_branch_without_a_word(string name, int expected)
        => Assert.Equal(expected, Eval($"if({Name} = 'Gas A', 0, 7)", name).AsNumber());

    private static ExpressionValue Eval(string formula, string name)
    {
        var context = new TestEvaluationContext();
        context.Arguments["Fuel"] = ExpressionValue.Number(Fuel);
        var snapshot = new InMemoryRegistrySnapshot()
            .AddRegistry("FUELS", ["NAME"])
            .AddRegistry("STREAMS", ["TEXT", "PREFIX"], primaryKey: ["TEXT"])
            .AddEntry("FUELS", Fuel, "F1", new() { ["NAME"] = ExpressionValue.Text(name) })
            .AddEntry("STREAMS", 601, "S1", new() { ["TEXT"] = ExpressionValue.Text("Gas A"), ["PREFIX"] = ExpressionValue.Text("PRE_A") });

        return Expr.Eval(formula, snapshot.Attach(context), ExpressionDialect.Methodology);
    }
}
