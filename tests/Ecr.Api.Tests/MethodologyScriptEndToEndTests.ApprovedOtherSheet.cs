using System.Net.Http.Json;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-approved-input-changed-same-document: the methodology of sheet B sums a column of sheet A. Sheet B of the month is approved and the
/// number on sheet A is changed in the same month: the approved result stays, and the month is marked.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    public async Task An_approved_methodology_result_whose_input_on_another_sheet_changed_stays_and_the_month_is_marked()
    {
        var s = await ArrangeAsync(209907, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);

        var m = await CreateScriptVersionAsync(u.Author, "OS").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {b.TableCode};\ntable Src = {s.TableCode};\noutput OUT_B : t = Sum(Src.{s.ValueColumn});")
            .ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":10}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(10m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        // The other sheet stays a draft, so the month is still calculated.
        await ApproveSecondSheetAsync(s, b).ConfigureAwait(true);
        var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
            .ConfigureAwait(true);
        Assert.Empty(await StaleMonthsAsync(admin, s).ConfigureAwait(true));

        // F338.1: a column of the same table that the script does not take changes nothing in the approved month. Mutation: the table alone decides - red.
        await PatchCellAsync(app, admin, s, rowIndex: 0, 0m, kind: "oil").ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(true);
        var untouched = await StaleMonthsAsync(admin, s).ConfigureAwait(true);
        Assert.True(untouched.Count == 0, $"months: {string.Join(", ", untouched)}; {app.ErrorsText}");

        await PatchCellAsync(app, admin, s, rowIndex: 0, 30m).ConfigureAwait(true);

        // Until the calculation of the edit has ended the month is out of date for another reason: the mark is what stays after it.
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);

        // The answer of the calculation status is kept for a few seconds.
        await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(true);
        var stale = await StaleMonthsAsync(admin, s).ConfigureAwait(true);

        Assert.Equal(10m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));
        Assert.True(stale is [var only] && only == $"{s.PeriodKey}:approved:False", $"months: {string.Join(", ", stale)}; {app.ErrorsText}");

        // Returned to draft: the sheet is calculated from today's inputs and the mark goes.
        using var approver = await SignInAsync(app, ["Document.View", "Document.Reopen"], s, GrantLevel.Approve).ConfigureAwait(true);
        using var returned = await approver.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/reopen", UriKind.Relative),
            new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, reason = "correction" }).ConfigureAwait(true);
        Assert.True(returned.IsSuccessStatusCode, await returned.Content.ReadAsStringAsync().ConfigureAwait(true));
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (stale.Count > 0 && DateTime.UtcNow < until)
        {
            await Task.Delay(1000).ConfigureAwait(true);
            stale = await StaleMonthsAsync(admin, s).ConfigureAwait(true);
        }

        Assert.Equal(30m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));
        Assert.True(stale.Count == 0, $"months: {string.Join(", ", stale)}; {app.ErrorsText}");
    }

    /// <summary>What the calculation chip and the month strip read: month, reason, whether a calculation would renew it.</summary>
    private static async Task<List<string>> StaleMonthsAsync(HttpClient client, Stand s)
    {
        var status = await JsonAsync(
            await client.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/calc-status?periodKey={s.PeriodKey}", UriKind.Relative)).ConfigureAwait(false),
            System.Net.HttpStatusCode.OK).ConfigureAwait(false);
        return
        [
            .. status.GetProperty("staleMonths").EnumerateArray().Select(m =>
                $"{m.GetProperty("periodKey").GetInt32()}:{m.GetProperty("lockedReason").GetString()}:{m.GetProperty("recalculable").GetBoolean()}"),
        ];
    }
}
