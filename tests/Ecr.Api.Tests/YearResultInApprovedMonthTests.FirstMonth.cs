// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.FirstMonth.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// The number of the year is worked out in the first month. That month is approved, then an input of May is edited: the number stays as
    /// it was, and the list of issues says so, whether the person presses the button or only edits.
    /// </summary>
    /// <param name="place">Where the column of the whole year is.</param>
    /// <param name="press">The person also presses "recalculate".</param>
    [Theory]
    [InlineData(SharedColumn.BesideMonthColumns, false)]
    [InlineData(SharedColumn.BesideMonthColumns, true)]
    [InlineData(SharedColumn.InYearTable, false)]
    [InlineData(SharedColumn.InYearTable, true)]
    [Trait("Requirement", "F21")]
    public async Task An_edit_after_the_first_month_was_approved_names_the_number_of_the_year_that_stays(SharedColumn place, bool press)
    {
        var w = await ArrangeAsync(place);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), approved = true });
        Assert.Empty(await HeldAsync(writer, w));
        var inList = await IssuesInListAsync(writer, w);

        await PatchMayAsync(app, writer, w, 30m);
        if (press)
        {
            await RecalculateAsync(app, writer, w);
        }

        var numbers = (January: await ShownAsync(writer, w, 1), May: await ShownAsync(writer, w, 5), MonthResult: await MonthResultAsync(writer, w));
        var held = await HeldAsync(writer, w);
        Assert.True(numbers == (20m, 20m, 90m) && held.Count == 1, $"{numbers}, entries: {string.Join("; ", held)}\n{app.ErrorsText}");
        Assert.Equal("ZRES", Assert.Single(held[0].GetProperty("columns").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal("100000000000", held[0].GetProperty("errorCode").GetString());
        Assert.Equal(1, await IssuesInListAsync(writer, w) - inList);

        await WorkflowAsync(app, approver, w, "reopen", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), reason = "correction" });
        Assert.Equal(60m, await ShownAsync(writer, w, 5));
        Assert.Empty(await HeldAsync(writer, w));
    }

    /// <summary>
    /// The value of May is typed back: the approved number is the one of today again, so nobody is asked to reopen the month for it. As for what an
    /// approved month reads (<c>ApprovedReadsMark</c>).
    /// </summary>
    /// <param name="place">Where the column of the whole year is.</param>
    /// <param name="press">The person also presses "recalculate" after each edit.</param>
    [Theory]
    [InlineData(SharedColumn.BesideMonthColumns, false)]
    [InlineData(SharedColumn.BesideMonthColumns, true)]
    [InlineData(SharedColumn.InYearTable, true)]
    [Trait("Requirement", "F21")]
    public async Task A_value_typed_back_takes_the_entry_of_the_number_of_the_year_away(SharedColumn place, bool press)
    {
        var w = await ArrangeAsync(place);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await EditAsync(10m, pressed: true);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), approved = true });
        var inList = await IssuesInListAsync(writer, w);

        await EditAsync(30m, press);
        Assert.Single(await HeldAsync(writer, w));
        await EditAsync(press ? 20m : null, press);
        Assert.Single(await HeldAsync(writer, w));

        await EditAsync(10m, press);
        Assert.Equal(20m, await ShownAsync(writer, w, 1));
        Assert.Empty(await HeldAsync(writer, w));
        Assert.Equal(inList, await IssuesInListAsync(writer, w));

        async Task EditAsync(decimal? value, bool pressed)
        {
            await PatchMayAsync(app, writer, w, value);
            if (pressed)
            {
                await RecalculateAsync(app, writer, w);
            }
        }
    }

    /// <summary>
    /// January has another sheet that is open, so January is calculated after the edit; the approved numbers are only carried over, and the
    /// entry stays. The other sheet reads nothing of May and is not named, even when it is approved too.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F21")]
    public async Task A_run_of_another_sheet_of_the_first_month_does_not_take_the_entry_away()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await AddSheetWithYearResultAsync(w, 1);
        int other;
        await using (var db = w.Builder.CreateContext())
        {
            other = await db.SheetDefs.Where(s => s.TemplateVersionId == w.Doc.TemplateVersionId && s.Id != w.Doc.SheetDefId).Select(s => s.Id).SingleAsync();
        }

        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await ApproveJanuaryAsync(w.Doc.SheetDefId);
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(["ZRES"], await NamedAsync());

        await ApproveJanuaryAsync(other);
        Assert.Equal(["ZRES"], await NamedAsync());

        async Task ApproveJanuaryAsync(int sheet)
        {
            await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = sheet, periodKey = Period(1), acknowledgeWarnings = true });
            await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = sheet, periodKey = Period(1), approved = true });
        }

        async Task<IEnumerable<string?>> NamedAsync()
            => (await HeldAsync(writer, w)).Select(h => h.GetProperty("stepCode").GetString());
    }

    /// <summary>
    /// F50: May is edited while January is only submitted, nothing is calculated, and January is approved with its old number. A later run of
    /// January (it has another sheet that is open) carries that number over: the entry stays as long as the number is old.
    /// </summary>
    /// <param name="between">
    /// January between the edit and the approval. Calculated: its number is today's and nothing is named. A calculation that failed for good
    /// brought no number: the entry stays, as it does when January was being calculated during the edit. When another sheet is asked for alone,
    /// the product calculates everything, since this one is marked: the number is today's then, too.
    /// </param>
    [Theory]
    [InlineData(BeforeApproval.NotCalculated)]
    [InlineData(BeforeApproval.Failed)]
    [InlineData(BeforeApproval.OtherSheetCalculated)]
    [InlineData(BeforeApproval.EditedDuringCalculation)]
    [InlineData(BeforeApproval.Calculated)]
    [Trait("Requirement", "F50")]
    public async Task An_edit_before_the_first_month_was_approved_stays_named_after_the_next_run(BeforeApproval between)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await AddSheetWithYearResultAsync(w, 1);
        var broken = false;
        Func<Task>? meanwhile = null;
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.AddScoped<ICalculationRunner>(sp => new MeanwhileRunner(
                sp.GetRequiredService<CalculationOrchestrator>(),
                (documentId, period) => broken && documentId == w.Doc.DocumentId && period == Period(1)
                    ? throw new BusinessRuleException(ErrorCodes.Internal, "January cannot be calculated.")   // a verdict: not repeated
                    : documentId == w.Doc.DocumentId && period == Period(1) && Interlocked.Exchange(ref meanwhile, null) is { } once
                        ? once()
                        : Task.CompletedTask)),
            Settings = new Dictionary<string, string> { [Ecr.Infrastructure.Jobs.EditAutoRecalculation.EnabledKey] = "false" },
        };
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), acknowledgeWarnings = true });
        if (between == BeforeApproval.EditedDuringCalculation)
        {
            // January has read the old input, and its number isn't stored yet.
            meanwhile = () => SendMayAsync(app, writer, w, 30m);
            await RecalculateAsync(app, writer, w);
            Assert.Null(meanwhile);
        }
        else
        {
            await PatchMayAsync(app, writer, w, 30m);
        }

        if (between == BeforeApproval.OtherSheetCalculated)
        {
            await using var db = w.Builder.CreateContext();
            var other = await db.SheetDefs.Where(s => s.TemplateVersionId == w.Doc.TemplateVersionId && s.Id != w.Doc.SheetDefId).Select(s => s.Id).SingleAsync();
            using var worker = await SignInAsync(app, await RecalculatorAsync(w));
            await RecalculateSheetAsync(app, worker, w, other);
        }
        else if (between == BeforeApproval.Calculated)
        {
            await RecalculateAsync(app, writer, w);
        }
        else if (between == BeforeApproval.Failed)
        {
            broken = true;
            await QueueAsync(app, writer, w);
            await DrainAsync(app, w);
            broken = false;
            await using var db = w.Builder.CreateContext();
            Assert.True(await db.CalculationRuns.AnyAsync(r => r.DocumentId == w.Doc.DocumentId && r.PeriodKey == Period(1) && r.Status == "Failed"));
        }

        var today = between is BeforeApproval.Calculated or BeforeApproval.OtherSheetCalculated;

        // An old number is approved only by somebody who was told and confirms.
        var (status, body) = await ApproveAsync(approver, w, w.Doc.SheetDefId, Period(1), null);
        Assert.True(status == (today ? HttpStatusCode.NoContent : HttpStatusCode.Conflict), $"{(int)status} {body}");
        if (status == HttpStatusCode.Conflict)
        {
            var facts = JsonDocument.Parse(body).RootElement.GetProperty("outOfDate");
            (status, body) = await ApproveAsync(approver, w, w.Doc.SheetDefId, Period(1), facts.GetProperty("hash").GetString());
            Assert.True(status == HttpStatusCode.NoContent, $"{(int)status} {body}");

            // Whoever approves is told since when the numbers hold: before the change that is named.
            var calculatedAt = facts.GetProperty("calculatedAt").GetDateTime();
            Assert.All(
                facts.GetProperty("changes").EnumerateArray(),
                c => Assert.True(c.GetProperty("changedAt").GetDateTime() > calculatedAt, facts.GetRawText()));
        }

        await DrainAsync(app, w);
        var before = await SeenAsync();

        await RecalculateAsync(app, writer, w);

        var expected = today ? "January 60: " : "January 20: ZRES";
        Assert.Equal((expected, expected), (before, await SeenAsync()));

        async Task<string> SeenAsync()
            => $"January {await ShownAsync(writer, w, 1):0.##}: {string.Join(", ", (await HeldAsync(writer, w)).Select(h => h.GetProperty("stepCode").GetString()))}";
    }

    /// <summary>
    /// No version of the methodology is in effect in the first month: reopening it would give the added row no number, so nobody is asked to.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F21")]
    public async Task A_late_row_of_a_methodology_not_in_effect_yet_asks_nobody_to_reopen_the_first_month()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns, rowMode: Ecr.Domain.Enums.TableRowMode.Mixed);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), approved = true });
        await AddMayRowAsync(app, writer, w, "ADDED", 7m);
        Assert.Contains(await HeldAsync(writer, w), h => h.GetProperty("kind").GetString() == "YearResultMissing");
        var inList = await IssuesInListAsync(writer, w);

        await using (var db = w.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE mv SET EffectiveFrom = {new DateOnly(Year, 3, 1)}
                  FROM calc.MethodologyVersion mv JOIN cfg.CalculationBinding b ON b.MethodologyId = mv.MethodologyId
                 WHERE b.TableDefId = {w.Doc.TableDefId}
                """);
        }

        Assert.DoesNotContain(await HeldAsync(writer, w), h => h.GetProperty("kind").GetString() == "YearResultMissing");
        Assert.Equal(-1, await IssuesInListAsync(writer, w) - inList);
    }

    /// <summary>What happened to January between the edit and its approval.</summary>
    public enum BeforeApproval
    {
        NotCalculated,
        Failed,
        OtherSheetCalculated,
        EditedDuringCalculation,
        Calculated,
    }

    /// <summary>
    /// Rows added after the first month was approved have no number of the year. The entry names each of them, so that the grid can say it at
    /// the empty cell itself, not only in the first one; the row of the template has its number and is not named.
    /// </summary>
    [Fact]
    [Trait("Finding", "D26")]
    public async Task Every_row_without_a_number_of_the_year_is_named_with_the_month_that_holds_it()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns, rowMode: Ecr.Domain.Enums.TableRowMode.Mixed);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), approved = true });
        await AddMayRowAsync(app, writer, w, "ADDED", 7m);
        await AddMayRowAsync(app, writer, w, "LATER", 8m);

        var missing = Assert.Single(await HeldAsync(writer, w), h => h.GetProperty("kind").GetString() == "YearResultMissing");
        Assert.StartsWith("1", missing.GetProperty("errorCode").GetString(), StringComparison.Ordinal);
        Assert.True(
            missing.TryGetProperty("rowKeys", out var keys) && keys.ValueKind == JsonValueKind.Array,
            $"The rows without a number are not named: {missing}");
        Assert.Equal(["ADDED", "LATER"], keys.EnumerateArray().Select(k => k.GetString()));
    }
}
