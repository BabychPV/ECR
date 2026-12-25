using System.Net;
using System.Text.Json;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class OpenMonthOfPermitRowsTests
{
    /// <summary>
    /// The permit gets one more row, with a limit, after January was opened. February has the row, when it opens and when it is refreshed from
    /// the permit; its page must show the limit, or the answer must name the row that has none.
    /// </summary>
    /// <param name="year">A sheet kept once a year; otherwise every month has its own rows (control).</param>
    /// <param name="refresh">February is open already and is refreshed from the permit; otherwise it opens now.</param>
    /// <param name="approved">January is approved, so its values can't change.</param>
    [Theory]
    [Trait("Card", "permit-row-of-a-later-month-without-limit")]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public async Task A_row_that_is_new_in_February_shows_its_limit_or_is_named(bool year, bool refresh, bool approved)
    {
        var s = await ArrangeAsync(year);
        await using var _ = s.H;
        try
        {
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await OpenAsync(app, s, January);
            if (refresh)
            {
                await OpenAsync(app, s, February);
            }

            if (approved)
            {
                await ApprovedMonths.ApproveAsync(sql, s.DocumentId, s.Doc.SheetDefId, new PeriodKey(January));
            }

            var added = await AddPermitRowAsync(s, "S4", 5m);
            using var person = await SignInAsync(app, s);
            var answer = string.Empty;
            if (refresh)
            {
                using var response = await person.PostAsync(
                    new Uri($"/api/v1/documents/{s.DocumentId}/permit-bindings/{s.Binding}/refresh?periodKey={February}", UriKind.Relative), null);
                answer = $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"The refresh of February: {answer}\n{app.ErrorsText}");
            }

            var february = refresh ? await PageAsync(person, s, February) : await OpenedAsync(app, person, s, February);

            Assert.Contains(added, await RowsAsync(s, February));
            var stored = (await StoredAsync(s, February)).Where(c => c.StartsWith(added, StringComparison.Ordinal));
            Assert.True(
                february.Contains($"{added}=5") || answer.Contains(added, StringComparison.Ordinal),
                $"The permit gives the new row {added} the limit 5. The page of February shows [{Text(february)}], "
                + $"{(refresh ? $"the refresh answers {answer}" : "the opening says nothing")}. The tables of February hold [{Text(stored)}], "
                + $"the page of January shows [{Text(await PageAsync(person, s, January))}].");
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    /// <summary>
    /// The permit gives another limit for a row that both months have, January is open. A refresh of February must bring the limit to the page,
    /// or not say that it updated the row.
    /// </summary>
    /// <param name="year">A sheet kept once a year; otherwise every month has its own rows (control).</param>
    [Theory]
    [Trait("Card", "permit-row-of-a-later-month-without-limit")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_limit_that_a_refresh_of_February_says_it_updated_is_on_the_page(bool year)
    {
        var s = await ArrangeAsync(year);
        await using var _ = s.H;
        try
        {
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await OpenAsync(app, s, January);
            await OpenAsync(app, s, February);
            await SetLimitAsync(s, s.RowKeys[0], 99m);
            using var person = await SignInAsync(app, s);
            using var response = await person.PostAsync(
                new Uri($"/api/v1/documents/{s.DocumentId}/permit-bindings/{s.Binding}/refresh?periodKey={February}", UriKind.Relative), null);
            var answer = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"The refresh of February: {(int)response.StatusCode} {answer}\n{app.ErrorsText}");
            using var json = JsonDocument.Parse(answer);
            var updated = json.RootElement.GetProperty("updated").GetInt32();

            var february = await PageAsync(person, s, February);

            Assert.True(
                february.Contains(Row(s, 0, 99m)) || (updated == 0 && json.RootElement.GetProperty("warnings").GetArrayLength() > 0),
                $"The permit changed the limit of {s.RowKeys[0]} from 12.5 to 99. The refresh of February answers {answer}, its page shows "
                + $"[{Text(february)}], the page of January [{Text(await PageAsync(person, s, January))}]. The tables of February hold "
                + $"[{Text(await StoredAsync(s, February))}].");
        }
        finally
        {
            await ResetAsync(s);
        }
    }
}
