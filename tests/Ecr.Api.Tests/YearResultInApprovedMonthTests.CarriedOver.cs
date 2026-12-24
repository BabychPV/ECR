using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The approved number comes from a methodology that the run does not work out itself, or that shares its output code with another one in
/// the same table.
/// </summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// The earlier methodology still works on another sheet, and January of that sheet is approved: no run works it out any more, all its
    /// numbers are taken over from the present run. The new methodology waits all the same, and the list of issues says so.
    /// </summary>
    [Fact]
    public async Task The_new_binding_waits_when_the_run_takes_the_approved_number_over()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var otherSheet = await BindOnAnotherSheetTooAsync(w);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await ApproveAndChangeTheBindingAsync(app, writer, approver, w, otherSheet);

        var entry = Assert.Single(await HeldAsync(writer, w));
        Assert.Equal(
            ("001000000000M", (decimal?)20m),
            (entry.GetProperty("errorCode").GetString(), await ShownAsync(writer, w, 4)));
    }

    /// <summary>
    /// April is submitted with the approved number of the year and still shows it after the calculation: its approver has nothing to look at
    /// again. Only the first month, or the months of the year as the button calculates them.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task A_submitted_month_that_keeps_the_approved_number_gets_no_mark(bool newBinding, bool onlyFirstMonth)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(4), acknowledgeWarnings = true });
        var before = await JournalAsync(w, 4, RecalculationSkips.AuditRecalculatedAfterSubmission);

        if (newBinding)
        {
            await ChangeBindingAsync(w, BindingChange.OtherMethodology);
        }
        else
        {
            await PatchMayAsync(app, writer, w, 30m);
        }

        if (onlyFirstMonth)
        {
            await using (var scope = app.Services.CreateAsyncScope())
            {
                _ = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IRecalculationJob>(
                    $"~doc{w.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}-{Period(1).ToString(CultureInfo.InvariantCulture)}",
                    new { w.Doc.DocumentId, PeriodKey = Period(1), SheetDefId = (int?)null, RecalculateSubmitted = true },
                    CancellationToken.None);
            }

            await DrainAsync(app, w);
        }
        else
        {
            await RecalculateAsync(app, writer, w);
        }

        Assert.Equal(
            (0, (decimal?)20m, 0),
            (before, await ShownAsync(writer, w, 4), await JournalAsync(w, 4, RecalculationSkips.AuditRecalculatedAfterSubmission)));
    }

    /// <summary>The number changes when March is returned, and that is when the approver of the submitted April is told.</summary>
    [Fact]
    public async Task A_submitted_month_is_marked_when_the_taken_over_number_gives_way()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var otherSheet = await BindOnAnotherSheetTooAsync(w);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await ApproveAndChangeTheBindingAsync(app, writer, approver, w, otherSheet);
        var before = await JournalAsync(w, 4, RecalculationSkips.AuditRecalculatedAfterSubmission);

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);

        Assert.Equal(
            ((decimal?)50m, 1),
            (await ShownAsync(writer, w, 4), await JournalAsync(w, 4, RecalculationSkips.AuditRecalculatedAfterSubmission) - before));
    }

    /// <summary>
    /// The steps of an approved number go along with it. Another methodology of the table with the same output code is worked out anew in every
    /// run and has the steps of that run only.
    /// </summary>
    [Fact]
    public async Task The_steps_of_another_methodology_with_the_same_output_do_not_pile_up()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        int other;
        await using (var db = w.Builder.CreateContext())
        {
            var january = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("X_M01"), Name("X"), 31, CellDataType.Calculated);
            january.SetMonth(true, 1);
            db.ColumnDefs.Add(january);
            await db.SaveChangesAsync();
            var source = await db.TableDefs.Where(t => t.Id == w.Doc.TableDefId).Select(t => t.Code).SingleAsync();
            other = await PublishAsync(db, $"rows from {source};\noutput Z: kg = row.IN[5] * 7;", "Z", january);
            Assert.Equal(3, await db.Methodologies
                .Where(m => db.CalculationBindings.Any(b => b.MethodologyId == m.Id && b.TableDefId == w.Doc.TableDefId))
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.TraceSteps, true)));
        }

        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        var before = await StepCountAsync(w, other);
        Assert.True(before > 0, "No step of the other methodology.");

        await RecalculateAsync(app, writer, w);
        await RecalculateAsync(app, writer, w);

        Assert.Equal(before, await StepCountAsync(w, other));
    }

    /// <summary>One methodology gives 20 to the column of the year and to one of another sheet; before the start, the host keeps the template.</summary>
    private static async Task<int> BindOnAnotherSheetTooAsync(World w)
    {
        await AddSheetWithYearResultAsync(w, 1);
        await using var db = w.Builder.CreateContext();
        var columns = await db.ColumnDefs
            .Where(c => (c.TableDefId == w.Doc.TableDefId && c.Code == "ZRES")
                        || (c.Code == "ZMORE1" && db.TableDefs.Any(t => t.Id == c.TableDefId
                            && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == w.Doc.TemplateVersionId))))
            .ToListAsync();
        Assert.Equal(2, columns.Count);
        var ids = columns.ConvertAll(c => c.Id);
        Assert.Equal(2, await db.CalculationBindings.Where(b => ids.Contains(b.ColumnDefId)).ExecuteDeleteAsync());
        var other = columns.Single(c => c.Code == "ZMORE1").TableDefId;
        var tables = await db.TableDefs.Where(t => t.Id == w.Doc.TableDefId || t.Id == other).ToListAsync();
        var rows = string.Concat(tables.Select(t => $"rows from {t.Code};\n"));
        await PublishAsync(db, rows + "output Z: kg = 20;", "Z", [.. columns]);
        return tables.Single(t => t.Id == other).SheetDefId;
    }

    /// <summary>March is approved and April submitted with 20, January of the other sheet is approved; the column then gets another methodology.</summary>
    private static async Task ApproveAndChangeTheBindingAsync(
        EcrApiFactory app, HttpClient writer, HttpClient approver, World w, int otherSheet)
    {
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(4), acknowledgeWarnings = true });
        Assert.Equal(20m, await ShownAsync(writer, w, 4));
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = otherSheet, periodKey = Period(1), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = otherSheet, periodKey = Period(1), approved = true });

        await ChangeBindingAsync(w, BindingChange.OtherMethodology);
        await RecalculateAsync(app, writer, w);
    }

    private static async Task<int> StepCountAsync(World w, int methodologyId)
    {
        await using var db = w.Builder.CreateContext();
        return await db.Database
            .SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value]
                FROM   calc.CalculationResult r
                JOIN   calc.CalculationRun u ON u.Id = r.CalculationRunId AND u.Status = N'Current'
                JOIN   calc.MethodologyVersion v ON v.Id = r.MethodologyVersionId AND v.MethodologyId = {methodologyId}
                JOIN   calc.CalculationStep s ON s.PeriodKey = r.PeriodKey AND s.ResultId = r.Id AND s.CalculationRunId = r.CalculationRunId
                WHERE  r.PeriodKey = {Period(1)} AND r.DocumentId = {w.Doc.DocumentId}
                """)
            .SingleAsync();
    }
}
