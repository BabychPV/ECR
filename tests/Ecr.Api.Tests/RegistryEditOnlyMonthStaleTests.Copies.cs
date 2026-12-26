// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.Copies.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>An old number of another month or sheet when a sheet has copies: a copy reads the original of the other sheets.</summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    /// <summary>The copy of the sheet that reads the old number is held like the original, and goes through after the recalculation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-copies")]
    public async Task A_copy_that_reads_an_old_number_is_not_submitted_with_it(bool otherMonth)
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (later, laterB) = otherMonth ? await AddReaderMonthAsync(s, b).ConfigureAwait(true) : (s, b);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, otherMonth ? MonthRead(s, later, byNumberOfMonth: false) : string.Empty).ConfigureAwait(true);
        var copy = await AddCopyAsync(later, b.SheetDefId, b.TableDefId, "B1").ConfigureAwait(true);
        var copyB = laterB with { RowId = copy.RowId };
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, later, laterB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        await RecalculateAsync(app, author, later).ConfigureAwait(true);
        await ExpectOutAsync(app, later, copyB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        await LoseAnEditAsync(app, s, from: Input, to: 2 * Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        await ExpectCopyRefusedOrRightAsync(app, submitter, later, copyB, copy.SheetCopyId).ConfigureAwait(true);

        await RecalculateAsync(app, author, s).ConfigureAwait(true);
        await ExpectOutAsync(app, later, copyB, OutWithTwoEntries).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        _ = await ExpectAsync(
            app, HttpStatusCode.NoContent, SubmitCopyAsync(submitter, later, b.SheetDefId, copy.SheetCopyId)).ConfigureAwait(true);
        Assert.Equal(OutWithTwoEntries, await OutAsync(later, copyB).ConfigureAwait(true));
    }

    /// <summary>
    /// An edit of a sheet is worked out in every sheet that reads it, a copy too: otherwise the copy shows a number that is neither new nor
    /// marked as old.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-copy-reads-edited-sheet")]
    public async Task An_edit_of_a_sheet_reaches_the_copy_that_reads_it()
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        var copyB = b with { RowId = (await AddCopyAsync(s, b.SheetDefId, b.TableDefId, "B1").ConfigureAwait(true)).RowId };
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        await RecalculateAsync(app, author, s).ConfigureAwait(true);
        await ExpectOutAsync(app, s, copyB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        await PatchAsync(app, author, s, 0, s.InputCode, 2 * Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithTwoEntries).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        var number = await OutAsync(s, copyB).ConfigureAwait(true);
        var marked = (await FreshnessAsync(s).ConfigureAwait(true)).Stale;
        Assert.True(
            number == OutWithTwoEntries || marked,
            $"the original shows {OutWithTwoEntries}, its copy {ShowNumber(number)}, the month is marked as out of date: {marked}");
    }

    /// <summary>
    /// A changed registry entry starts no calculation, it marks the month: the copy is held by the mark, and the recalculation it asks for reaches
    /// the copy as well.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-copy-reads-edited-sheet")]
    public async Task A_changed_registry_holds_the_copy_until_the_recalculation_that_reaches_it()
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        var copy = await AddCopyAsync(s, b.SheetDefId, b.TableDefId, "B1").ConfigureAwait(true);
        var copyB = b with { RowId = copy.RowId };
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, copyB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        await AddEntryAsync(s, "E2").ConfigureAwait(true);
        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.Equal(OutWithOneEntry, await OutAsync(s, copyB).ConfigureAwait(true));
        Assert.True((await FreshnessAsync(s).ConfigureAwait(true)).Stale, "the copy has the old number and the month is not marked");
        await ExpectCopyRefusedOrRightAsync(app, submitter, s, copyB, copy.SheetCopyId).ConfigureAwait(true);

        await RecalculateAsync(app, author, s).ConfigureAwait(true);
        await ExpectOutAsync(app, s, copyB, OutWithTwoEntries).ConfigureAwait(true);
    }

    /// <summary>
    /// The number that is read is the one of the original, and it is old: its job was lost. Only a copy of that sheet is submitted afterwards, which
    /// calculates the copy and not the original. The original has never been submitted, so nothing is stored about it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-copies")]
    public async Task A_submitted_copy_of_the_source_does_not_make_the_number_of_the_original_new(bool otherMonth)
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (later, laterB) = otherMonth ? await AddReaderMonthAsync(s, b).ConfigureAwait(true) : (s, b);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, otherMonth ? MonthRead(s, later, byNumberOfMonth: false) : string.Empty).ConfigureAwait(true);
        string rowKey;
        await using (var db = s.Builder.CreateContext())
        {
            rowKey = await db.RowDefs.Where(r => r.TableDefId == s.Document.TableDefId).Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(true);
        }

        var copy = await AddCopyAsync(s, s.Document.SheetDefId, s.Document.TableDefId, rowKey).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, later, laterB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        await LoseAnEditAsync(app, s, from: Input, to: 2 * Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        _ = await ExpectAsync(
            app, HttpStatusCode.NoContent, SubmitCopyAsync(submitter, s, s.Document.SheetDefId, copy.SheetCopyId)).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        await ExpectRefusedOrRightAsync(app, submitter, later, laterB).ConfigureAwait(true);
        await SubmitAfterRecalculationAsync(app, author, submitter, s, later, laterB).ConfigureAwait(true);
    }

    private static async Task ExpectCopyRefusedOrRightAsync(EcrApiFactory app, HttpClient client, Scenario s, Reader copy, long sheetCopyId)
    {
        using var response = await SubmitCopyAsync(client, s, copy.SheetDefId, sheetCopyId).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        var number = await OutAsync(s, copy).ConfigureAwait(false);
        Assert.True(
            response.StatusCode == HttpStatusCode.UnprocessableEntity
            || (response.StatusCode == HttpStatusCode.NoContent && number == OutWithTwoEntries),
            $"submit of the copy: {(int)response.StatusCode}, OUT = {ShowNumber(number)}, a full recalculation gives {OutWithTwoEntries}\n{body}\n{app.ErrorsText}");
    }

    private static Task<HttpResponseMessage> SubmitCopyAsync(HttpClient client, Scenario s, int sheetDefId, long sheetCopyId)
        => client.PostAsJsonAsync(
            new Uri(string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.Document.DocumentId}/submit"), UriKind.Relative),
            new { sheetDefId, periodKey = s.PeriodKey, sheetCopyId });

    /// <summary>A copy of a sheet with one empty row of its own in the month.</summary>
    private async Task<(long SheetCopyId, long RowId)> AddCopyAsync(Scenario s, int sheetDefId, int tableDefId, string rowKey, short ordinal = 2)
    {
        await using var db = s.Builder.CreateContext();
        (await db.SheetDefs.SingleAsync(d => d.Id == sheetDefId).ConfigureAwait(false)).SetCopyable(true);
        var original = await db.DocumentSheets
            .SingleAsync(d => d.DocumentId == s.Document.DocumentId && d.SheetDefId == sheetDefId && d.CopyOfId == null).ConfigureAwait(false);
        var copy = original.CreateCopy(ordinal);
        db.DocumentSheets.Add(copy);
        _ = await db.SaveChangesAsync().ConfigureAwait(false);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var key = new PeriodKey(s.PeriodKey);
        var now = DateTime.UtcNow;
        db.TableInstances.Add(new TableInstance(key, instanceId, s.Document.DocumentId, tableDefId, now, copy.Id));
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create(rowKey), 1, now));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        return (copy.Id, rowId);
    }
}
