// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.ApprovedFormulaQuarters.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// C06: a project of quarters and a table whose rows are the months. Every quarter keeps its own copy of the table, so what is approved is the page of the
/// quarter with all its rows; the number of a quarter is not the number of a month.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>Quarter 2 is approved, and a person changes a row on the page of a quarter.</summary>
    /// <param name="layout">Layout of the template version.</param>
    /// <param name="rowMonth">The month of the row with the formula and of the row that is changed.</param>
    /// <param name="ofQuarterBefore">The formula takes the value of the quarter before; else that of its own page.</param>
    /// <param name="changed">Quarter whose page is changed.</param>
    /// <param name="marked">Whether quarter 2 is out of date.</param>
    [Theory]
    [InlineData(TemplateLayout.PerMonthCopies, 4, true, 1, true)]
    [InlineData(TemplateLayout.PerMonthCopies, 2, true, 1, true)]
    [InlineData(TemplateLayout.PerMonthCopies, 4, false, 1, false)]
    [InlineData(TemplateLayout.PerMonthCopies, 2, false, 1, false)]
    [InlineData(TemplateLayout.YearWithMonthColumns, 4, true, 1, true)]
    [InlineData(TemplateLayout.YearWithMonthColumns, 2, true, 1, true)]
    [InlineData(TemplateLayout.YearWithMonthColumns, 4, false, 1, false)]
    [InlineData(TemplateLayout.YearWithMonthColumns, 2, false, 1, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C06")]
    public async Task An_approved_quarter_is_marked_by_what_its_own_page_reads(
        TemplateLayout layout, int rowMonth, bool ofQuarterBefore, int changed, bool marked)
    {
        var world = await ArrangeWithoutMethodologyAsync(layout);
        var table = await AddTableAsync(world, TableLayoutKind.PerPeriodInstance, ownSheet: true, [2, 4], "IN", "OUT");
        var row = rowMonth == 2 ? 0 : 1;
        await using (var db = world.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Projects.Where(p => p.Id == world.Doc.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly)));
            var rowDef = (await db.RowDefs.Where(r => r.TableDefId == table.TableDefId).OrderBy(r => r.Ordinal).ToListAsync())[row];
            var formula = new FormulaDef(table.TableDefId, FormulaScope.Cell, "1", ExpressionDialect.Template);
            formula.AssignCell(rowDef.Id, table.Columns["OUT"]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, ofQuarterBefore ? MonthsBack : SamePage, table.TableDefId, rowDef.RowKeyValue, table.Columns["IN"], filterJson: null,
                periodOffset: ofQuarterBefore ? (short)-1 : null, sortOrder: 0));
            await db.SaveChangesAsync();
        }

        await ApproveAsync(world, 2);
        await JournalOfAsync(world, table, changed, row, "IN", "5", "7", minutes: 1);

        Assert.Equal(marked ? [Period(2)] : [], await MarkedOverVersionsAsync(world));
    }
}
