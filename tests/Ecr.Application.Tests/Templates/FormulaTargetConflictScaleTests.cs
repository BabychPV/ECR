using System.Reflection;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Parsing;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// The check for two formulas of one cell compares only formulas that can meet, and says the same as a comparison of each formula with each.
/// </summary>
/// <remarks>Mutations: compare all pairs - the first test is red; leave out one kind of meeting (a formula of a column with one of a cell,
/// a formula of a row with one of a column) - the second is red.</remarks>
public sealed class FormulaTargetConflictScaleTests
{
    private readonly RealFormulaEngine _engine = new();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Formulas_of_different_cells_are_not_compared_with_each_other()
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var table = builder.Table(builder.Sheet("S"), "T");
        var input = builder.Column(table, "A");
        var columns = Enumerable.Range(1, 10).Select(c => builder.Column(table, $"F{c}")).ToList();
        for (var r = 1; r <= 200; r++)
        {
            var row = builder.Row(table, $"R{r}", r);
            columns.ForEach(c => builder.Formula(table, "[A] + 1", FormulaScope.Cell, c, row));
        }

        // Its column is written by no other formula.
        builder.Formula(table, "1 + 1", FormulaScope.Column, input);
        var rows = CountedList.Into<RowDef>(table, "_rows");

        var pairs = 0L;
        Assert.Empty(FormulaTargetConflicts.Check(builder.Version(), _engine, () => pairs++));

        Assert.Equal(0, pairs);
        Assert.True(rows.Reads <= 2 * table.Rows.Count, $"{rows.Reads} rows read for {table.Rows.Count} rows and {table.Formulas.Count} formulas.");
    }

    /// <summary>
    /// 200 tables made at random (fixed seed) with formulas of columns, rows and cells: the messages are those of the same check run on each
    /// two formulas alone, in the same order.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void The_messages_are_those_of_each_two_formulas_alone()
    {
        var random = new Random(20261225);
        var kinds = new HashSet<string>();
        for (var round = 0; round < 200; round++)
        {
            var builder = new TemplateBuilder { TemplateVersionId = 1 };
            var table = builder.Table(builder.Sheet("S"), "T");
            ColumnDef[] columns =
            [
                builder.Column(table, "N1"), builder.Column(table, "N2"), builder.Column(table, "S1", CellDataType.String),
            ];
            RowDef[] rows = [builder.Row(table, "R1"), builder.Row(table, "R2"), builder.Row(table, "R3")];
            for (var f = 0; f < 7; f++)
            {
                var expression = random.Next(2) == 0 ? "1 + 1" : "'x'";
                var (column, row) = (columns[random.Next(3)], rows[random.Next(3)]);
                _ = random.Next(4) switch
                {
                    0 => builder.Formula(table, expression, FormulaScope.Column, column),
                    1 => builder.Formula(table, expression, FormulaScope.Row, row: row),
                    2 => builder.Formula(table, expression, FormulaScope.Row, column, row),
                    _ => builder.Formula(table, expression, FormulaScope.Cell, column, row),
                };
            }

            var version = builder.Version();
            var said = FormulaTargetConflicts.Check(version, _engine).Select(Text).ToList();

            var expected = new List<string>();
            var place = typeof(TableDef).GetField("_formulas", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var all = (List<FormulaDef>)place.GetValue(table)!;
            for (var i = 0; i < all.Count; i++)
            {
                for (var j = i + 1; j < all.Count; j++)
                {
                    place.SetValue(table, new List<FormulaDef> { all[i], all[j] });
                    var pair = FormulaTargetConflicts.Check(version, _engine).Select(Text).ToList();
                    expected.AddRange(pair);
                    if (pair.Count > 0)
                    {
                        kinds.Add(string.Join("+", new[] { Kind(all[i]), Kind(all[j]) }.Order(StringComparer.Ordinal)));
                    }
                }
            }

            Assert.Equal(expected, said);
        }

        // Each kind of meeting was there: column (C), row (R) and cell (X) formulas.
        Assert.Equal(["C+C", "C+R", "C+X", "R+R", "R+X", "X+X"], kinds.Order(StringComparer.Ordinal));

        static string Text(ExpressionDiagnostic d) => $"{d.Message} {string.Join("|", d.MessageParams!.Values)}";
        static string Kind(FormulaDef f) => f.RowDefId is null ? "C" : f.ColumnDefId is null ? "R" : "X";
    }
}
