// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.OneOfTwoColumns.cs
using System.Net.Http.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F57 (a): one methodology fills two columns, and one of them is switched off in the settings. The results stay the same, but a cell of the submitted
/// month is empty: the approver has to be told, once.
/// </summary>
public sealed partial class YearResultInApprovedMonthTests
{
    [Theory]
    [InlineData("X_M05", 5, 30)]
    [InlineData("ZRES", 3, 20)]
    [Trait("Requirement", "fx-vanished-number-readers")]
    public async Task A_submitted_month_is_marked_once_when_one_of_two_columns_is_switched_off(string column, int month, int number)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var (methodologyId, columnId, output, methodologist) = await BindSecondColumnAsync(w, column);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var settings = await SignInAsync(app, methodologist);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        var unaffected = month == 5 ? 3 : 5;
        await WorkflowAsync(
            app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(month), acknowledgeWarnings = true });
        if (column == "X_M05")
        {
            await WorkflowAsync(
                app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(unaffected), acknowledgeWarnings = true });
        }

        await RecalculateAsync(app, writer, w);
        Assert.Equal(number, await ResultAsync(writer, w, month, column));
        Assert.Equal(0, await JournalAsync(w, month, RecalculationSkips.AuditRecalculatedAfterSubmission));

        using (var saved = await settings.PutAsJsonAsync(
                   new Uri($"/api/v1/methodologies/{methodologyId}/bindings/{columnId}/{output}", UriKind.Relative),
                   new { matchJson = "{}", isActive = false }))
        {
            Assert.True(saved.IsSuccessStatusCode, $"{saved.StatusCode}: {await saved.Content.ReadAsStringAsync()}");
        }

        await RecalculateAsync(app, writer, w);
        await RecalculateAsync(app, writer, w);

        Assert.Equal(
            ((decimal?)null, (decimal?)number, 1, 0),
            (await ResultAsync(writer, w, month, column), await ResultAsync(writer, w, month, column == "ZRES" ? "ZRES2" : "X2_M05"),
                await JournalAsync(w, month, RecalculationSkips.AuditRecalculatedAfterSubmission),
                await JournalAsync(w, unaffected, RecalculationSkips.AuditRecalculatedAfterSubmission)));
    }

    /// <summary>The methodology of the column fills a second one with the same output; with a person who may change the settings.</summary>
    private static async Task<(int MethodologyId, int ColumnId, string Output, string Methodologist)> BindSecondColumnAsync(World w, string column)
    {
        await using var db = w.Builder.CreateContext();
        var first = await db.ColumnDefs.SingleAsync(c => c.TableDefId == w.Doc.TableDefId && c.Code == column);
        var binding = await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == first.Id);
        var second = new ColumnDef(
            w.Doc.TableDefId, EcrCode.Create(first.IsMonthColumn ? "X2_M05" : "ZRES2"), Name("second"), 120, CellDataType.Calculated);
        if (first.IsMonthColumn)
        {
            second.SetMonth(true, 5);
        }

        db.ColumnDefs.Add(second);
        await db.SaveChangesAsync();
        db.CalculationBindings.Add(new CalculationBinding(w.Doc.TableDefId, second.Id, binding.MethodologyId, binding.OutputCode, "{}"));
        await db.SaveChangesAsync();
        return (binding.MethodologyId, first.Id, binding.OutputCode, await AddUserAsync(db, w.Doc.ProjectId, GrantLevel.Read, "Calculation.EditRule"));
    }
}
