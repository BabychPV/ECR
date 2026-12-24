// tests/Ecr.Api.Tests/DependentMonthsApiTests.ApprovedMark.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ApproveNovemberThenEditOctoberAsync(app, client, s).ConfigureAwait(true);
        Assert.Single(await MarksAsync(s).ConfigureAwait(true));

        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"DELETE FROM wf.ApprovalState WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {November}").ConfigureAwait(true);
        }

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, ("M10", 9m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);

        Assert.Equal(9m, await KeptAsync(s, "M11", November).ConfigureAwait(true));
        Assert.Empty(await MarksAsync(s).ConfigureAwait(true));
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
