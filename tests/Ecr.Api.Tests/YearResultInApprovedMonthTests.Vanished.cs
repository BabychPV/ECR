// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.Vanished.cs
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-submitted-number-vanished-mark: a submitted month had a number, and the calculation leaves an empty cell. That is a change as any other one: the
/// approver has to be told, once.
/// </summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>Why the number is no longer there.</summary>
    public enum VanishReason
    {
        /// <summary>The binding is deleted; the sheet has another methodology.</summary>
        BindingRemoved,

        /// <summary>The binding is deleted, and no other one is left in the document.</summary>
        LastBindingRemoved,

        /// <summary>The binding is switched off.</summary>
        BindingSwitchedOff,

        /// <summary>The methodology is withdrawn, the binding stays.</summary>
        MethodologyWithdrawn,

        /// <summary>The row has no input any more, so the methodology gives no result.</summary>
        NoResult,
    }

    [Theory]
    [InlineData(VanishReason.BindingRemoved)]
    [InlineData(VanishReason.LastBindingRemoved)]
    [InlineData(VanishReason.BindingSwitchedOff)]
    [InlineData(VanishReason.MethodologyWithdrawn)]
    [InlineData(VanishReason.NoResult)]
    [Trait("Requirement", "fx-submitted-number-vanished-mark")]
    public Task A_submitted_month_is_marked_once_when_its_own_number_vanishes(VanishReason reason) => VanishesAsync("X_M05", month: 5, reason);

    /// <summary>The number of the year is worked out in January and shown in March, which is submitted.</summary>
    [Theory]
    [InlineData(VanishReason.BindingRemoved)]
    [InlineData(VanishReason.LastBindingRemoved)]
    [InlineData(VanishReason.BindingSwitchedOff)]
    [InlineData(VanishReason.MethodologyWithdrawn)]
    [InlineData(VanishReason.NoResult)]
    [Trait("Requirement", "fx-submitted-number-vanished-mark")]
    public Task A_submitted_month_is_marked_once_when_the_number_of_the_year_vanishes(VanishReason reason) => VanishesAsync("ZRES", month: 3, reason);

    /// <summary>The number was gone before the submission, so the approver sees what was submitted: no mark.</summary>
    [Theory]
    [InlineData("X_M05", 5)]
    [InlineData("ZRES", 3)]
    [Trait("Requirement", "fx-submitted-number-vanished-mark")]
    public async Task A_number_that_vanished_before_the_submission_gives_no_mark(string column, int month)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await VanishAsync(w, column, VanishReason.BindingRemoved);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(
            app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(month), acknowledgeWarnings = true });

        await RecalculateAsync(app, writer, w);

        Assert.Null(await ResultAsync(writer, w, month, column));
        Assert.Equal(0, await JournalAsync(w, month, RecalculationSkips.AuditRecalculatedAfterSubmission));
    }

    private async Task VanishesAsync(string column, int month, VanishReason reason)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(
            app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(month), acknowledgeWarnings = true });
        await RecalculateAsync(app, writer, w);
        Assert.Equal(column == "ZRES" ? 20m : 30m, await ResultAsync(writer, w, month, column));
        Assert.Equal(0, await JournalAsync(w, month, RecalculationSkips.AuditRecalculatedAfterSubmission));

        await VanishAsync(w, column, reason);
        await RecalculateAsync(app, writer, w);
        var after = (Number: await ResultAsync(writer, w, month, column),
            Marks: await JournalAsync(w, month, RecalculationSkips.AuditRecalculatedAfterSubmission));
        await RecalculateAsync(app, writer, w);

        Assert.Equal(
            ((decimal?)null, 1, 1),
            (after.Number, after.Marks, await JournalAsync(w, month, RecalculationSkips.AuditRecalculatedAfterSubmission)));
    }

    private static async Task VanishAsync(World w, string column, VanishReason reason)
    {
        await using var db = w.Builder.CreateContext();
        var id = await db.ColumnDefs.Where(c => c.TableDefId == w.Doc.TableDefId && c.Code == column).Select(c => c.Id).SingleAsync();
        var binding = db.CalculationBindings.Where(b => b.ColumnDefId == id);
        var changed = reason switch
        {
            VanishReason.BindingRemoved => await binding.ExecuteDeleteAsync(),
            VanishReason.LastBindingRemoved =>
                await db.CalculationBindings.Where(b => b.TableDefId == w.Doc.TableDefId).ExecuteDeleteAsync() - 1,
            VanishReason.BindingSwitchedOff => await binding.ExecuteUpdateAsync(u => u.SetProperty(b => b.IsActive, false)),
            VanishReason.MethodologyWithdrawn => await db.MethodologyVersions
                .Where(v => binding.Any(b => b.MethodologyId == v.MethodologyId))
                .ExecuteUpdateAsync(u => u.SetProperty(v => v.Status, TemplateVersionStatus.Deprecated)),
            _ => await db.Database.ExecuteSqlAsync($"""
                DELETE c FROM doc.CellValue AS c
                  JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                 WHERE r.PeriodKey = {Period(5)} AND r.TableInstanceId = {w.Inputs[5]} AND c.ValueNumeric = 10 AND c.IsCalculated = 0
                """),
        };
        Assert.Equal(1, changed);
    }
}
