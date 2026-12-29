// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.ImportSplit.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-import-split-month: an Excel import does not replace a value divided between permits unless the person marks that very cell.
/// </summary>
/// <remarks>
/// Red before the fix: an empty workbook cell took the parts with it and only the journal knew; one number over a divided cell stopped
/// the whole workbook at the apply, with nothing in the preview.
/// </remarks>
public sealed partial class DocumentPermitHistoryTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-import-split-month")]
    [InlineData("2026-01-31", "2026-01-15", false)]
    [InlineData("2026-01-31", "2026-01-15", true)]
    [InlineData("2026-03-31", "2026-02-15", false)]
    [InlineData("2026-03-31", "2026-02-15", true)]
    [InlineData("2026-12-31", "2026-07-01", false)]
    [InlineData("2026-12-31", "2026-07-01", true)]
    public async Task An_empty_workbook_cell_removes_a_split_only_with_the_mark(string periodEnd, string from, bool header)
    {
        var s = await ArrangeSplitAsync(periodEnd, header).ConfigureAwait(true);
        var other = await TextColumnAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await DivideAsync(app, client, s, from, header, 5.5m, 7.25m).ConfigureAwait(true);

        var preview = await PreviewBookAsync(app, client, s, (s.DataColumnCode, null), (other, "new")).ConfigureAwait(true);

        Assert.Equal([other], preview.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("columnCode").GetString()));
        var split = Assert.Single(preview.GetProperty("splitCells").EnumerateArray());
        Assert.Equal((s.RowKey, s.DataColumnCode), (split.GetProperty("rowKey").GetString(), split.GetProperty("columnCode").GetString()));
        Assert.True(split.GetProperty("canReplace").GetBoolean());
        Assert.Equal(12.75m, DecimalOf(split.GetProperty("oldValue")));
        var parts = split.GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal([5.5m, 7.25m], parts.Select(p => DecimalOf(p.GetProperty("value"))!.Value));
        Assert.Equal(from, parts[1].GetProperty("dayFrom").GetString());
        Assert.Equal(periodEnd, parts[1].GetProperty("dayTo").GetString());
        Assert.All(parts, p => Assert.False(string.IsNullOrWhiteSpace(p.GetProperty("permit").GetString())));

        // Without the mark the rest of the workbook is written and the split stays.
        var plain = await ApplyBookAsync(client, s, preview).ConfigureAwait(true);
        Assert.True(plain.Status == HttpStatusCode.OK, $"{plain.Status}: {plain.Body}\n{app.ErrorsText}");
        Assert.Equal(12.75m, await CellAsync(s).ConfigureAwait(true));
        Assert.Equal(Entered(5.5m, 7.25m), await StoredPartsAsync(s).ConfigureAwait(true));
        Assert.Equal("new", await CellOfAsync(s, other).ConfigureAwait(true));

        // With the mark the cell is cleared with its parts, and the journal keeps what they were.
        preview = await PreviewBookAsync(app, client, s, (s.DataColumnCode, null)).ConfigureAwait(true);
        var marked = await ApplyBookAsync(client, s, preview, s.DataColumnCode).ConfigureAwait(true);
        Assert.True(marked.Status == HttpStatusCode.OK, $"{marked.Status}: {marked.Body}\n{app.ErrorsText}");
        Assert.Null(await CellAsync(s).ConfigureAwait(true));
        Assert.Empty(await StoredPartsAsync(s).ConfigureAwait(true));
        var journal = JsonDocument.Parse(await AuditAsync(s, "Remove", "CellPermitPart").ConfigureAwait(true)).RootElement;
        Assert.Equal([5.5m, 7.25m], journal.GetProperty("parts").EnumerateArray().Select(p => DecimalOf(p.GetProperty("value"))!.Value));
    }

    /// <summary>
    /// Somebody changes the parts after the preview (the total and the row version may stay as they are): 409, and nothing of the
    /// workbook is written.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-import-split-month")]
    public async Task A_split_changed_after_the_preview_refuses_the_whole_workbook()
    {
        var s = await ArrangeSplitAsync("2026-01-31", header: false).ConfigureAwait(true);
        var other = await TextColumnAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await DivideAsync(app, client, s, "2026-01-15", header: false, 5m, null).ConfigureAwait(true);
        var preview = await PreviewBookAsync(app, client, s, (s.DataColumnCode, null), (other, "new")).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.OK, (await SplitAsync(client, s, 6m, null).ConfigureAwait(true)).StatusCode);
        var (status, body) = await ApplyBookAsync(client, s, preview, s.DataColumnCode).ConfigureAwait(true);

        Assert.True(status == HttpStatusCode.Conflict, $"{status}: {body}\n{app.ErrorsText}");
        var conflict = Assert.Single(JsonDocument.Parse(body).RootElement.GetProperty("conflicts").EnumerateArray());
        Assert.Equal(s.DataColumnCode, conflict.GetProperty("columnCode").GetString());
        Assert.Equal([6m, null], conflict.GetProperty("theirParts").EnumerateArray().Select(DecimalOf));
        Assert.Equal(12m, await CellAsync(s).ConfigureAwait(true));
        Assert.Equal("old", await CellOfAsync(s, other).ConfigureAwait(true));
        Assert.Equal(Entered(6m, null), await StoredPartsAsync(s).ConfigureAwait(true));
    }

    /// <summary>The cell was not divided when the person saw the preview and is divided at the apply.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-import-split-month")]
    public async Task A_cell_divided_after_the_preview_is_not_cleared()
    {
        var s = await ArrangeSplitAsync("2026-01-31", header: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);
        var preview = await PreviewBookAsync(app, client, s, (s.DataColumnCode, null)).ConfigureAwait(true);
        Assert.Single(preview.GetProperty("changes").EnumerateArray());

        Assert.Equal(HttpStatusCode.OK, (await SplitAsync(client, s, 5m, null).ConfigureAwait(true)).StatusCode);
        var (status, body) = await ApplyBookAsync(client, s, preview).ConfigureAwait(true);

        Assert.True(status == HttpStatusCode.Conflict, $"{status}: {body}\n{app.ErrorsText}");
        Assert.Single(JsonDocument.Parse(body).RootElement.GetProperty("conflicts").EnumerateArray());
        Assert.Equal(12m, await CellAsync(s).ConfigureAwait(true));
        Assert.Equal(Entered(5m, null), await StoredPartsAsync(s).ConfigureAwait(true));
    }

    /// <summary>One number does not say which permit it belongs to: the cell is named and left alone, the rest is written.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-import-split-month")]
    public async Task One_number_over_a_split_is_named_and_not_written_and_the_rest_is()
    {
        var s = await ArrangeSplitAsync("2026-01-31", header: false).ConfigureAwait(true);
        var other = await TextColumnAsync(s).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            (await db.ColumnDefs.SingleAsync(c => c.Id == s.DataColumnId).ConfigureAwait(true)).Rename(Text("Fuel volume"));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await DivideAsync(app, client, s, "2026-01-15", header: false, 5.5m, 7.25m).ConfigureAwait(true);
        var preview = await PreviewBookAsync(app, client, s, (s.DataColumnCode, 40m), (other, "new")).ConfigureAwait(true);

        var split = Assert.Single(preview.GetProperty("splitCells").EnumerateArray());
        Assert.False(split.GetProperty("canReplace").GetBoolean());
        Assert.Equal(40m, DecimalOf(split.GetProperty("newValue")));

        var forced = await ApplyBookAsync(client, s, preview, s.DataColumnCode).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, forced.Status);
        Assert.Equal(
            "err.ECR-IMP-0422.splitNotReplaceable", JsonDocument.Parse(forced.Body).RootElement.GetProperty("messageKey").GetString());

        // fx-names-in-validation: the refusal calls the column by its name; the code stays a parameter of the answer.
        var refusal = JsonDocument.Parse(forced.Body).RootElement;
        Assert.Contains("the marked cell \"Fuel volume\" cannot", refusal.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(s.DataColumnCode, refusal.GetProperty("columnCode").GetString());
        Assert.Equal("old", await CellOfAsync(s, other).ConfigureAwait(true));

        var plain = await ApplyBookAsync(client, s, preview).ConfigureAwait(true);
        Assert.True(plain.Status == HttpStatusCode.OK, $"{plain.Status}: {plain.Body}\n{app.ErrorsText}");
        Assert.Equal(12.75m, await CellAsync(s).ConfigureAwait(true));
        Assert.Equal(Entered(5.5m, 7.25m), await StoredPartsAsync(s).ConfigureAwait(true));
        Assert.Equal("new", await CellOfAsync(s, other).ConfigureAwait(true));
    }

    /// <summary>
    /// Two permits share the month, but nobody has divided it yet: one number is named with the permits and their days, and it no
    /// longer stops the whole workbook at the apply.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-import-split-month")]
    [InlineData("2026-01-31", "2026-01-15", false)]
    [InlineData("2026-01-31", "2026-01-15", true)]
    [InlineData("2026-03-31", "2026-02-15", false)]
    [InlineData("2026-12-31", "2026-07-01", true)]
    public async Task One_number_for_a_month_two_permits_share_is_named_with_the_permits(string periodEnd, string from, bool header)
    {
        var s = await ArrangeSplitAsync(periodEnd, header).ConfigureAwait(true);
        var other = await TextColumnAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var added = header
            ? await AddHeaderAsync(client, s, s.MidJanId, from).ConfigureAwait(true)
            : await AddRowAsync(client, s, s.MidJanId, from).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);

        var preview = await PreviewBookAsync(app, client, s, (s.DataColumnCode, 40m), (other, "new")).ConfigureAwait(true);

        var split = Assert.Single(preview.GetProperty("splitCells").EnumerateArray());
        Assert.False(split.GetProperty("canReplace").GetBoolean());
        var parts = split.GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal(2, parts.Count);
        Assert.Equal(("2026-01-01", from), (parts[0].GetProperty("dayFrom").GetString(), parts[1].GetProperty("dayFrom").GetString()));
        Assert.Equal(periodEnd, parts[1].GetProperty("dayTo").GetString());
        Assert.All(parts, p => Assert.Equal(JsonValueKind.Null, p.GetProperty("value").ValueKind));
        Assert.All(parts, p => Assert.False(string.IsNullOrWhiteSpace(p.GetProperty("permit").GetString())));

        var (status, body) = await ApplyBookAsync(client, s, preview).ConfigureAwait(true);
        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
        Assert.Equal(12m, await CellAsync(s).ConfigureAwait(true));
        Assert.Equal("new", await CellOfAsync(s, other).ConfigureAwait(true));
    }

    /// <summary>
    /// The row changed after the export: the mark «overwrite the row» is about its ordinary values, it does not take a split with it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-import-split-month")]
    public async Task The_mark_of_a_row_changed_after_the_export_does_not_take_a_split_with_it()
    {
        var s = await ArrangeSplitAsync("2026-01-31", header: false).ConfigureAwait(true);
        var other = await TextColumnAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var exported = await RowVersionAsync(s).ConfigureAwait(true);
        await DivideAsync(app, client, s, "2026-01-15", header: false, 5.5m, 7.25m).ConfigureAwait(true);
        var preview = await PreviewBookAsync(app, client, s, exported, (s.DataColumnCode, null), (other, "new")).ConfigureAwait(true);

        Assert.Equal([other], preview.GetProperty("overwritable").EnumerateArray().Select(c => c.GetProperty("columnCode").GetString()));
        Assert.Equal([other], preview.GetProperty("rejected").EnumerateArray().Select(c => c.GetProperty("columnCode").GetString()));
        Assert.Single(preview.GetProperty("splitCells").EnumerateArray());

        var row = await ApplyBookAsync(client, s, preview, columnCode: null, markRow: true).ConfigureAwait(true);
        Assert.True(row.Status == HttpStatusCode.OK, $"{row.Status}: {row.Body}\n{app.ErrorsText}");
        Assert.Equal("new", await CellOfAsync(s, other).ConfigureAwait(true));
        Assert.Equal(12.75m, await CellAsync(s).ConfigureAwait(true));
        Assert.Equal(Entered(5.5m, 7.25m), await StoredPartsAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// The permit history hides a row whose permit column the reader may not see; uploading a workbook must not show it either.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-import-split-month")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Who_may_not_see_the_permit_column_learns_only_that_the_cell_is_divided(bool cleared)
    {
        var s = await ArrangeSplitAsync("2026-01-31", header: false).ConfigureAwait(true);
        var other = await TextColumnAsync(s).ConfigureAwait(true);
        using (var before = new EcrApiFactory(sql))
        using (var full = await SignedInAsync(before, s.UserName).ConfigureAwait(true))
        {
            await DivideAsync(before, full, s, "2026-01-15", header: false, 5.5m, 7.25m).ConfigureAwait(true);
        }

        await HidePermitColumnAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var preview = await PreviewBookAsync(app, client, s, (s.DataColumnCode, cleared ? null : 40), (other, "new")).ConfigureAwait(true);

        var split = Assert.Single(preview.GetProperty("splitCells").EnumerateArray());
        Assert.Equal(s.DataColumnCode, split.GetProperty("columnCode").GetString());
        Assert.True(split.GetProperty("partsHidden").GetBoolean());
        Assert.False(split.GetProperty("canReplace").GetBoolean());
        Assert.Empty(split.GetProperty("parts").EnumerateArray());

        // A mark sent by hand is refused, without it the rest is written and the split stays.
        var marked = await ApplyBookAsync(client, s, preview, s.DataColumnCode).ConfigureAwait(true);
        Assert.True(marked.Status == HttpStatusCode.UnprocessableEntity, $"{marked.Status}: {marked.Body}\n{app.ErrorsText}");
        var plain = await ApplyBookAsync(client, s, preview).ConfigureAwait(true);
        Assert.True(plain.Status == HttpStatusCode.OK, $"{plain.Status}: {plain.Body}\n{app.ErrorsText}");
        Assert.Equal("new", await CellOfAsync(s, other).ConfigureAwait(true));
        Assert.Equal(Entered(5.5m, 7.25m), await StoredPartsAsync(s).ConfigureAwait(true));
    }

    private async Task HidePermitColumnAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var table = await db.ColumnDefs.Where(c => c.Id == s.DataColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var permit = (await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == table).ToListAsync().ConfigureAwait(false))
            .Single(c => c.Code.ToString() == s.PermitColumnCode);
        var role = await db.RoleAssignments.Where(a => a.UserId == s.UserId).Select(a => a.RoleId).FirstAsync().ConfigureAwait(false);
        db.ResourceGrants.Add(new Domain.Entities.Security.ResourceGrant(role, ResourceKind.Column, permit.Id, GrantLevel.Read, isDeny: true));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<Scenario> ArrangeSplitAsync(string periodEnd, bool header)
    {
        var s = await ArrangeAsync(rowBase: header ? null : "year").ConfigureAwait(false);
        await SetPeriodEndAsync(s, periodEnd).ConfigureAwait(false);
        return s;
    }

    private async Task DivideAsync(
        EcrApiFactory app, HttpClient client, Scenario s, string from, bool header, decimal? a, decimal? b)
    {
        using var added = header
            ? await AddHeaderAsync(client, s, s.MidJanId, from).ConfigureAwait(false)
            : await AddRowAsync(client, s, s.MidJanId, from).ConfigureAwait(false);
        Assert.True(
            added.StatusCode == HttpStatusCode.OK, $"{await added.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
        using var split = await SplitAsync(client, s, a, b).ConfigureAwait(false);
        Assert.True(
            split.StatusCode == HttpStatusCode.OK, $"{await split.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    private Task<JsonElement> PreviewBookAsync(
        EcrApiFactory app, HttpClient client, Scenario s, params (string Code, object? Value)[] cells)
        => PreviewBookAsync(app, client, s, null, cells);

    /// <summary>Previews a workbook with the given cells of the scenario's row; <c>null</c> — the cell is empty in the workbook.</summary>
    private Task<JsonElement> PreviewBookAsync(
        EcrApiFactory app, HttpClient client, Scenario s, string? exportedVersion, params (string Code, object? Value)[] cells)
        => PreviewBookAsync(app, client, (s.DocumentId, s.TableInstanceId, 202601, s.RowKey), exportedVersion, cells);

    private async Task<JsonElement> PreviewBookAsync(
        EcrApiFactory app, HttpClient client, (long DocumentId, long TableInstanceId, int Period, string RowKey) s, string? exportedVersion,
        (string Code, object? Value)[] cells)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var tableDefId = await db.TableInstances.AsNoTracking()
            .Where(i => i.Id == s.TableInstanceId).Select(i => i.TableDefId).SingleAsync().ConfigureAwait(false);
        var templateVersionId = await db.TableDefs.AsNoTracking().Where(t => t.Id == tableDefId)
            .Join(db.SheetDefs, t => t.SheetDefId, sh => sh.Id, (_, sh) => sh.TemplateVersionId)
            .SingleAsync().ConfigureAwait(false);
        var ids = (await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == tableDefId).ToListAsync().ConfigureAwait(false))
            .ToDictionary(c => c.Code.ToString(), c => c.Id, StringComparer.Ordinal);

        using var workbook = new XLWorkbook();
        var main = workbook.Worksheets.Add("MAIN");
        for (var i = 0; i < cells.Length; i++)
        {
            if (cells[i].Value is { } value)
            {
                main.Cell(2, i + 1).Value = XLCellValue.FromObject(value, CultureInfo.InvariantCulture);
            }
        }

        var block = new ExcelTableBlock(
            s.TableInstanceId, tableDefId, "MAIN_FILE", "MAIN", HeaderRow: 1,
            Columns: [.. cells.Select((c, i) => new ExcelColumnRef(ids[c.Code], c.Code, i + 1, false, null))],
            Rows: [new ExcelRowRef(s.RowKey, 2, Version: exportedVersion)]);
        workbook.Worksheets.Add(ExcelWorkbookMap.SheetName).Cell(1, 1).Value =
            JsonSerializer.Serialize(new ExcelWorkbookMap(s.DocumentId, s.Period, templateVersionId, [block]), MapJson);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        using var content = new MultipartFormDataContent();
        using var file = new ByteArrayContent(stream.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(file, "file", "book.xlsx");
        using var response = await client.PostAsync(
            new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/import/preview", UriKind.Relative), content)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"preview: {response.StatusCode}\n{body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>Applies a preview; <paramref name="columnCode"/> — the divided cell the person marked.</summary>
    private static async Task<(HttpStatusCode Status, string Body)> ApplyBookAsync(
        HttpClient client, Scenario s, JsonElement preview, string? columnCode = null, bool markRow = false)
    {
        var tableCode = markRow
            ? preview.GetProperty("overwritable")[0].GetProperty("tableCode").GetString()
            : columnCode is null ? null : preview.GetProperty("splitCells")[0].GetProperty("tableCode").GetString();
        using var applied = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/import/apply", UriKind.Relative),
            new
            {
                previewToken = preview.GetProperty("previewToken").GetString(),
                overwriteRows = tableCode is null
                    ? null
                    : new[] { new { tableCode, rowKey = s.RowKey, tableInstanceId = s.TableInstanceId, columnCode } },
            }).ConfigureAwait(false);
        return (applied.StatusCode, await applied.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>A text column of the same table: text is never divided, so it shows that the rest of the workbook goes in.</summary>
    private async Task<string> TextColumnAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var table = await db.ColumnDefs.Where(c => c.Id == s.DataColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var column = new ColumnDef(
            table, EcrCode.Create($"T{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"), Text("Note"), 30, CellDataType.String);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.CellValues.Add(new CellValue(
            new CellAddress(new PeriodKey(202601), s.RowId, column.Id), table, new CellValueData { ValueString = "old" }));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return column.Code.ToString();
    }

    private async Task<string?> CellOfAsync(Scenario s, string columnCode)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var tableDefId = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.Id == s.DataColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == tableDefId).ToListAsync().ConfigureAwait(false);
        var columnId = columns.Single(c => c.Code.ToString() == columnCode).Id;
        return await db.CellValues.AsNoTracking()
            .Where(c => c.TableRowId == s.RowId && c.ColumnDefId == columnId)
            .Select(c => c.ValueString).SingleOrDefaultAsync().ConfigureAwait(false);
    }
}
