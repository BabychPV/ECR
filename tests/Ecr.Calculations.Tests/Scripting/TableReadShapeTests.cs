// tests/Ecr.Calculations.Tests/Scripting/TableReadShapeTests.cs
using Ecr.Expressions.Ast;
using Ecr.Scripting;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>What an aggregate reads of its table, by the text of the script.</summary>
public sealed class TableReadShapeTests
{
    /// <summary>A long sum names every column once, in the order of the text, and the condition apart from the value.</summary>
    /// <remarks>Mutation: a walk that calls itself for each part - the stack ends before the sum does.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void A_long_expression_is_walked_in_the_order_of_its_text()
    {
        const int Parts = 100_000;
        AstNode sum = Column("C0");
        for (var i = 1; i < Parts; i++)
        {
            sum = new BinaryNode(BinaryOperator.Add, sum, Column($"C{i}"));
        }

        var shape = TableReadShape.Of(new CompiledScript(), new AggregateInfo(AggregateKind.Sum, "T1", sum, Column("KIND")));

        Assert.Equal(Enumerable.Range(0, Parts).Select(i => $"C{i}"), shape.Values.Select(v => v.Column));
        Assert.Equal("KIND", Assert.Single(shape.Conditions).Column);
    }

    private static FunctionNode Column(string code)
        => new FunctionNode("$cell", [Text("T1"), Text(code)]);

    private static LiteralNode Text(string value) => new(value, ExpressionValueType.Text);
}
