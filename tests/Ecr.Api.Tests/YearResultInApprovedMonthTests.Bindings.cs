using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The column of the year gets another binding while a month is approved: the change is accepted, the approved number stays in that document
/// until the last approved month is returned.
/// </summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>What happens to the binding of the column.</summary>
    public enum BindingChange
    {
        /// <summary>Another methodology takes over.</summary>
        OtherMethodology,

        /// <summary>Another methodology takes over and has no number for the row.</summary>
        OtherMethodologyWithoutNumber,

        /// <summary>The binding is switched off.</summary>
        SwitchedOff,

        /// <summary>The binding is deleted.</summary>
        Removed,
    }

    [Theory]
    [InlineData(BindingChange.OtherMethodology, 150)]
    [InlineData(BindingChange.OtherMethodologyWithoutNumber, null)]
    [InlineData(BindingChange.SwitchedOff, null)]
    [InlineData(BindingChange.Removed, null)]
    public async Task An_approved_month_keeps_the_number_when_the_binding_changes(BindingChange change, int? afterReturn)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);

        await ChangeBindingAsync(w, change);
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((20m, 20m, 90m), (await ShownAsync(writer, w, 3), await ShownAsync(writer, w, 5), await MonthResultAsync(writer, w)));

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(((decimal?)afterReturn, (decimal?)afterReturn), (await ShownAsync(writer, w, 3), await ShownAsync(writer, w, 5)));
    }

    /// <summary>April is approved with the number that is shown then; it keeps it when March, approved earlier, is returned.</summary>
    [Fact]
    public async Task A_month_approved_after_the_change_keeps_the_number_it_was_approved_with()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await ChangeBindingAsync(w, BindingChange.OtherMethodology);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(4), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(4), approved = true });

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);

        Assert.Equal((20m, 20m), (await ShownAsync(writer, w, 3), await ShownAsync(writer, w, 4)));
    }

    /// <summary>A month that is only submitted gets the number of the new binding, and its approver is told.</summary>
    [Fact]
    public async Task A_submitted_month_gets_the_number_of_the_new_binding_and_the_mark()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);

        await ChangeBindingAsync(w, BindingChange.OtherMethodology);
        await RecalculateAsync(app, writer, w);

        Assert.Equal(50m, await ShownAsync(writer, w, 3));
        Assert.Equal(1, await JournalOfMarchAsync(w, RecalculationSkips.AuditRecalculatedAfterSubmission));
    }

    /// <summary>Written directly: the screen refuses to leave a published column without any source, a new template version may still do it.</summary>
    private static async Task ChangeBindingAsync(World w, BindingChange change)
    {
        await using var db = w.Builder.CreateContext();
        var column = await db.ColumnDefs.SingleAsync(c => c.TableDefId == w.Doc.TableDefId && c.Code == "ZRES");
        var old = db.CalculationBindings.Where(b => b.ColumnDefId == column.Id);
        var changed = change == BindingChange.Removed
            ? await old.ExecuteDeleteAsync()
            : await old.ExecuteUpdateAsync(u => u.SetProperty(b => b.IsActive, false));
        Assert.Equal(1, changed);
        if (change is BindingChange.SwitchedOff or BindingChange.Removed)
        {
            return;
        }

        var source = await db.TableDefs.Where(t => t.Id == w.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        await PublishAsync(db, $"rows from {source};\noutput W: kg = row.IN[5] * 5;", "W", column);
        if (change == BindingChange.OtherMethodologyWithoutNumber)
        {
            // A condition that no row meets.
            var condition = $$"""{"{{w.Doc.ColumnDefIds[0]}}":"no such value"}""";
            Assert.Equal(1, await db.CalculationBindings
                .Where(b => b.ColumnDefId == column.Id && b.IsActive)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.MatchJson, condition)));
        }
    }
}
