// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.BeforeSubmit.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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

        // Somebody recalculates only the month of the sheet: its own mark goes, the number it reads is as old as before.
        await RecalculateAsync(app, author, later).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, later).ConfigureAwait(true);
        Assert.False((await FreshnessAsync(later).ConfigureAwait(true)).Stale, "precondition: the month of the sheet itself is up to date");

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

    /// <summary>
    /// The number stands in a table that is closed to the reader. The sheet has another one, open to them: they are told of the refusal there,
    /// and the answer doesn't name the closed table.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H01")]
    public async Task An_old_number_in_a_closed_table_is_said_without_naming_the_table()
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (later, laterB) = await AddReaderMonthAsync(s, b).ConfigureAwait(true);
        var open = await AddTableAsync(later, b.SheetDefId).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        var name = await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true);
        await CloseTableAsync(s, name, b.TableDefId).ConfigureAwait(true);
        using var reader = await SignInAsync(app, name).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, MonthRead(s, later, byNumberOfMonth: false)).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, later, laterB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        await LoseAnEditAsync(app, s, from: Input, to: 2 * Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        // Who may read both is told of the first table; so the test is about the right and not about the order of the tables.
        Assert.Equal(b.TableDefId, await TableSaidAsync(app, author, later, b).ConfigureAwait(true));
        Assert.Equal(open, await TableSaidAsync(app, reader, later, b).ConfigureAwait(true));
    }

    /// <summary>The table the month to submit names as out of date; <c>null</c> - nothing is said.</summary>
    private static async Task<int?> TableSaidAsync(EcrApiFactory app, HttpClient client, Scenario s, Reader b)
    {
        var body = await ExpectAsync(app, HttpStatusCode.OK, client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Document.DocumentId}/submission-target?sheetDefId={b.SheetDefId}&periodKey={s.PeriodKey}",
            UriKind.Relative))).ConfigureAwait(false);
        Assert.DoesNotContain(Ecr.Application.Validation.HiddenValidationIssues.SheetTablesParam, body, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(body);
        var month = json.RootElement.GetProperty("periods").EnumerateArray().Single(p => p.GetProperty("periodKey").GetInt32() == s.PeriodKey);
        return month.TryGetProperty("outOfDate", out var mark) && mark.ValueKind == JsonValueKind.Object
            ? mark.GetProperty("tableDefId").GetInt32()
            : null;
    }

    /// <summary>One more table of the sheet, present in the month.</summary>
    private async Task<int> AddTableAsync(Scenario s, int sheetDefId)
    {
        await using var db = s.Builder.CreateContext();
        var table = new TableDef(
            sheetDefId, EcrCode.Create($"TC{Guid.NewGuid():N}"[..10].ToUpperInvariant()), Name("Table C"), 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        db.ColumnDefs.Add(new ColumnDef(table.Id, EcrCode.Create("NOTE"), Name("NOTE"), 1, CellDataType.String));
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("C1"), 1, Name("C1"), RowKind.Item));
        var id = await new BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(new PeriodKey(s.PeriodKey), id, s.Document.DocumentId, table.Id, DateTime.UtcNow));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        return table.Id;
    }

    private static async Task CloseTableAsync(Scenario s, string userName, int tableDefId)
    {
        await using var db = s.Builder.CreateContext();
        var user = await db.Users.Where(u => u.UserName == userName).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var role = await db.RoleAssignments.Where(a => a.UserId == user).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.ResourceGrants.Add(new ResourceGrant(role, ResourceKind.Table, tableDefId, GrantLevel.None, isDeny: true));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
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
