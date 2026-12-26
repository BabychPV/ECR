using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F101: a copy of sheet A reads its own number of another month (FY = [other month].[FX] * 3), and that month of the copy is approved. No
/// recalculation writes an approved number, so asking for one before the submission helps nobody.
/// </summary>
/// <remarks>The input of the original and of its copy differ, so that a copy that read the original would be seen.</remarks>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    private const decimal InputOfOriginal = 5m;

    /// <summary>The registry changes after the approval: the approved number stays, and the next month is submitted with it.</summary>
    /// <remarks>
    /// <paramref name="wholeMonth"/>: every sheet of the month that is read is approved, so its recalculation has nothing to do and nothing but
    /// returning the approved copy to work is left. Otherwise only the copy is approved (the original, when it is the one that reads).
    /// </remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-copy")]
    public async Task An_approved_number_of_another_month_does_not_hold_the_sheet_or_copy_that_reads_it(bool copy, bool wholeMonth)
    {
        var w = await ArrangeTwoMonthsAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, w.Month.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(w.Month, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(w.Month, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        await CalculateBothAsync(app, author, w).ConfigureAwait(true);
        var sheet = w.Month.Document.SheetDefId;
        if (copy || wholeMonth)
        {
            await SubmitAndApproveAsync(app, submitter, approver, w.Month, sheet, w.CopyId).ConfigureAwait(true);
        }

        if (!copy || wholeMonth)
        {
            await SubmitAndApproveAsync(app, submitter, approver, w.Month, sheet, copyId: null).ConfigureAwait(true);
        }

        if (wholeMonth)
        {
            await SubmitAndApproveAsync(app, submitter, approver, w.Month, w.OtherSheet.SheetDefId, copyId: null).ConfigureAwait(true);
        }

        await ChangeTheRegistryAsync(app, w.Month).ConfigureAwait(true);
        var (approved, reads, input) = copy ? (w.Fx, w.FyLater, Input) : (w.FxOfOriginal, w.FyLaterOfOriginal, InputOfOriginal);
        long? copyId = copy ? w.CopyId : null;

        var submitted = await SubmitPartAsync(submitter, w.Later, sheet, copyId).ConfigureAwait(true);

        if (submitted.Status != HttpStatusCode.NoContent)
        {
            // What the refusal asks for: is it possible, and does it change anything?
            var asked = await AnswerAsync(author.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{w.Month.Document.DocumentId}/recalculate", UriKind.Relative),
                new { periodKey = w.Month.PeriodKey.ToString(CultureInfo.InvariantCulture) })).ConfigureAwait(true);
            await QueueIsEmptyAsync(app, w.Month).ConfigureAwait(true);
            var number = await OutAsync(w.Month, approved).ConfigureAwait(true);
            var again = await SubmitPartAsync(submitter, w.Later, sheet, copyId).ConfigureAwait(true);
            Assert.Fail(
                $"submit of the later month: {(int)submitted.Status} {submitted.Body}\n"
                + $"recalculation of the approved month: {(int)asked.Status} {asked.Body}\n"
                + $"the approved number was {ShowNumber(input)} and is {ShowNumber(number)}\n"
                + $"submit again: {(int)again.Status} {again.Body}\n{app.ErrorsText}");
        }

        Assert.Equal(input, await OutAsync(w.Month, approved).ConfigureAwait(true));
        Assert.Equal(3 * input, await OutAsync(w.Later, reads).ConfigureAwait(true));
    }

    /// <summary>The other side: the approved original says nothing about its open copy. Its old number holds it, and a recalculation is enough.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-copy")]
    public async Task An_open_copy_is_held_by_its_own_old_number_though_the_original_is_approved()
    {
        var w = await ArrangeTwoMonthsAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, w.Month.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(w.Month, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(w.Month, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        await CalculateBothAsync(app, author, w).ConfigureAwait(true);
        var sheet = w.Month.Document.SheetDefId;
        await SubmitAndApproveAsync(app, submitter, approver, w.Month, sheet, copyId: null).ConfigureAwait(true);
        await ChangeTheRegistryAsync(app, w.Month).ConfigureAwait(true);

        var refused = await SubmitPartAsync(submitter, w.Later, sheet, w.CopyId).ConfigureAwait(true);

        Assert.True(refused.Status == HttpStatusCode.UnprocessableEntity, $"{(int)refused.Status} {refused.Body}\n{app.ErrorsText}");
        using (var problem = JsonDocument.Parse(refused.Body))
        {
            Assert.True(SubmitBlockChecks.IsAboutOtherMonths(problem.RootElement.GetProperty("messageKey").GetString()), refused.Body);
        }

        await RecalculateAsync(app, author, w.Month).ConfigureAwait(true);
        await ExpectOutAsync(app, w.Month, w.Fx, 2 * Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, w.Month).ConfigureAwait(true);
        Assert.Equal(InputOfOriginal, await OutAsync(w.Month, w.FxOfOriginal).ConfigureAwait(true));

        var submitted = await SubmitPartAsync(submitter, w.Later, sheet, w.CopyId).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}\n{app.ErrorsText}");
        Assert.Equal(3 * 2 * Input, await OutAsync(w.Later, w.FyLater).ConfigureAwait(true));
    }

    /// <param name="Month">The month that is read.</param>
    /// <param name="Later">The month whose FY reads it.</param>
    /// <param name="OtherSheet">Sheet B, the only other one of the document.</param>
    /// <param name="CopyId">The copy of sheet A.</param>
    /// <param name="Fx">FX of the copy in <paramref name="Month"/>.</param>
    /// <param name="FxOfOriginal">The same of the original.</param>
    /// <param name="FyLater">FY of the copy in <paramref name="Later"/>.</param>
    /// <param name="FyLaterOfOriginal">The same of the original.</param>
    private sealed record TwoMonths(
        Scenario Month, Scenario Later, Reader OtherSheet, long CopyId, Reader Fx, Reader FxOfOriginal, Reader FyLater, Reader FyLaterOfOriginal);

    private async Task<TwoMonths> ArrangeTwoMonthsAsync()
    {
        var s = await ArrangeAsync(rowCount: 1, indirect: true, extra: ["Calculation.Recalculate"]).ConfigureAwait(false);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(false);
        var (later, _) = await AddReaderMonthAsync(s, b).ConfigureAwait(false);
        var (sheet, table) = (s.Document.SheetDefId, s.Document.TableDefId);
        string rowKey;
        long originalLater;
        await using (var db = s.Builder.CreateContext())
        {
            rowKey = await db.RowDefs.Where(r => r.TableDefId == table).Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
            originalLater = await db.TableRows
                .Where(r => r.PeriodKeyValue == later.PeriodKey
                            && db.TableInstances.Any(i => i.Id == r.TableInstanceId && i.PeriodKeyValue == later.PeriodKey
                                                          && i.DocumentId == s.Document.DocumentId && i.TableDefId == table))
                .Select(r => r.Id).SingleAsync().ConfigureAwait(false);
        }

        var copy = await AddCopyAsync(s, sheet, table, rowKey).ConfigureAwait(false);
        var copyLater = await AddMonthOfCopyAsync(later, table, rowKey, copy.SheetCopyId).ConfigureAwait(false);
        var fy = s.IndirectColumnId!.Value;
        return new TwoMonths(
            s, later, b, copy.SheetCopyId,
            new Reader(sheet, table, s.FormulaColumnId, copy.RowId), new Reader(sheet, table, s.FormulaColumnId, s.Document.RowIds[0]),
            new Reader(sheet, table, fy, copyLater), new Reader(sheet, table, fy, originalLater));
    }

    /// <summary>Publishes the formulas and calculates the month that is read, with one entry in the registry: FX equals the input.</summary>
    private static async Task CalculateBothAsync(EcrApiFactory app, HttpClient author, TwoMonths w)
    {
        var s = w.Month;
        await SaveFormulaAsync(
            app, author, s, s.IndirectColumnId!.Value, $"{MonthRead(s, w.Later, byNumberOfMonth: false)}[{s.FormulaCode}] * 3").ConfigureAwait(false);
        await PublishReaderAsync(app, author, s, w.OtherSheet).ConfigureAwait(false);
        await PatchAsync(app, author, s, 0, s.InputCode, InputOfOriginal).ConfigureAwait(false);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(false);
        await using (var db = s.Builder.CreateContext())
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(s.PeriodKey), w.Fx.RowId, s.Document.ColumnDefIds[1]), s.Document.TableDefId,
                new CellValueData { ValueNumeric = Input }));
            _ = await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await RecalculateAsync(app, author, s).ConfigureAwait(false);
        await ExpectOutAsync(app, s, w.Fx, Input).ConfigureAwait(false);
        await ExpectOutAsync(app, s, w.FxOfOriginal, InputOfOriginal).ConfigureAwait(false);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(false);
    }

    private static async Task ChangeTheRegistryAsync(EcrApiFactory app, Scenario s)
    {
        await QueueIsEmptyAsync(app, s).ConfigureAwait(false);
        await AddEntryAsync(s, "E2").ConfigureAwait(false);
        await ChangeRegistryAsync(s).ConfigureAwait(false);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(false);
        Assert.True((await FreshnessAsync(s).ConfigureAwait(false)).Stale, "precondition: the month that is read is marked");
    }

    private static async Task SubmitAndApproveAsync(
        EcrApiFactory app, HttpClient submitter, HttpClient approver, Scenario s, int sheetDefId, long? copyId)
    {
        var submitted = await SubmitPartAsync(submitter, s, sheetDefId, copyId).ConfigureAwait(false);
        Assert.True(
            submitted.Status == HttpStatusCode.NoContent, $"precondition: submit {(int)submitted.Status} {submitted.Body}\n{app.ErrorsText}");
        _ = await ExpectAsync(
            app, HttpStatusCode.NoContent,
            approver.PostAsJsonAsync(
                new Uri(string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.Document.DocumentId}/approve"), UriKind.Relative),
                new { sheetDefId, periodKey = s.PeriodKey, approved = true, sheetCopyId = copyId })).ConfigureAwait(false);
    }

    /// <summary>Submits the original (<paramref name="copyId"/> is <c>null</c>) or a copy.</summary>
    private static Task<(HttpStatusCode Status, string Body)> SubmitPartAsync(HttpClient client, Scenario s, int sheetDefId, long? copyId)
        => AnswerAsync(copyId is { } id ? SubmitCopyAsync(client, s, sheetDefId, id) : SubmitAsync(client, s, sheetDefId));

    private static async Task<(HttpStatusCode Status, string Body)> AnswerAsync(Task<HttpResponseMessage> call)
    {
        using var response = await call.ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>One more month of a copy that exists already, with one empty row.</summary>
    private async Task<long> AddMonthOfCopyAsync(Scenario month, int tableDefId, string rowKey, long sheetCopyId)
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var key = new PeriodKey(month.PeriodKey);
        var now = DateTime.UtcNow;
        await using var db = month.Builder.CreateContext();
        db.TableInstances.Add(new TableInstance(key, instanceId, month.Document.DocumentId, tableDefId, now, sheetCopyId));
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create(rowKey), 1, now));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        return rowId;
    }
}
