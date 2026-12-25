// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.BeforeSubmit.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>H01: the page is told before the click that the sheet reads an old number of another month.</summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    /// <summary>
    /// The month of the sheet itself looks up to date, the old number is in the month it reads. The submission is refused, so the answer the
    /// button is made of has to say so, with the same key; after the recalculation it says nothing.
    /// </summary>
    /// <param name="ofCopy">A copy of the sheet is asked about and submitted; its original is approved already.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H01")]
    public async Task An_old_number_of_another_month_is_said_before_the_submission_is_refused(bool ofCopy)
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (later, laterB) = await AddReaderMonthAsync(s, b).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, MonthRead(s, later, byNumberOfMonth: false)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        long? copy = null;
        var asked = laterB;
        if (ofCopy)
        {
            var added = await AddCopyAsync(later, b.SheetDefId, b.TableDefId, "B1").ConfigureAwait(true);
            copy = added.SheetCopyId;
            asked = laterB with { RowId = added.RowId };
        }

        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, later, asked, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.Null(await SaidBeforeAsync(app, submitter, later, asked, copy).ConfigureAwait(true));

        if (ofCopy)
        {
            // An approved original is asked nothing any more; its copy is still to be submitted.
            _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, later, laterB.SheetDefId)).ConfigureAwait(true);
            _ = await ExpectAsync(app, HttpStatusCode.NoContent, ApproveAsync(approver, later, laterB, confirmed: null)).ConfigureAwait(true);
        }

        await LoseAnEditAsync(app, s, from: Input, to: 2 * Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        var said = await SaidBeforeAsync(app, submitter, later, asked, copy).ConfigureAwait(true);
        var refused = await ExpectAsync(
            app, HttpStatusCode.UnprocessableEntity,
            copy is { } id ? SubmitCopyAsync(submitter, later, laterB.SheetDefId, id) : SubmitAsync(submitter, later, laterB.SheetDefId)).ConfigureAwait(true);
        Assert.True(said is not null, $"nothing was said before; the submission: {refused}");
        Assert.Contains($"\"{said}\"", refused, StringComparison.Ordinal);

        await RecalculateAsync(app, author, s).ConfigureAwait(true);
        await ExpectOutAsync(app, later, asked, OutWithTwoEntries).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.Null(await SaidBeforeAsync(app, submitter, later, asked, copy).ConfigureAwait(true));
    }

    /// <summary>The key of what the month to submit says about old numbers; <c>null</c> - nothing.</summary>
    private static async Task<string?> SaidBeforeAsync(EcrApiFactory app, HttpClient client, Scenario s, Reader b, long? sheetCopyId)
    {
        var body = await ExpectAsync(app, HttpStatusCode.OK, client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Document.DocumentId}/submission-target?sheetDefId={b.SheetDefId}&periodKey={s.PeriodKey}{(sheetCopyId is { } id ? $"&sheetCopyId={id}" : string.Empty)}",
            UriKind.Relative))).ConfigureAwait(false);

        // The numbers of all tables of the sheet are for the server: some of them may be closed to this reader.
        Assert.DoesNotContain(Ecr.Application.Validation.HiddenValidationIssues.SheetTablesParam, body, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(body);
        var month = json.RootElement.GetProperty("periods").EnumerateArray().Single(p => p.GetProperty("periodKey").GetInt32() == s.PeriodKey);
        return month.TryGetProperty("outOfDate", out var mark) && mark.ValueKind == JsonValueKind.Object
            ? mark.GetProperty("messageKey").GetString()
            : null;
    }
}
