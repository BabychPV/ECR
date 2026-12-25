// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.OneOfTwoColumns.cs
using System.Net.Http.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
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

    /// <summary>
    /// F92: the condition of the binding changes, so the column shows its number in other rows; the results stay the same, whatever else the methodology
    /// fills, and only the settings know. A condition that leaves the cell as it was marks nothing.
    /// </summary>
    [Theory]
    [InlineData("X_M05", 5, 30, true)]
    [InlineData("X_M05", 5, 30, false)]
    [InlineData("ZRES", 3, 20, true)]
    [InlineData("ZRES", 3, 20, false)]
    [Trait("Requirement", "fx-vanished-number-readers")]
    public async Task A_submitted_month_is_marked_once_when_the_condition_of_a_column_empties_its_cell(string column, int month, int number, bool empties)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        int columnId;
        int key;
        string output;
        string methodologist;
        int methodologyId;
        await using (var db = w.Builder.CreateContext())
        {
            columnId = await db.ColumnDefs.Where(c => c.TableDefId == w.Doc.TableDefId && c.Code == column).Select(c => c.Id).SingleAsync();
            key = await db.ColumnDefs.Where(c => c.TableDefId == w.Doc.TableDefId && c.Code == "IN_M05").Select(c => c.Id).SingleAsync();
            var binding = await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == columnId);
            (methodologyId, output) = (binding.MethodologyId, binding.OutputCode);
            methodologist = await AddUserAsync(db, w.Doc.ProjectId, GrantLevel.Read, "Calculation.EditRule");
        }

        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var settings = await SignInAsync(app, methodologist);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(
            app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(month), acknowledgeWarnings = true });
        await RecalculateAsync(app, writer, w);
        Assert.Equal(
            ((decimal?)number, 0),
            (await ResultAsync(writer, w, month, column), await JournalAsync(w, month, RecalculationSkips.AuditRecalculatedAfterSubmission)));

        // The text of a number has the sixteen decimals of the store.
        var condition = $$"""{"{{key}}":"{{(empties ? 20 : 10)}}.0000000000000000"}""";
        using (var saved = await settings.PutAsJsonAsync(
                   new Uri($"/api/v1/methodologies/{methodologyId}/bindings/{columnId}/{output}", UriKind.Relative),
                   new { matchJson = condition, isActive = true }))
        {
            Assert.True(saved.IsSuccessStatusCode, $"{saved.StatusCode}: {await saved.Content.ReadAsStringAsync()}");
        }

        await RecalculateAsync(app, writer, w);
        await RecalculateAsync(app, writer, w);

        var shown = await ResultAsync(writer, w, month, column);
        var marks = await JournalAsync(w, month, RecalculationSkips.AuditRecalculatedAfterSubmission);
        Assert.True(
            shown == (empties ? null : (decimal?)number) && marks == (empties ? 1 : 0),
            $"month {month} was submitted with {number} in {column}; now the cell shows {shown?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "nothing"}, "
            + $"and the approver is told {marks} times, expected {(empties ? 1 : 0)}");
    }

    /// <summary>The other way round: the binding of the second column is switched on after the submission, so an empty cell has a number.</summary>
    [Fact]
    [Trait("Requirement", "fx-vanished-number-readers")]
    public async Task A_submitted_month_is_marked_once_when_a_second_column_is_switched_on()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var (methodologyId, columnId, output, methodologist) = await BindSecondColumnAsync(w, "X_M05", firstIsActive: false);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var settings = await SignInAsync(app, methodologist);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(
            app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(5), acknowledgeWarnings = true });
        await RecalculateAsync(app, writer, w);
        Assert.Equal(
            ((decimal?)null, 0),
            (await ResultAsync(writer, w, 5, "X_M05"), await JournalAsync(w, 5, RecalculationSkips.AuditRecalculatedAfterSubmission)));

        using (var saved = await settings.PutAsJsonAsync(
                   new Uri($"/api/v1/methodologies/{methodologyId}/bindings/{columnId}/{output}", UriKind.Relative),
                   new { matchJson = "{}", isActive = true }))
        {
            Assert.True(saved.IsSuccessStatusCode, $"{saved.StatusCode}: {await saved.Content.ReadAsStringAsync()}");
        }

        await RecalculateAsync(app, writer, w);

        Assert.Equal(
            ((decimal?)30m, 1),
            (await ResultAsync(writer, w, 5, "X_M05"), await JournalAsync(w, 5, RecalculationSkips.AuditRecalculatedAfterSubmission)));
    }

    /// <summary>Another methodology takes the column over: one cell has another number, so the history of the submitted month says one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "fx-vanished-number-readers")]
    public async Task A_number_that_another_methodology_gives_now_is_counted_once(bool deleted)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(
            app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(5), acknowledgeWarnings = true });
        await RecalculateAsync(app, writer, w);

        await VanishAsync(w, "X_M05", deleted ? VanishReason.BindingRemoved : VanishReason.BindingSwitchedOff);
        await using (var db = w.Builder.CreateContext())
        {
            var table = await db.TableDefs.Where(t => t.Id == w.Doc.TableDefId).Select(t => t.Code).SingleAsync();
            var column = await db.ColumnDefs.SingleAsync(c => c.TableDefId == w.Doc.TableDefId && c.Code == "X_M05");
            await PublishAsync(db, $"rows from {table};\noutput N: kg = row.IN[5] * 4;", "N", column);
        }

        await RecalculateAsync(app, writer, w);

        Assert.Equal(40m, await ResultAsync(writer, w, 5, "X_M05"));
        await using var read = w.Builder.CreateContext();
        var reasons = await read.ApprovalEvents
            .Where(e => e.DocumentId == w.Doc.DocumentId && e.PeriodKey == Period(5) && e.Action == ApprovalAction.SourceRefreshed)
            .Select(e => e.Reason)
            .ToListAsync();
        Assert.Equal([SourceRefreshWords.Results + "=1"], reasons);
    }

    /// <summary>The methodology of the column fills a second one with the same output; with a person who may change the settings.</summary>
    private static async Task<(int MethodologyId, int ColumnId, string Output, string Methodologist)> BindSecondColumnAsync(
        World w, string column, bool firstIsActive = true)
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
        binding.Update(binding.MatchJson, firstIsActive);
        db.CalculationBindings.Add(new CalculationBinding(w.Doc.TableDefId, second.Id, binding.MethodologyId, binding.OutputCode, "{}"));
        await db.SaveChangesAsync();
        return (binding.MethodologyId, first.Id, binding.OutputCode, await AddUserAsync(db, w.Doc.ProjectId, GrantLevel.Read, "Calculation.EditRule"));
    }
}
