// tests/Ecr.Api.Tests/DependentMonthsApiTests.ApprovedMark.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-approved-month-mark, the owner's decision of 24.12: the value of an open month may be changed while the next month, which takes it over, is
/// approved. The approved number stays and gets a mark; the mark goes when the numbers agree again or the month is returned and calculated.
/// </summary>
public sealed partial class DependentMonthsApiTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task An_approved_number_that_would_change_today_is_marked_and_names_the_month()
    {
        var s = await YearSheetAsync(withTotal: true).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ApproveNovemberThenEditOctoberAsync(app, client, s).ConfigureAwait(true);

        Assert.Equal(5m, await KeptAsync(s, "M11", November).ConfigureAwait(true));
        var mark = Assert.Single(await MarksAsync(s).ConfigureAwait(true));
        Assert.Equal((November, s.ColumnIds["M11"], (int?)View, (int?)s.ColumnIds["M10"]),
            (mark.PeriodKey, mark.ColumnDefId, mark.SourcePeriodKey, mark.SourceColumnDefId));

        // The person sees where and why.
        using (var answer = await client.GetAsync(new Uri(
                   $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={November}", UriKind.Relative)).ConfigureAwait(true))
        {
            var body = await answer.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(answer.StatusCode == HttpStatusCode.OK, body);
            using var json = JsonDocument.Parse(body);
            var shown = Assert.Single(json.RootElement.GetProperty("formulaErrors").EnumerateArray());
            Assert.Equal((FormulaError.ApprovedCode, s.ColumnCodes["M11"], s.ColumnCodes["M10"], View), (
                shown.GetProperty("errorCode").GetString(), shown.GetProperty("columnCode").GetString(),
                shown.GetProperty("source").GetProperty("columnCode").GetString(),
                shown.GetProperty("source").GetProperty("periodKey").GetInt32()));
        }

        // A page of the year shows November next to October: the mark of a number stands where the number stands.
        var shownHere = (await SliceAsync(client, s).ConfigureAwait(true)).GetProperty("calcErrors")
            .GetProperty($"{s.RowKeys[0]}:{s.ColumnCodes["M11"]}");
        Assert.Equal(FormulaError.ApprovedCode, shownHere.GetProperty("errorCode").GetString());

        // The total of the year calculates with the approved number: the mark is no error.
        Assert.Equal(5m, await KeptAsync(s, Free, Anchor).ConfigureAwait(true));

        // A second change does not write a second mark; back to the old value, and it is gone.
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, ("M10", 8m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal(mark.Id, Assert.Single(await MarksAsync(s).ConfigureAwait(true)).Id);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, ("M10", 5m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Empty(await MarksAsync(s).ConfigureAwait(true));
        Assert.Equal(5m, await KeptAsync(s, "M11", November).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task The_mark_goes_when_the_month_is_returned_and_calculated()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);

        // Granted before the sign-in: a session keeps the permissions it was opened with.
        await AllowAsync(s, "Document.Reopen").ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var roleId = await db.RoleAssignments.Where(a => a.UserId == s.WriterId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            await db.ResourceGrants.Where(g => g.RoleId == roleId)
                .ExecuteUpdateAsync(set => set.SetProperty(g => g.Level, GrantLevel.Manage)).ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ApproveNovemberThenEditOctoberAsync(app, client, s).ConfigureAwait(true);
        Assert.Single(await MarksAsync(s).ConfigureAwait(true));

        // The action of a person, and nothing else: the return itself queues the calculation.
        await ExpectAsync(app, HttpStatusCode.NoContent, client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/reopen", UriKind.Relative),
            new { sheetDefId = s.Doc.SheetDefId, periodKey = November, reason = "correction" })).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);

        Assert.Equal(7m, await KeptAsync(s, "M11", November).ConfigureAwait(true));
        Assert.Empty(await MarksAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// A mark of a cell that has no formula any more (the formula was removed, or the document moved to another version) goes with the next full
    /// calculation. A mark of an approved cell that is still calculated stays.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task The_mark_of_a_cell_that_is_not_calculated_any_more_goes()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ApproveNovemberThenEditOctoberAsync(app, client, s).ConfigureAwait(true);
        var kept = Assert.Single(await MarksAsync(s).ConfigureAwait(true));
        await using (var db = s.Builder.CreateContext())
        {
            // The same mark on a column nothing calculates, with a formula that does not exist.
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO calc.FormulaError (DocumentId, PeriodKey, TableInstanceId, TableDefId, SheetCopyId, TableRowId, RowKey, ColumnDefId,
                                               FormulaDefId, Kind, ErrorCode, Since)
                SELECT DocumentId, PeriodKey, TableInstanceId, TableDefId, SheetCopyId, TableRowId, RowKey, {s.ColumnIds["M2"]}, 2147483000,
                       Kind, ErrorCode, Since
                  FROM calc.FormulaError WHERE Id = {kept.Id}
                """).ConfigureAwait(true);
        }

        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<RecalculationService>()
                .RecalculateAllAsync(s.Doc.DocumentId, new PeriodKey(November), CancellationToken.None).ConfigureAwait(true);
        }

        Assert.Equal(kept.Id, Assert.Single(await MarksAsync(s).ConfigureAwait(true)).Id);
    }

    /// <summary>November was approved before October had a value: there is no approved number that stays, so the entry must not speak of one.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    public async Task A_number_an_approved_month_never_had_is_said_to_be_not_calculated()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await SetStatusAsync(s, 11, DocumentStatus.Approved).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, ("M10", 7m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);

        Assert.Null(await KeptAsync(s, "M11", November).ConfigureAwait(true));
        await using var db = s.Builder.CreateContext();
        var entry = await db.FormulaErrors.AsNoTracking().SingleAsync(e => e.DocumentId == s.Doc.DocumentId).ConfigureAwait(true);
        Assert.Equal(("#NOTCALCULATED", November, s.ColumnIds["M11"], (int?)s.ColumnIds["M10"]),
            (entry.ErrorCode, entry.PeriodKey, entry.ColumnDefId, entry.SourceColumnDefId));
    }

    /// <summary>An open month is written, so it never gets a mark.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task An_open_month_gets_no_mark()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        foreach (var value in new[] { 5m, 7m })
        {
            await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, ("M10", value))).ConfigureAwait(true);
            await SettledAsync(app, s).ConfigureAwait(true);
        }

        Assert.Equal(7m, await KeptAsync(s, "M11", November).ConfigureAwait(true));
        Assert.Empty(await MarksAsync(s).ConfigureAwait(true));
    }

    private static async Task<List<FormulaError>> MarksAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.FormulaErrors.AsNoTracking()
            .Where(e => e.DocumentId == s.Doc.DocumentId && e.ErrorCode == FormulaError.ApprovedCode).ToListAsync().ConfigureAwait(false);
    }
}
