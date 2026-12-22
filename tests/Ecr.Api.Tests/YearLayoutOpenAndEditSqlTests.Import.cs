// tests/Ecr.Api.Tests/YearLayoutOpenAndEditSqlTests.Import.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A workbook does not silently put its value over one that somebody saved after the export or after the preview, whatever
/// month's row the cell is kept in.
/// </summary>
public sealed partial class YearLayoutOpenAndEditSqlTests
{
    /// <summary>Both changed the cell since the export: the preview shows both values and the person decides.</summary>
    [Theory]
    [InlineData(Shape.Year, "M11", Jan, Nov, false)]
    [InlineData(Shape.Year, "M11", Jan, Nov, true)]
    [InlineData(Shape.Year, "Shared", Nov, Jan, true)]
    [InlineData(Shape.Monthly, "M11", Jan, Nov, false)]
    [InlineData(Shape.Monthly, "M11", Jan, Dec, true)]
    [InlineData(Shape.Monthly, "Shared", Nov, Jan, false)]
    [InlineData(Shape.Monthly, "Shared", Nov, Dec, true)]
    [InlineData(Shape.Monthly, "M11", Nov, Jan, false)]
    [InlineData(Shape.YearOneInstance, "Shared", Nov, Jan, false)]
    [InlineData(Shape.YearOneInstance, "Shared", Nov, Dec, true)]
    public async Task Import_shows_a_cell_changed_since_the_export_as_a_conflict(
        Shape shape, string column, int bookView, int otherView, bool overwrite)
    {
        var s = await ArrangeImportAsync(shape).ConfigureAwait(true);
        try
        {
            using var app = Boot(shape);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            using var book = await ExportAsync(app, s, bookView).ConfigureAwait(true);
            await SaveFromAsync(client, s, otherView, column, "50").ConfigureAwait(true);
            BookCell(book, s, column).Value = 60;

            var preview = await PreviewAsync(client, app, s, book).ConfigureAwait(true);

            Assert.Empty(preview.GetProperty("changes").EnumerateArray());
            Assert.Equal(
                "err.ECR-CELL-0409.importRowChangedSinceExport",
                Assert.Single(preview.GetProperty("rejected").EnumerateArray()).GetProperty("messageKey").GetString());
            var shown = Assert.Single(preview.GetProperty("overwritable").EnumerateArray());
            Assert.Equal((s.Codes[column], 50m, 60m), (shown.GetProperty("columnCode").GetString(), Dec1(shown, "oldValue"), Dec1(shown, "newValue")));

            var applied = await ApplyAsync(client, s, preview, overwrite ? shown : null).ConfigureAwait(true);
            Assert.True(applied.Status == HttpStatusCode.OK, $"{applied.Status}\n{applied.Body}\n{app.ErrorsText}");
            Assert.Equal(overwrite ? 60m : 50m, await StoredInRowAsync(s, s.RowKey, column).ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The person did not touch the cell in the workbook: the newer value stays, his other cells are imported.</summary>
    [Theory]
    [InlineData(Shape.Year, "M11", Jan, Nov)]
    [InlineData(Shape.Year, "Shared", Nov, Jan)]
    [InlineData(Shape.Monthly, "M11", Jan, Dec)]
    [InlineData(Shape.Monthly, "Shared", Nov, Jan)]
    [InlineData(Shape.YearOneInstance, "Shared", Nov, Jan)]
    [InlineData(Shape.YearOneInstance, "Shared", Nov, Dec)]
    public async Task Import_leaves_a_newer_value_alone_when_the_workbook_was_not_edited_there(
        Shape shape, string column, int bookView, int otherView)
    {
        var s = await ArrangeImportAsync(shape).ConfigureAwait(true);
        try
        {
            using var app = Boot(shape);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            using var book = await ExportAsync(app, s, bookView).ConfigureAwait(true);
            await SaveFromAsync(client, s, otherView, column, "50").ConfigureAwait(true);
            BookCell(book, s, "M12").Value = 12;

            var preview = await PreviewAsync(client, app, s, book).ConfigureAwait(true);
            Assert.Equal(
                s.Codes["M12"],
                Assert.Single(preview.GetProperty("changes").EnumerateArray()).GetProperty("columnCode").GetString());
            Assert.Empty(preview.GetProperty("rejected").EnumerateArray());

            var applied = await ApplyAsync(client, s, preview).ConfigureAwait(true);
            Assert.True(applied.Status == HttpStatusCode.OK, $"{applied.Status}\n{applied.Body}\n{app.ErrorsText}");
            Assert.Equal(50m, await StoredInRowAsync(s, s.RowKey, column).ConfigureAwait(true));
            Assert.Equal(12m, await StoredInRowAsync(s, s.RowKey, "M12").ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>Changed between the preview and the apply: the whole workbook is refused, the cell and both values are named.</summary>
    [Theory]
    [InlineData(Shape.Year, "M11", Jan, Nov, false)]
    [InlineData(Shape.Year, "Shared", Nov, Jan, false)]
    [InlineData(Shape.Monthly, "M11", Jan, Dec, false)]
    [InlineData(Shape.Monthly, "Shared", Nov, Jan, false)]
    [InlineData(Shape.Year, "M11", Jan, Nov, true)]
    [InlineData(Shape.YearOneInstance, "Shared", Nov, Jan, false)]
    public async Task Import_refuses_a_cell_changed_since_the_preview(
        Shape shape, string column, int bookView, int otherView, bool agreedToOverwrite)
    {
        var s = await ArrangeImportAsync(shape).ConfigureAwait(true);
        try
        {
            using var app = Boot(shape);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            using var book = await ExportAsync(app, s, bookView).ConfigureAwait(true);
            if (agreedToOverwrite)
            {
                await SaveFromAsync(client, s, otherView, column, "40").ConfigureAwait(true);
            }

            BookCell(book, s, column).Value = 60;
            BookCell(book, s, "M12").Value = 12;
            var preview = await PreviewAsync(client, app, s, book).ConfigureAwait(true);
            await SaveFromAsync(client, s, otherView, column, "50").ConfigureAwait(true);

            var applied = await ApplyAsync(
                client, s, preview, agreedToOverwrite ? preview.GetProperty("overwritable")[0] : null).ConfigureAwait(true);

            Assert.True(applied.Status == HttpStatusCode.Conflict, $"{applied.Status}\n{applied.Body}");
            var conflict = Assert.Single(FindConflicts(JsonDocument.Parse(applied.Body).RootElement).EnumerateArray());
            Assert.Equal(
                (s.Codes[column], 60m, 50m), (conflict.GetProperty("columnCode").GetString(), Dec1(conflict, "yourValue"), Dec1(conflict, "theirValue")));
            Assert.Equal(50m, await StoredInRowAsync(s, s.RowKey, column).ConfigureAwait(true));
            Assert.Null(await StoredInRowAsync(s, s.RowKey, "M12").ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A workbook exported before the stored values were noted in it is compared with the value at the preview, and the
    /// preview says once that later changes cannot be recognised; what was not edited there still loses nothing.
    /// </summary>
    [Fact]
    public async Task Import_of_an_older_workbook_says_so_and_replaces_only_the_value_the_preview_showed()
    {
        var s = await ArrangeImportAsync(Shape.Year).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            using var book = await ExportAsync(app, s, Jan).ConfigureAwait(true);
            WithoutStoredValues(book);
            await SaveFromAsync(client, s, Nov, "M11", "50").ConfigureAwait(true);
            var untouched = await PreviewAsync(client, app, s, book).ConfigureAwait(true);
            Assert.Empty(untouched.GetProperty("changes").EnumerateArray());
            Assert.Empty(Warnings(untouched));
            await SaveFromAsync(client, s, Dec, "M12", "70").ConfigureAwait(true);
            BookCell(book, s, "M11").Value = 60;

            var preview = await PreviewAsync(client, app, s, book).ConfigureAwait(true);
            Assert.Equal(["import.otherPeriodsNotCompared"], Warnings(preview));
            var change = Assert.Single(preview.GetProperty("changes").EnumerateArray());
            Assert.Equal((50m, 60m), (Dec1(change, "oldValue"), Dec1(change, "newValue")));

            Assert.Equal(HttpStatusCode.OK, (await ApplyAsync(client, s, preview).ConfigureAwait(true)).Status);
            Assert.Equal(60m, await StoredInRowAsync(s, s.RowKey, "M11").ConfigureAwait(true));
            Assert.Equal(70m, await StoredInRowAsync(s, s.RowKey, "M12").ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Nobody else has touched anything: a value of every type is replaced without a conflict, through a month that does not
    /// own the cell. The value goes export - workbook - preview - saved plan - write and must stay itself on the way.
    /// </summary>
    [Fact]
    public async Task Import_replaces_a_value_of_every_type_when_nobody_changed_it()
    {
        var s = await ArrangeImportAsync(Shape.Year, typed: true).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            foreach (var (column, value) in new (string, object)[]
                     {
                         ("Shared", "0.1000000000000001"), ("Text", "0012"), ("Date", "2026-09-15"), ("Lookup", s.Ids["Entry1"]), ("Bool", true),
                     })
            {
                await SaveFromAsync(client, s, Dec, column, value).ConfigureAwait(true);
            }

            using var book = await ExportAsync(app, s, Nov).ConfigureAwait(true);
            BookCell(book, s, "Shared").Value = 0.5;
            BookCell(book, s, "Text").Value = "new";
            BookCell(book, s, "Date").Value = new DateTime(2026, 9, 16, 0, 0, 0, DateTimeKind.Unspecified);
            BookCell(book, s, "Lookup").Value = "E2";
            BookCell(book, s, "Bool").Value = false;

            var preview = await PreviewAsync(client, app, s, book).ConfigureAwait(true);
            Assert.Equal("[]", preview.GetProperty("rejected").GetRawText());
            Assert.Equal(5, preview.GetProperty("changes").GetArrayLength());

            var applied = await ApplyAsync(client, s, preview).ConfigureAwait(true);
            Assert.True(applied.Status == HttpStatusCode.OK, $"{applied.Status}\n{applied.Body}\n{app.ErrorsText}");
            var row = (await OpenAsync(client, s, Jan).ConfigureAwait(true))[s.RowKey];
            Assert.Equal(0.5m, Number(row.GetProperty("cells"), s.Codes["Shared"]));
            Assert.Equal("new", Seen(row, s.Codes["Text"])?.GetString());
            Assert.StartsWith("2026-09-16", Seen(row, s.Codes["Date"])?.GetString(), StringComparison.Ordinal);
            Assert.Equal(s.Ids["Entry2"], Number(row.GetProperty("cells"), s.Codes["Lookup"]));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>AC-D: an import and a save of one cell at the same moment: exactly one of them wins.</summary>
    [Fact]
    public async Task Of_an_import_and_a_save_at_the_same_moment_exactly_one_wins()
    {
        var s = await ArrangeImportAsync(Shape.Year).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var importer = await SignInAsync(app, s).ConfigureAwait(true);
            using var editor = await SignInAsync(app, s).ConfigureAwait(true);
            var december = await InstanceAsync(s, Dec).ConfigureAwait(true);
            for (var round = 1; round <= Rounds; round++)
            {
                using var book = await ExportAsync(app, s, Jan).ConfigureAwait(true);
                BookCell(book, s, "M11").Value = 5000 + round;
                var preview = await PreviewAsync(importer, app, s, book).ConfigureAwait(true);
                var row = await RowAsync(editor, app, s, december).ConfigureAwait(true);

                var answers = await TogetherAsync(
                    () => ApplyRequest(importer, s, preview, null),
                    () => PatchAsync(editor, s, december, Dec, row, ("M11", 6000m + round))).ConfigureAwait(true);

                var statuses = $"round {round}: {answers[0].Status}, {answers[1].Status}\n{answers[0].Body}\n{answers[1].Body}\n{app.ErrorsText}";
                Assert.True(answers.Count(a => a.Status == HttpStatusCode.OK) == 1, statuses);
                Assert.True(answers.Count(a => a.Status == HttpStatusCode.Conflict) == 1, statuses);
                Assert.Equal(
                    (answers[0].Status == HttpStatusCode.OK ? 5000m : 6000m) + round,
                    await StoredInRowAsync(s, s.RowKey, "M11").ConfigureAwait(true));
            }

            Assert.DoesNotContain(app.ServerErrors, e => e.Contains("deadlock", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>AC-P: the check costs an import no command of its own: the values are read by the command that locks the rows.</summary>
    [Fact]
    public async Task The_check_adds_no_command_to_an_import()
    {
        var s = await ArrangeImportAsync(Shape.Year).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            List<Command> preview = [];
            List<Command> apply = [];
            for (var round = 1; round <= 3; round++)
            {
                using var book = await ExportAsync(app, s, Jan).ConfigureAwait(true);
                BookCell(book, s, "M11").Value = 60 + round;
                JsonElement shown = default;
                preview = await RecordAsync(async () => shown = await PreviewAsync(client, app, s, book).ConfigureAwait(false)).ConfigureAwait(true);
                apply = await RecordAsync(async () =>
                {
                    var applied = await ApplyAsync(client, s, shown).ConfigureAwait(false);
                    Assert.True(applied.Status == HttpStatusCode.OK, applied.Body);
                }).ConfigureAwait(true);
            }

            output.WriteLine($"Commands: preview {preview.Count}, apply {apply.Count}.");
            Assert.Single(apply, c => c.Text.Contains("INTO @touched", StringComparison.Ordinal)
                                      && c.Text.Contains("FROM doc.CellValue", StringComparison.Ordinal));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private static decimal Dec1(JsonElement item, string property)
        => decimal.Parse(item.GetProperty(property).ToString(), CultureInfo.InvariantCulture);

    private async Task<Scenario> ArrangeImportAsync(Shape shape, bool typed = false)
    {
        var s = await ArrangeAsync(shape, calculated: false, MethodologyEngine.Script, typed).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        var roleId = await (
                from user in db.Users
                where user.UserName == s.UserName
                join assignment in db.RoleAssignments on user.Id equals assignment.UserId
                select assignment.RoleId)
            .SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(roleId, "Document.Import"));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return s;
    }

    /// <summary>The workbook of the month, exactly as the export job writes it.</summary>
    private static async Task<XLWorkbook> ExportAsync(EcrApiFactory app, Scenario s, int view)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await using var file = await scope.ServiceProvider.GetRequiredService<IExcelExporter>()
            .ExportAsync(s.Doc.DocumentId, new ExcelExportOptions(false, false, "en", view), CancellationToken.None).ConfigureAwait(false);

        // The workbook reads its source again when it is saved, so the source must outlive the export file.
        var copy = new MemoryStream();
        await file.CopyToAsync(copy).ConfigureAwait(false);
        copy.Position = 0;
        return new XLWorkbook(copy);
    }

    private static IXLCell BookCell(XLWorkbook book, Scenario s, string column)
    {
        var map = JsonSerializer.Deserialize<ExcelWorkbookMap>(MapJson(book), JsonSerializerOptions.Web)!;
        var table = Assert.Single(map.Tables);
        return book.Worksheet(table.SheetName).Cell(
            table.Rows.Single(r => r.RowKey == s.RowKey).Number, table.Columns.Single(c => c.ColumnDefId == s.Ids[column]).Number);
    }

    private static string MapJson(XLWorkbook book)
        => string.Concat(book.Worksheet(ExcelWorkbookMap.SheetName).CellsUsed()
            .OrderBy(c => c.Address.RowNumber).Select(c => c.GetString()));

    private static void WithoutStoredValues(XLWorkbook book)
    {
        var json = Regex.Replace(MapJson(book), ",\"(stored\":\"[^\"]*\"|otherPeriod\":true)", string.Empty);
        var sheet = book.Worksheet(ExcelWorkbookMap.SheetName);
        sheet.Clear();
        foreach (var (part, index) in json.Chunk(ExcelWorkbookMap.ChunkSize).Select((c, i) => (new string(c), i)))
        {
            sheet.Cell(index + 1, 1).Value = part;
        }
    }

    private static string[] Warnings(JsonElement preview)
        => preview.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array
            ? [.. warnings.EnumerateArray().Select(w => w.GetString()!)]
            : [];

    /// <summary>Somebody else opens the month and saves the cell of the same row.</summary>
    private static async Task SaveFromAsync(HttpClient client, Scenario s, int view, string column, object value)
    {
        var row = (await OpenAsync(client, s, view).ConfigureAwait(false))[s.RowKey];
        var saved = await SaveAsync(client, s, view, (row, column, value)).ConfigureAwait(false);
        Assert.True(saved.Status == HttpStatusCode.OK, $"{column}: {saved.Body}");
    }

    private static async Task<JsonElement> PreviewAsync(HttpClient client, EcrApiFactory app, Scenario s, XLWorkbook book)
    {
        // Not disposed: after a save the workbook reads this stream when it is saved again.
        var stream = new MemoryStream();
        book.SaveAs(stream);
        using var content = new MultipartFormDataContent();
        using var file = new ByteArrayContent(stream.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(file, "file", "book.xlsx");
        using var response = await client.PostAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/import/preview", UriKind.Relative), content).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}\n{body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static Task<HttpResponseMessage> ApplyRequest(HttpClient client, Scenario s, JsonElement preview, JsonElement? overwrite)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/import/apply", UriKind.Relative),
            new
            {
                previewToken = preview.GetProperty("previewToken").GetString(),
                overwriteRows = overwrite is { } row
                    ? new[]
                    {
                        new
                        {
                            tableCode = row.GetProperty("tableCode").GetString(),
                            rowKey = row.GetProperty("rowKey").GetString(),
                            tableInstanceId = row.GetProperty("tableInstanceId").GetInt64(),
                        },
                    }
                    : null,
            });

    private static async Task<(HttpStatusCode Status, string Body)> ApplyAsync(
        HttpClient client, Scenario s, JsonElement preview, JsonElement? overwrite = null)
    {
        using var response = await ApplyRequest(client, s, preview, overwrite).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }
}
