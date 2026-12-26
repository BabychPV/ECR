using System.Net;
using System.Text.Json;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>H01: what the page is told before the click when the numbers are older than what was entered.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The automatic recalculation is off, a value is changed after a calculation. The submission of the sheet that reads it is refused as out
    /// of date, so the answer the button is made of has to say it, in the language of the reader, with the month and the button to press.
    /// The other sheet reads nothing of it: submitted, and not marked.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(true, "en", "Recalculate")]
    [InlineData(true, "ru", "Пересчитать")]
    [InlineData(true, "kz", "Қайта есептеу")]
    [InlineData(false, "en", "")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H01")]
    public async Task An_edit_after_the_calculation_is_said_before_the_submission_is_refused(bool sheetReadsIt, string language, string button)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 30m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);

        var sheet = sheetReadsIt ? s : b;
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        author.DefaultRequestHeaders.AcceptLanguage.Clear();
        author.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
        var target = await JsonAsync(
            await author.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/submission-target?sheetDefId={sheet.Document.SheetDefId}&periodKey={s.PeriodKey}",
                UriKind.Relative)).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        var month = target.GetProperty("periods").EnumerateArray().Single(p => p.GetProperty("periodKey").GetInt32() == s.PeriodKey);
        var said = month.TryGetProperty("outOfDate", out var mark) && mark.ValueKind == JsonValueKind.Object;

        var (status, body) = await SubmitAsync(author, s, sheet.Document.SheetDefId).ConfigureAwait(true);

        Assert.Equal(sheetReadsIt, body.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, StringComparison.Ordinal));
        if (said)
        {
            Assert.Equal(SubmitBlockChecks.StaleMethodologyMessageKey, mark.GetProperty("messageKey").GetString());
            var message = mark.GetProperty("message").GetString() ?? string.Empty;
            var name = $"{s.PeriodKey / 100:D4}-{s.PeriodKey % 100:D2}";
            Assert.True(
                message.Contains(name, StringComparison.Ordinal) && message.Contains(button, StringComparison.Ordinal)
                && (language == "en" || !message.Contains("Recalculate", StringComparison.Ordinal)),
                $"The person who reads in \"{language}\" is not told the month {name} and the button \"{button}\": {message}");
        }

        Assert.True(said == (status == HttpStatusCode.UnprocessableEntity), $"said before: {said}; {(int)status}; the page was told: {month.GetRawText()}");
    }

    /// <summary>
    /// The same edit, and nothing recalculates by itself. Without a calculation the submission is refused and the sheet stays open; when a person
    /// has recalculated by hand, the sheet is submitted and approved with the number of today, and nobody is asked to confirm an old one.
    /// </summary>
    /// <param name="recalculated">A person pressed "Recalculate" after the edit.</param>
    [Theory(Skip = "TEMP")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H01")]
    public async Task An_edited_sheet_goes_through_only_after_a_recalculation_by_hand(bool recalculated)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 30m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        if (recalculated)
        {
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        }

        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        var (status, body) = await SubmitAsync(author, s).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var approved = await ApproveAsync(approver, s, null).ConfigureAwait(true);

        var expected = recalculated
            ? (HttpStatusCode.NoContent, HttpStatusCode.NoContent, 120m)
            : (HttpStatusCode.UnprocessableEntity, HttpStatusCode.Forbidden, 40m);   // Not submitted: there is nothing to approve.
        var actual = (status, approved.Status, await SliceValueAsync(author, s, 0, "OUT_A").ConfigureAwait(true) ?? 0m);
        Assert.True(expected == actual, $"{actual}; submit: {body}; approve: {approved.Body}");
        Assert.Equal(!recalculated, body.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, StringComparison.Ordinal));
    }
}
