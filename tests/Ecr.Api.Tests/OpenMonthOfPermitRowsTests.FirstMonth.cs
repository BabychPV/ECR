using System.Net;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What a refresh or an opening of a later month does in January, which keeps the limits of the whole year.</summary>
public sealed partial class OpenMonthOfPermitRowsTests
{
    private const int March = 202603;

    /// <summary>
    /// January is approved. The permit gives another limit and one more row, and February is refreshed: the approved limit stays on both pages and
    /// the answer names January. The new row shows its limit; a page of a year shows it in January too, as every row
    /// added after the approval, and the sums of January leave it out (LateRowRule).
    /// </summary>
    [Fact]
    [Trait("Card", "permit-row-of-a-later-month-without-limit")]
    public async Task A_refresh_of_February_keeps_what_an_approved_January_shows_and_names_it()
    {
        var s = await ArrangeAsync(year: true);
        await using var _ = s.H;
        try
        {
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await OpenAsync(app, s, January);
            await OpenAsync(app, s, February);
            await ApprovedMonths.ApproveAsync(sql, s.DocumentId, s.Doc.SheetDefId, new PeriodKey(January));
            await using (var db = Context())
            {
                // The approval of the helper is older than the rows, and an older approval does not protect a row.
                await db.Database.ExecuteSqlAsync($"UPDATE wf.ApprovalState SET ApprovedAt = SYSUTCDATETIME() WHERE DocumentId = {s.DocumentId}");
            }

            await SetLimitAsync(s, s.RowKeys[0], 99m);
            var added = await AddPermitRowAsync(s, "S4", 5m);
            using var person = await SignInAsync(app, s);

            var answer = await RefreshOfFebruaryAsync(app, person, s);

            var february = await PageAsync(person, s, February);
            string[] approved = [Row(s, 0, 12.5m), Row(s, 1, 3m), Row(s, 2, 7.25m)];
            Assert.True(
                february.SequenceEqual([.. approved, $"{added}=5"]),
                $"The page of February shows [{Text(february)}], the refresh answers {answer}.");
            Assert.Equal(february, await PageAsync(person, s, January));
            Assert.Contains("approvedMonths", answer, StringComparison.Ordinal);
            Assert.Contains("01.2026", answer, StringComparison.Ordinal);
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    /// <summary>January can't take the new row: its approver decides about the rows of now, or it has no table yet. The answer says so and names it.</summary>
    /// <param name="submitted">January waits for its approval; otherwise nobody has opened it.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Card", "permit-row-of-a-later-month-without-limit")]
    public async Task A_refresh_of_February_names_January_when_it_cannot_take_the_new_row(bool submitted)
    {
        var s = await ArrangeAsync(year: true);
        await using var _ = s.H;
        try
        {
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            if (submitted)
            {
                await OpenAsync(app, s, January);
            }

            await OpenAsync(app, s, February);
            if (submitted)
            {
                await using var db = Context();
                var state = new ApprovalState(s.DocumentId, s.Doc.SheetDefId, January);
                state.Submit(1, DateTime.UtcNow);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync();
            }

            var before = await RowsAsync(s, January);
            var added = await AddPermitRowAsync(s, "S4", 5m);
            using var person = await SignInAsync(app, s);

            var answer = await RefreshOfFebruaryAsync(app, person, s);

            Assert.Contains(added, await RowsAsync(s, February));
            Assert.Equal(before, await RowsAsync(s, January));
            Assert.Contains("firstMonthHeld", answer, StringComparison.Ordinal);
            Assert.Contains("01.2026", answer, StringComparison.Ordinal);
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    /// <summary>February and March are opened at once after the permit got one more row: January gets the row once, and both pages show its limit.</summary>
    [Fact]
    [Trait("Card", "permit-row-of-a-later-month-without-limit")]
    public async Task Two_months_that_open_at_once_bring_the_new_row_once()
    {
        var s = await ArrangeAsync(year: true);
        await using var _ = s.H;
        try
        {
            using var app = Slow();
            await OpenAsync(app, s, January);
            var added = await AddPermitRowAsync(s, "S4", 5m);
            using var first = await SignInAsync(app, s);
            using var second = await SignInAsync(app, s);

            var pages = await Task.WhenAll(OpenedAsync(app, first, s, February), OpenedAsync(app, second, s, March));

            string[] expected = [Row(s, 0, 12.5m), Row(s, 1, 3m), Row(s, 2, 7.25m), $"{added}=5"];
            Assert.Equal(expected, pages[0]);
            Assert.Equal(expected, pages[1]);
            Assert.Equal(s.RowKeys.Append(added).Order(), await RowsAsync(s, January));
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    private static async Task<string> RefreshOfFebruaryAsync(EcrApiFactory app, HttpClient person, Scenario s)
    {
        using var response = await person.PostAsync(
            new Uri($"/api/v1/documents/{s.DocumentId}/permit-bindings/{s.Binding}/refresh?periodKey={February}", UriKind.Relative), null);
        var answer = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"The refresh of February: {(int)response.StatusCode} {answer}\n{app.ErrorsText}");
        return answer;
    }
}
