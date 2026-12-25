// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.Approve.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The approval asks the same question as the submission: a submitted sheet with formulas only, whose number is made from an old number of another
/// sheet or another month, is approved only by a person who was told so and confirms it. Its number stays.
/// </summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    /// <remarks><paramref name="lost"/>: the job of the formulas of an edit was lost; otherwise the registry changed.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-old-number-of-other-sheet")]
    public async Task A_submitted_sheet_that_reads_an_old_number_is_approved_only_with_a_confirmation(bool otherMonth, bool lost)
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (later, laterB) = otherMonth ? await AddReaderMonthAsync(s, b).ConfigureAwait(true) : (s, b);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, otherMonth ? MonthRead(s, later, byNumberOfMonth: false) : string.Empty).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, later, laterB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, later, laterB.SheetDefId)).ConfigureAwait(true);

        if (lost)
        {
            await LoseAnEditAsync(app, s, from: Input, to: 2 * Input).ConfigureAwait(true);
        }
        else
        {
            await AddEntryAsync(s, "E2").ConfigureAwait(true);
            await ChangeRegistryAsync(s).ConfigureAwait(true);
        }

        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.Equal(OutWithOneEntry, await OutAsync(later, laterB).ConfigureAwait(true));

        var refused = await ExpectAsync(app, HttpStatusCode.Conflict, ApproveAsync(approver, later, laterB, confirmed: null)).ConfigureAwait(true);
        Assert.Contains($"\"{OutOfDateApproval.RequiredMessageKey}\"", refused, StringComparison.Ordinal);
        var facts = JsonDocument.Parse(refused).RootElement.GetProperty("outOfDate");
        if (lost)
        {
            // The sheet itself may be named too: its formulas were to be worked out by the same job.
            Assert.Contains(
                facts.GetProperty("changes").EnumerateArray(),
                c => c.GetProperty("sheetDefId").GetInt32() == s.Document.SheetDefId && c.GetProperty("periodKey").GetInt32() == s.PeriodKey
                     && c.GetProperty("cause").GetString() == CellChangeOrigins.FormulasNotWorkedOut);
        }
        else
        {
            Assert.Equal(s.RegistryCode, Assert.Single(facts.GetProperty("registries").EnumerateArray()).GetProperty("code").GetString());
        }

        _ = await ExpectAsync(
            app, HttpStatusCode.NoContent, ApproveAsync(approver, later, laterB, facts.GetProperty("hash").GetString())).ConfigureAwait(true);
        Assert.Equal(DocumentStatus.Approved, await StatusOfAsync(later, laterB).ConfigureAwait(true));
        Assert.Equal(OutWithOneEntry, await OutAsync(later, laterB).ConfigureAwait(true));
    }

    /// <summary>
    /// The month of the submitted sheet has a run that saw everything, so its own state says that nothing in it is behind. Only the month it reads
    /// holds an old number: the person is asked all the same.
    /// </summary>
    /// <remarks>
    /// A lost job marks the month that reads it too: its formulas were to be worked out by the same job. Its own recalculation takes that mark away and
    /// calculates it from the old number once more.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-old-number-of-other-sheet")]
    public async Task An_old_number_of_another_month_alone_needs_a_confirmation()
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (later, laterB) = await AddReaderMonthAsync(s, b).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, MonthRead(s, later, byNumberOfMonth: false)).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, later, laterB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, later, laterB.SheetDefId)).ConfigureAwait(true);
        await LoseAnEditAsync(app, s, from: Input, to: 2 * Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        await RecalculateAsync(app, author, later).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.Equal(OutWithOneEntry, await OutAsync(later, laterB).ConfigureAwait(true));

        await using (var db = s.Builder.CreateContext())
        {
            var own = await new MethodologyStore(db).GetCalculationFreshnessAsync(
                later.Document.DocumentId, later.PeriodKey, null, CancellationToken.None).ConfigureAwait(true);
            Assert.False(own.MayHaveSheetBehind, $"precondition: the month of the sheet itself is not behind: {own}");
            Assert.Empty(own.LostFormulaTables);
            var read = await new MethodologyStore(db).GetCalculationFreshnessAsync(
                s.Document.DocumentId, s.PeriodKey, null, CancellationToken.None).ConfigureAwait(true);
            Assert.True(read.LostFormulaTables.Count > 0, $"precondition: the month that is read still holds the lost formulas: {read}");
        }

        var refused = await ExpectAsync(app, HttpStatusCode.Conflict, ApproveAsync(approver, later, laterB, confirmed: null)).ConfigureAwait(true);
        Assert.Contains($"\"{OutOfDateApproval.RequiredMessageKey}\"", refused, StringComparison.Ordinal);
        var facts = JsonDocument.Parse(refused).RootElement.GetProperty("outOfDate");
        var change = Assert.Single(facts.GetProperty("changes").EnumerateArray());
        Assert.Equal((s.Document.SheetDefId, s.PeriodKey), (change.GetProperty("sheetDefId").GetInt32(), change.GetProperty("periodKey").GetInt32()));
        _ = await ExpectAsync(
            app, HttpStatusCode.NoContent, ApproveAsync(approver, later, laterB, facts.GetProperty("hash").GetString())).ConfigureAwait(true);
        Assert.Equal(OutWithOneEntry, await OutAsync(later, laterB).ConfigureAwait(true));
    }

    /// <summary>Nothing it reads changed: no question.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-old-number-of-other-sheet")]
    public async Task A_submitted_sheet_that_reads_a_number_of_today_is_approved_without_a_question()
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, b.SheetDefId)).ConfigureAwait(true);

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, ApproveAsync(approver, s, b, confirmed: null)).ConfigureAwait(true);
    }

    /// <summary>
    /// A person who approves may edit the submitted sheet itself. The job of the formulas of that edit is lost: nothing works them out before the
    /// approval, so it asks. A job lost before the submission is no reason: the submission has calculated the sheet.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-old-number-of-other-sheet")]
    public async Task A_formula_job_of_the_sheet_itself_lost_after_its_submission_needs_a_confirmation(bool lostBefore, bool lostAfter)
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var a = b with { SheetDefId = s.Document.SheetDefId };
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        var value = Input;
        if (lostBefore)
        {
            await LoseAnEditAsync(app, s, from: value, to: 2 * Input).ConfigureAwait(true);
            value = 2 * Input;
        }

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, a.SheetDefId)).ConfigureAwait(true);
        if (lostAfter)
        {
            await LoseAnEditAsync(app, s, from: value, to: 3 * Input).ConfigureAwait(true);
        }

        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        var expected = lostAfter ? HttpStatusCode.Conflict : HttpStatusCode.NoContent;
        var answer = await ExpectAsync(app, expected, ApproveAsync(approver, s, a, confirmed: null)).ConfigureAwait(true);
        if (lostAfter)
        {
            Assert.Contains($"\"{OutOfDateApproval.RequiredMessageKey}\"", answer, StringComparison.Ordinal);
            var change = Assert.Single(JsonDocument.Parse(answer).RootElement.GetProperty("outOfDate").GetProperty("changes").EnumerateArray());
            Assert.Equal(a.SheetDefId, change.GetProperty("sheetDefId").GetInt32());
            Assert.Equal(CellChangeOrigins.FormulasNotWorkedOut, change.GetProperty("cause").GetString());
        }
    }

    /// <summary>
    /// The sheet that reads the registry is submitted after the registry changed: its submission has calculated it, though there is no run and the
    /// mark of the month stays. The sheet that reads it goes through with the new number, and its approval asks nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-source-submitted-after")]
    public async Task A_source_submitted_after_the_change_holds_nobody(bool lost)
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        if (lost)
        {
            await LoseAnEditAsync(app, s, from: Input, to: 2 * Input).ConfigureAwait(true);
        }
        else
        {
            await AddEntryAsync(s, "E2").ConfigureAwait(true);
            await ChangeRegistryAsync(s).ConfigureAwait(true);
        }

        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, s.Document.SheetDefId)).ConfigureAwait(true);

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, b.SheetDefId)).ConfigureAwait(true);
        Assert.Equal(OutWithTwoEntries, await OutAsync(s, b).ConfigureAwait(true));
        _ = await ExpectAsync(app, HttpStatusCode.NoContent, ApproveAsync(approver, s, b, confirmed: null)).ConfigureAwait(true);
    }

    /// <summary>An approved sheet keeps its number, whatever changed behind it: "Check" has nothing to tell about it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-reader")]
    public async Task An_approved_sheet_is_not_told_to_have_an_old_number()
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, b.SheetDefId)).ConfigureAwait(true);
        _ = await ExpectAsync(app, HttpStatusCode.NoContent, ApproveAsync(approver, s, b, confirmed: null)).ConfigureAwait(true);

        await AddEntryAsync(s, "E2").ConfigureAwait(true);
        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        var found = await ExpectAsync(
            app, HttpStatusCode.OK,
            author.PostAsJsonAsync(
                new Uri(string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.Document.DocumentId}/validate"), UriKind.Relative),
                new { periodKey = s.PeriodKey })).ConfigureAwait(true);
        Assert.DoesNotContain("ECR-SUB-4221", found, StringComparison.Ordinal);
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, Scenario s, Reader b, string? confirmed)
        => client.PostAsJsonAsync(
            new Uri(string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.Document.DocumentId}/approve"), UriKind.Relative),
            new { sheetDefId = b.SheetDefId, periodKey = s.PeriodKey, approved = true, confirmedOutOfDate = confirmed });
}
