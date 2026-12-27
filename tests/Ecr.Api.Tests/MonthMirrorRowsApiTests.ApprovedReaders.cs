// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.ApprovedReaders.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>R4: a paste of many rows, the group and balance rows of the template, the workbook of an approved month and its import.</summary>
public sealed partial class MonthMirrorLateRowsTests
{
    private const string GroupRow = "GRP";
    private const string BalanceRow = "BAL";

    /// <summary>
    /// A hundred rows are pasted into October while January and November are approved. January holds the rows of the whole year and does
    /// not show them, November does not get them. The group row and the balance row of the template are above the mark of the approval
    /// too (their table was opened later), and they stay on the page: only a row added by a user is late.
    /// </summary>
    /// <remarks>
    /// MUTATIONS: in <c>MirroredRowCreation.BatchesAsync</c> do not leave the approved months out - November has 100 rows; in
    /// <c>LateRowReader.LaterRowsSql</c> drop <c>RowDefId IS NULL</c> - January loses the group and the balance.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Pasted_hundred_rows_stay_out_of_the_approved_months_and_their_group_and_balance_rows_stay_in()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(true);
        await ApproveAsync(s, 11, markIsKnown: true).ConfigureAwait(true);
        await AddTemplateRowsAsync(s, (GroupRow, RowKind.Group), (BalanceRow, RowKind.Balance)).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;

        string[] pasted = [.. Enumerable.Range(1, 100).Select(i => $"PASTE{i.ToString("000", CultureInfo.InvariantCulture)}")];
        await ExpectAsync(app, HttpStatusCode.OK, PatchNewRowsAsync(client, s, Oct, pasted, ("PLAIN", 2m))).ConfigureAwait(true);

        Assert.Equal([(Jan, 100), (Oct, 100)], await PastedRowsAsync(s).ConfigureAwait(true));

        string[] template = [s.RowKey, GroupRow, BalanceRow];
        Assert.Equal(template, await KeysOnScreenAsync(client, s, Jan).ConfigureAwait(true));
        Assert.Equal(template, await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(true));
        Assert.Equal(
            template.Concat(pasted).Order(StringComparer.Ordinal),
            (await KeysOnScreenAsync(client, s, Oct).ConfigureAwait(true)).Order(StringComparer.Ordinal));
    }

    /// <summary>The workbook of the approved month has the rows of its page: neither the row added later nor its value.</summary>
    /// <remarks>MUTATION: in <c>ExcelExporter</c> take the rows and the values as they were read, not those of <c>LateRows.ContentAsync</c> - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Workbook_of_an_approved_first_month_leaves_out_a_row_added_later()
    {
        const decimal later = 4.25m;
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        await ExpectAsync(app, HttpStatusCode.OK, PatchNewRowAsync(client, s, Oct, "LATER", ("PLAIN", later))).ConfigureAwait(true);
        Assert.Contains(Jan, (await LiveRowsAsync(s, "LATER").ConfigureAwait(true)).Select(r => r.Period));

        using var january = await WorkbookAsync(app, s, Jan).ConfigureAwait(true);
        using var october = await WorkbookAsync(app, s, Oct).ConfigureAwait(true);

        Assert.Equal([s.RowKey], TableOf(january).Rows.Select(r => r.RowKey));
        Assert.False(HasNumber(january, later), "the value of the late row is in the workbook of January");
        Assert.Equal([s.RowKey, "LATER"], TableOf(october).Rows.Select(r => r.RowKey));
        Assert.True(HasNumber(october, later), "the value of the row is not in the workbook of October");
    }

    /// <summary>
    /// A workbook made while the row was a row of January. Once January is approved without it, the import names the row as one the
    /// month does not have, and changes nothing; before, the same workbook brings the value.
    /// </summary>
    /// <remarks>MUTATION: in <c>ExcelImporter.PreviewAsync</c> do not call <c>LateRows.LeaveOutAsync</c> - the reason is another one.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Import_into_an_approved_first_month_does_not_know_a_row_added_later()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await AllowImportAsync(s).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        await ExpectAsync(app, HttpStatusCode.OK, PatchNewRowAsync(client, s, Oct, "LATER", ("PLAIN", 4.25m))).ConfigureAwait(true);

        byte[] file;
        using (var book = await WorkbookAsync(app, s, Jan).ConfigureAwait(true))
        {
            var table = TableOf(book);
            book.Worksheet(table.SheetName).Cell(
                table.Rows.Single(r => r.RowKey == "LATER").Number,
                table.Columns.Single(c => c.ColumnDefId == s.ColumnIds["PLAIN"]).Number).Value = 5.5m;
            using var stream = new MemoryStream();
            book.SaveAs(stream);
            file = stream.ToArray();
        }

        var open = await ImportPreviewAsync(app, client, s, file).ConfigureAwait(true);
        Assert.Equal(["LATER"], open.Changed);
        Assert.Empty(open.Rejected);

        // The approval of January knows the rows up to the one before.
        await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(true);
        long? mark = await RowIdAsync(s, "LATER").ConfigureAwait(true) - 1;
        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal(1, await db.ApprovalStates.Where(a => a.DocumentId == s.Doc.DocumentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.ApprovedRowMark, mark)).ConfigureAwait(true));
        }

        var approved = await ImportPreviewAsync(app, client, s, file).ConfigureAwait(true);
        Assert.Empty(approved.Changed);
        Assert.Equal([("LATER", "err.ECR-ROW-0404.importNoRow")], approved.Rejected);
    }

    /// <summary>Rows of the template in every month the table was opened in, with ids above the mark of what is approved already.</summary>
    private async Task AddTemplateRowsAsync(Scenario s, params (string Key, RowKind Kind)[] rows)
    {
        await using var db = s.Builder.CreateContext();
        var definitions = rows.Select((row, i) => new RowDef(
            s.Doc.TableDefId, RowKey.Create(row.Key), i + 2,
            new LocalizedText(new Dictionary<string, string> { ["en"] = row.Key }), row.Kind)).ToList();
        db.RowDefs.AddRange(definitions);
        await db.SaveChangesAsync().ConfigureAwait(false);

        (int Period, long Table)[] tables =
            [(s.ViewPeriod, s.Doc.TableInstanceId), .. s.Others.Select(o => (o.Key, o.Value.TableInstanceId))];
        var id = await new BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableRowSeq", tables.Length * definitions.Count, CancellationToken.None).ConfigureAwait(false);
        foreach (var (period, table) in tables)
        {
            foreach (var definition in definitions)
            {
                db.TableRows.Add(new TableRow(
                    new PeriodKey(period), id++, table, RowKey.Create(definition.RowKeyValue), definition.Ordinal, Now, definition.Id));
            }
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>How many pasted rows each month holds.</summary>
    private static async Task<List<(int Period, int Rows)>> PastedRowsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        long[] tables = [s.Doc.TableInstanceId, .. s.Others.Values.Select(o => o.TableInstanceId)];
        var periods = await db.TableRows.AsNoTracking()
            .Where(r => tables.Contains(r.TableInstanceId) && !r.IsDeleted && r.RowKeyValue.StartsWith("PASTE"))
            .Select(r => r.PeriodKeyValue).ToListAsync().ConfigureAwait(false);
        return [.. periods.GroupBy(p => p).Select(g => (g.Key, g.Count())).OrderBy(g => g.Key)];
    }

    private static async Task AllowImportAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var roleId = await (
                from user in db.Users
                where user.UserName == s.UserName
                join assignment in db.RoleAssignments on user.Id equals assignment.UserId
                select assignment.RoleId)
            .SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(roleId, "Document.Import"));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The workbook of the month, as the export job writes it.</summary>
    private static async Task<XLWorkbook> WorkbookAsync(EcrApiFactory app, Scenario s, int period)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await using var file = await scope.ServiceProvider.GetRequiredService<IExcelExporter>()
            .ExportAsync(s.Doc.DocumentId, new ExcelExportOptions(false, false, "en", period), CancellationToken.None).ConfigureAwait(false);

        // The workbook reads its source again when it is saved, so the source must outlive the export file.
        var copy = new MemoryStream();
        await file.CopyToAsync(copy).ConfigureAwait(false);
        copy.Position = 0;
        return new XLWorkbook(copy);
    }

    private static ExcelTableBlock TableOf(XLWorkbook book)
    {
        var json = string.Concat(book.Worksheet(ExcelWorkbookMap.SheetName).CellsUsed()
            .OrderBy(c => c.Address.RowNumber).Select(c => c.GetString()));
        return Assert.Single(JsonSerializer.Deserialize<ExcelWorkbookMap>(json, JsonSerializerOptions.Web)!.Tables);
    }

    private static bool HasNumber(XLWorkbook book, decimal value)
        => book.Worksheets.SelectMany(w => w.CellsUsed()).Any(c => c.DataType == XLDataType.Number && c.GetValue<decimal>() == value);

    private static async Task<(List<string?> Changed, List<(string? Row, string? Key)> Rejected)> ImportPreviewAsync(
        EcrApiFactory app, HttpClient client, Scenario s, byte[] file)
    {
        using var content = new MultipartFormDataContent();
        using var part = new ByteArrayContent(file);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(part, "file", "book.xlsx");
        var body = await ExpectAsync(app, HttpStatusCode.OK, client.PostAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/import/preview", UriKind.Relative), content)).ConfigureAwait(false);
        using var preview = JsonDocument.Parse(body);
        return (
            [.. preview.RootElement.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("rowKey").GetString())],
            [.. preview.RootElement.GetProperty("rejected").EnumerateArray()
                .Select(r => (r.GetProperty("rowKey").GetString(), r.GetProperty("messageKey").GetString()))]);
    }
}
