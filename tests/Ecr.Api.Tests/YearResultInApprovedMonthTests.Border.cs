using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Two numbers of the year made of the same input, side by side: the formula follows, the result of the methodology stays.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// January keeps the numbers of the year, so it is the month where the two rules meet. A later month that holds the result is named with its
    /// column. January is not: while all its sheets are approved it is not calculated (F21, card fx-held-year-number-first-month-approved).
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    public async Task A_formula_of_the_year_follows_while_the_result_of_the_methodology_stays(int approvedMonth)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await AddFormulaOfTheYearAsync(w);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((20m, 11m), (await ShownAsync(writer, w, 1), await ResultAsync(writer, w, 1, "YFORM")));

        await WorkflowAsync(
            app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(approvedMonth), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(approvedMonth), approved = true });
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        Assert.Equal((20m, 31m), (await ShownAsync(writer, w, 1), await ResultAsync(writer, w, 1, "YFORM")));
        if (approvedMonth == 1)
        {
            return;
        }

        var held = Assert.Single(await HeldAsync(writer, w));
        Assert.Equal("ZRES", Assert.Single(held.GetProperty("columns").EnumerateArray()).GetProperty("code").GetString());
    }

    /// <summary>A column of the year with [IN_M05] + 1, next to the shared result.</summary>
    private static async Task AddFormulaOfTheYearAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var column = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("YFORM"), Name("YFORM"), 95, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        var input = await db.ColumnDefs.Where(c => c.TableDefId == w.Doc.TableDefId && c.Code == "IN_M05").Select(c => c.Id).SingleAsync();
        var formula = new FormulaDef(w.Doc.TableDefId, FormulaScope.Column, "[IN_M05] + 1", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, w.Doc.TableDefId, rowKey: null, input, filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync();
    }
}
