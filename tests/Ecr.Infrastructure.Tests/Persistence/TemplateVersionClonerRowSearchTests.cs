using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A copy of a version reads the rows and columns of a table a few times, not once for each formula, and each formula keeps its row and column.
/// </summary>
public sealed class TemplateVersionClonerRowSearchTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void The_rows_and_columns_are_not_searched_for_each_formula()
    {
        const int size = 100;
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var table = builder.Table(builder.Sheet("S"), "T");
        var columns = Enumerable.Range(1, size).Select(c => builder.Column(table, $"C{c}")).ToList();
        for (var r = 1; r <= size; r++)
        {
            builder.Formula(table, "1 + 1", FormulaScope.Cell, columns[r - 1], builder.Row(table, $"R{r}", r));
        }

        var source = builder.Version();
        var rowsRead = CountedList.Into<RowDef>(table, "_rows");
        var columnsRead = CountedList.Into<ColumnDef>(table, "_columns");

        var (_, links) = TemplateVersionCloner.Prepare(source, "2.0.0.0", 7, new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc));

        // The saved copy: new keys, in another order than the old ones.
        for (var i = 0; i < size; i++)
        {
            typeof(RowDef).BaseType!.GetProperty(nameof(RowDef.Id))!.SetValue(table.Rows[i], 9000 - i);
            typeof(ColumnDef).BaseType!.GetProperty(nameof(ColumnDef.Id))!.SetValue(table.Columns[i], 8000 - i);
        }

        var formulas = TemplateVersionCloner.Relink(links);

        Assert.Equal(Enumerable.Range(0, size).Select(i => ((int?)(9000 - i), (int?)(8000 - i))), formulas.Select(f => (f.RowDefId, f.ColumnDefId)));
        Assert.True(rowsRead.Reads <= 12 * size, $"{rowsRead.Reads} rows read for {size} rows and {size} formulas.");
        Assert.True(columnsRead.Reads <= 12 * size, $"{columnsRead.Reads} columns read for {size} columns and {size} formulas.");
    }
}
