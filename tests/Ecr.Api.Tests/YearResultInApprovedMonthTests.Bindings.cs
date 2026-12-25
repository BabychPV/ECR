using System.Net.Http.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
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
        Assert.Equal("001000000000M", Assert.Single(await HeldAsync(writer, w)).GetProperty("errorCode").GetString());

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(((decimal?)afterReturn, (decimal?)afterReturn), (await ShownAsync(writer, w, 3), await ShownAsync(writer, w, 5)));
        Assert.Empty(await HeldAsync(writer, w));
    }

    /// <summary>
    /// March is approved with a blank cell. The column is then bound to an output that the present run already has for another column: the
    /// cell stays blank, before the next calculation and after it.
    /// </summary>
    [Fact]
    public async Task A_cell_approved_blank_stays_blank_when_the_column_is_bound()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await ChangeBindingAsync(w, BindingChange.SwitchedOff);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        Assert.Null(await ShownAsync(writer, w, 3));
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);

        await BindToOutputOfAsync(w, from: "X_M05", to: "ZRES");
        Assert.Null(await ShownAsync(writer, w, 3));
        await RecalculateAsync(app, writer, w);
        Assert.Null(await ShownAsync(writer, w, 3));

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(30m, await ShownAsync(writer, w, 3));
    }

    /// <summary>
    /// A row added after the approval has no number of the earlier methodology in the changed column. Where another column of the table shows
    /// that output too, the number is there; the list of issues names the column and says where it comes from.
    /// </summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, 14)]
    public async Task A_row_added_after_the_approval_waits_for_the_new_methodology(bool outputShownElsewhere, int? waiting)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns, rowMode: TableRowMode.Mixed);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await AddRowAsync(app, writer, w);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(14m, await AddedAsync(writer, w));

        if (outputShownElsewhere)
        {
            await BindToOutputOfAsync(w, from: "ZRES", to: "X_M05");
        }

        await ChangeBindingAsync(w, BindingChange.OtherMethodology);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((20m, (decimal?)waiting), (await ShownAsync(writer, w, 3), await AddedAsync(writer, w)));
        var entry = Assert.Single(await HeldAsync(writer, w));
        Assert.Equal(
            ("ZRES", "001000000000M"),
            (Assert.Single(entry.GetProperty("columns").EnumerateArray()).GetProperty("code").GetString(), entry.GetProperty("errorCode").GetString()));

        // It is calculated, not older than its inputs: another month may be submitted with it, like with every number that is held.
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(4), acknowledgeWarnings = true });

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((50m, 35m), (await ShownAsync(writer, w, 3), await AddedAsync(writer, w)));
    }

    /// <summary>"Approved too" does not bring the new methodology into an approved month: the approval names the one it was approved with.</summary>
    [Fact]
    public async Task An_administrator_does_not_write_the_number_of_the_new_binding()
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

        await RunApprovedTooAsync(app, w, approvedLater: false);

        Assert.Equal(20m, await ShownAsync(writer, w, 3));
    }

    /// <summary>The steps that explain the approved number go along when the run that worked it out is replaced.</summary>
    [Fact]
    public async Task The_origin_of_the_approved_number_stays_readable()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await using (var db = w.Builder.CreateContext())
        {
            // Steps are kept only where the methodology asks for them.
            Assert.Equal(1, await db.Methodologies
                .Where(m => db.CalculationBindings.Any(b => b.MethodologyId == m.Id && b.IsActive
                    && db.ColumnDefs.Any(x => x.Id == b.ColumnDefId && x.TableDefId == w.Doc.TableDefId && x.Code == "ZRES")))
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.TraceSteps, true)));
        }

        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        var before = await StepsOfYearResultAsync(w);
        Assert.NotEmpty(before);

        await ChangeBindingAsync(w, BindingChange.OtherMethodology);
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        await RecalculateAsync(app, writer, w);

        Assert.Equal(before, await StepsOfYearResultAsync(w));
    }

    private static async Task<List<string>> StepsOfYearResultAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        return await db.Database
            .SqlQuery<string>($"""
                SELECT CONCAT(s.StepCode, N'|', s.Expression, N'|', s.Value) AS [Value]
                FROM   calc.CalculationResult r
                JOIN   calc.CalculationRun u ON u.Id = r.CalculationRunId AND u.Status = N'Current'
                JOIN   calc.CalculationStep s ON s.PeriodKey = r.PeriodKey AND s.ResultId = r.Id AND s.CalculationRunId = r.CalculationRunId
                WHERE  r.PeriodKey = {Period(1)} AND r.DocumentId = {w.Doc.DocumentId} AND r.OutputCode = N'Z'
                """)
            .OrderBy(s => s)
            .ToListAsync();
    }

    private static async Task AddRowAsync(EcrApiFactory app, HttpClient client, World w)
    {
        using var added = await client.PatchAsJsonAsync(Uri(w, "cells"), new
        {
            tableInstanceId = w.Inputs[5],
            periodKey = Period(5),
            origin = "UserEdit",
            rows = new[]
            {
                new { rowKey = "ADDED", baseVersion = (string?)null, cells = new[] { new { columnCode = "IN_M05", value = (object)"7" } } },
            },
        });
        await AssertOkAsync(app, "new row", added);
    }

    private static async Task<decimal?> AddedAsync(HttpClient client, World w)
        => Value(await RowAsync(client, w, w.Results[5], "ADDED"), "ZRES");

    /// <summary>Binds a column to the output that another column of the table has.</summary>
    private static async Task BindToOutputOfAsync(World w, string from, string to)
    {
        await using var db = w.Builder.CreateContext();
        var columns = await db.ColumnDefs.Where(c => c.TableDefId == w.Doc.TableDefId).ToDictionaryAsync(c => c.Code, c => c.Id);
        var source = await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == columns[from] && b.IsActive);
        db.CalculationBindings.Add(new CalculationBinding(w.Doc.TableDefId, columns[to], source.MethodologyId, source.OutputCode, "{}"));
        await db.SaveChangesAsync();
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
