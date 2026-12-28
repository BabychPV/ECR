// tests/Ecr.Api.Tests/CrossSheetFormulaRecalculationTests.ApprovedOther.cs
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

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// F241 with another composition: the approved numbers stand in single cells of a column people type into, one of them reads the other, and the reader is
    /// a sum over that column on the very sheet that holds the input, the first of the document. An edit, a calculation and the submission leave the sum of
    /// the approved numbers; both approved cells get the mark.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F241")]
    public async Task The_sheet_of_the_input_reads_the_sum_of_approved_cells_of_a_typed_column()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var ofHeader = await AddHeaderFieldAsync(s, value: 3m).ConfigureAwait(true);
        var sum = await AddFormulaColumnAsync(s, "SUM_OF_D", 31).ConfigureAwait(true);
        var d = await AddTypedSheetAsync(s).ConfigureAwait(true);
        var a = s with { TableBId = s.Document.TableDefId };
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        var input = $"[{s.SheetA}].[{s.TableA}].[{s.RowKeys[0]}].[{s.InputColumn}]";
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, a, ofHeader.Id, $"[{s.InputColumn}] * HDR.{HeaderField}")).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, s.Out1ColumnId, $"{input} * 2")).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, s.Out2ColumnId, $"{input} * 5")).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, a, sum.Id, $"SUM({d.Place}.[D1:D3].[VAL])")).ConfigureAwait(true);
        foreach (var (row, expression) in new[] { ("D1", $"{input} * 3"), ("D2", $"{d.Place}.[D1].[VAL] + 1") })
        {
            await ExpectAsync(
                    app, HttpStatusCode.OK,
                    client.PutAsJsonAsync(
                        new Uri($"/api/v1/template-versions/{s.VersionId}/tables/{d.TableDefId}/formulas/cell/{row}/{d.ColumnDefId}", UriKind.Relative),
                        new { dialect = "Template", expression }))
                .ConfigureAwait(true);
        }

        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);

        // D1 = 30, D2 = 31, and D3 has no number.
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m)).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, sum.Id, 61m).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var userId = await db.Users.Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            var state = new ApprovalState(s.Document.DocumentId, d.SheetDefId, s.PeriodKey, null);
            state.Submit(userId, DateTime.UtcNow);
            state.Approve(userId, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        // Today: D1 = 60, D2 = 61, the sum 121. Sheet B is open and follows the edit.
        await PatchAsync(app, client, s, (s.RowKeys[0], 20m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 40m, out2: 100m).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, sum.Id, 61m).ConfigureAwait(true);
        Assert.Equal([d.ColumnDefId, d.ColumnDefId], await ApprovedMarksAsync(s).ConfigureAwait(true));

        await RecalculateAsync(app, client, s, sheetDefId: null).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, sum.Id, 61m).ConfigureAwait(true);
        Assert.Equal([d.ColumnDefId, d.ColumnDefId], await ApprovedMarksAsync(s).ConfigureAwait(true));

        // The job of the edit may still be open, and while it is the submission is refused.
        await DocumentRecalculationWait.UntilSettledAsync(app, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(true);
        var (status, body) = await SubmitAsync(client, s, s.Document.SheetDefId).ConfigureAwait(true);
        Assert.True(status == HttpStatusCode.NoContent, $"The submission: {(int)status} {body}\n{app.ErrorsText}");
        await ExpectNumberAsync(app, s, sum.Id, 61m).ConfigureAwait(true);
    }

    /// <summary>Sheet D, the last one: one table of three rows with one column of numbers that people type.</summary>
    private async Task<(int SheetDefId, int TableDefId, int ColumnDefId, string Place)> AddTypedSheetAsync(Scenario s)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        await using var db = s.Builder.CreateContext();
        var sheet = new SheetDef(s.VersionId, EcrCode.Create($"XD{tag}"), Name("Sheet D"), 4);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var table = new TableDef(sheet.Id, EcrCode.Create($"TD{tag}"), Name("Table D"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var column = new ColumnDef(table.Id, EcrCode.Create("VAL"), Name("VAL"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(column);
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 3, CancellationToken.None).ConfigureAwait(false);
        var key = new PeriodKey(s.PeriodKey);
        db.TableInstances.Add(new TableInstance(key, instance, s.Document.DocumentId, table.Id, now));
        for (var i = 1; i <= 3; i++)
        {
            db.RowDefs.Add(new RowDef(table.Id, RowKey.Create($"D{i}"), i, Name($"D{i}"), RowKind.Item));
            db.TableRows.Add(new TableRow(key, row + i - 1, instance, RowKey.Create($"D{i}"), i, now));
        }

        db.DocumentSheets.Add(new DocumentSheet(s.Document.DocumentId, sheet.Id));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (sheet.Id, table.Id, column.Id, $"[{sheet.Code}].[{table.Code}]");
    }
}
