// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.ApprovedReader.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The registry has two readers: sheet A, which sheet B reads, and sheet D, which is approved. After a change of the registry no recalculation
/// calculates D, so the month is marked for ever. What A and B hold decides whether B may be submitted, not that mark.
/// </summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    private const string StaleRefusal = "ECR-SUB-4221";

    /// <summary>The recalculation the refusal asks for is enough, although an approved sheet reads the same registry.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task An_approved_reader_of_the_registry_does_not_hold_the_other_sheets()
    {
        var (s, b, d) = await ArrangeTwoReadersAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        await ChangeAfterApprovalOfAsync(app, author, s, b, d).ConfigureAwait(true);

        // Not calculated since the change: refused, and that is right.
        var refused = await ExpectAsync(app, HttpStatusCode.UnprocessableEntity, SubmitAsync(submitter, s, b.SheetDefId)).ConfigureAwait(true);
        Assert.Contains(StaleRefusal, refused, StringComparison.Ordinal);

        await RecalculateAsync(app, author, s).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithTwoEntries).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.True((await FreshnessAsync(s).ConfigureAwait(true)).Stale, "precondition: the approved sheet keeps the month marked");
        var check = await CheckAsync(app, author, s).ConfigureAwait(true);

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, b.SheetDefId)).ConfigureAwait(true);
        Assert.Equal(OutWithTwoEntries, await OutAsync(s, b).ConfigureAwait(true));
        Assert.DoesNotContain(StaleRefusal, check, StringComparison.Ordinal);
        _ = await ExpectAsync(app, HttpStatusCode.NoContent, ApproveAsync(approver, s, b, confirmed: null)).ConfigureAwait(true);
    }

    /// <summary>A recalculation of the reader only starts after the change too, but leaves the number it reads old: still refused.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task A_recalculation_of_the_reader_only_does_not_make_the_number_it_reads_new()
    {
        var (s, b, d) = await ArrangeTwoReadersAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await ChangeAfterApprovalOfAsync(app, author, s, b, d).ConfigureAwait(true);

        await RecalculateAsync(app, author, s, b.SheetDefId).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.Equal(OutWithOneEntry, await OutAsync(s, b).ConfigureAwait(true));

        var refused = await ExpectAsync(app, HttpStatusCode.UnprocessableEntity, SubmitAsync(submitter, s, b.SheetDefId)).ConfigureAwait(true);
        Assert.Contains(StaleRefusal, refused, StringComparison.Ordinal);
        Assert.Contains(StaleRefusal, await CheckAsync(app, author, s).ConfigureAwait(true), StringComparison.Ordinal);
    }

    private async Task<(Scenario Month, Reader B, Reader D)> ArrangeTwoReadersAsync()
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(false);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(false);
        return (s, b, await AddRegistrySheetAsync(s).ConfigureAwait(false));
    }

    /// <summary>The month is calculated, D is approved, then the registry gets its second entry.</summary>
    private static async Task ChangeAfterApprovalOfAsync(EcrApiFactory app, HttpClient author, Scenario s, Reader b, Reader d)
    {
        _ = await ExpectAsync(
                app, HttpStatusCode.OK,
                author.PutAsJsonAsync(
                    new Uri(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"/api/v1/template-versions/{s.Document.TemplateVersionId}/tables/{d.TableDefId}/formulas/column/{d.OutColumnId}"),
                        UriKind.Relative),
                    new { dialect = "Template", expression = $"REGCOUNT('{s.RegistryCode}', 1 = 1) * 3" }))
            .ConfigureAwait(false);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(false);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(false);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(false);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(false);
        await RecalculateAsync(app, author, s).ConfigureAwait(false);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(false);
        await using (var db = s.Builder.CreateContext())
        {
            var userId = await db.Users.Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
            var state = new ApprovalState(s.Document.DocumentId, d.SheetDefId, s.PeriodKey);
            state.Submit(userId, DateTime.UtcNow);
            state.Approve(userId, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            _ = await db.SaveChangesAsync().ConfigureAwait(false);
        }

        Assert.False((await FreshnessAsync(s).ConfigureAwait(false)).Stale, "precondition: nothing has changed since the recalculation");
        await AddEntryAsync(s, "E2").ConfigureAwait(false);
        await ChangeRegistryAsync(s).ConfigureAwait(false);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(false);
    }

    /// <summary>What the button "Check" answers, and what Issues shows after it.</summary>
    private static async Task<string> CheckAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        var check = await ExpectAsync(
            app, HttpStatusCode.OK,
            client.PostAsJsonAsync(
                new Uri(string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.Document.DocumentId}/validate"), UriKind.Relative),
                new { periodKey = s.PeriodKey })).ConfigureAwait(false);
        var issues = await ExpectAsync(
            app, HttpStatusCode.OK,
            client.GetAsync(new Uri(
                string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.Document.DocumentId}/validation?periodKey={s.PeriodKey}"),
                UriKind.Relative))).ConfigureAwait(false);
        return $"{check}\n{issues}";
    }

    /// <summary>Sheet D: one table, one row, one formula column that reads the registry itself.</summary>
    private async Task<Reader> AddRegistrySheetAsync(Scenario s)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        await using var db = s.Builder.CreateContext();
        var sheet = new SheetDef(s.Document.TemplateVersionId, EcrCode.Create($"XD{tag}"), Name("Sheet D"), 3);
        db.SheetDefs.Add(sheet);
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        var table = new TableDef(
            sheet.Id, EcrCode.Create($"TD{tag}"), Name("Table D"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        var column = new ColumnDef(table.Id, EcrCode.Create("OUT"), Name("OUT"), 1, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("D1"), 1, Name("D1"), RowKind.Item));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var key = new PeriodKey(s.PeriodKey);
        db.TableInstances.Add(new TableInstance(key, instanceId, s.Document.DocumentId, table.Id, now));
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create("D1"), 1, now));
        db.DocumentSheets.Add(new DocumentSheet(s.Document.DocumentId, sheet.Id));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        return new Reader(sheet.Id, table.Id, column.Id, rowId);
    }
}
