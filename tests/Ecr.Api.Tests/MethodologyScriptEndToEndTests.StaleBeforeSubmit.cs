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
    /// of date, so the answer the button is made of has to say it. The other sheet reads nothing of it: submitted, and not marked.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H01")]
    public async Task An_edit_after_the_calculation_is_said_before_the_submission_is_refused(bool sheetReadsIt)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 30m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);

        var sheet = sheetReadsIt ? s : b;
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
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
        }

        Assert.True(said == (status == HttpStatusCode.UnprocessableEntity), $"said before: {said}; {(int)status}; the page was told: {month.GetRawText()}");
    }
}
