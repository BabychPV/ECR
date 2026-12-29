// tests/Ecr.Api.Tests/FileNumbersApiTests.Blanks.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>A blank cell of a column with a default (02b §6.3, D-491): cleared is "not filled in", left empty on purpose is empty.</content>
public sealed partial class FileNumbersApiTests
{
    private const string Default = "DEF", Typed = "typed";

    /// <summary>
    /// Clearing in the grid, only spaces, a blank and a cell of spaces in Excel all erase the cell: the default is back in the grid, in
    /// the calculation and in the files. Only <c>isEmpty</c> leaves the cell empty, and then it is empty in all of them. The report view
    /// holds what is stored: none of these cells.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_blank_cell_of_a_column_with_a_default_is_the_same_everywhere(bool year)
    {
        var s = await ArrangeAsync(year).ConfigureAwait(true);
        var column = await AddTextColumnAsync(s).ConfigureAwait(true);
        var (cleared, spaces, empty, blankInFile, spacesInFile) = (s.RowKeys[0], s.RowKeys[1], s.RowKeys[3], s.RowKeys[4], s.RowKeys[5]);
        string[] rows = [cleared, spaces, empty, blankInFile, spacesInFile];
        var user = await UserAsync(s.Doc).ConfigureAwait(true);
        using var app = WithoutRecalculation();
        using var client = await SignInAsync(app, user).ConfigureAwait(true);

        await PatchAsync(app, client, s, column, seen: null, [.. rows.Select(r => (r, (string?)Typed, false))]).ConfigureAwait(true);
        var typed = await GridAsync(app, client, s).ConfigureAwait(true);
        Assert.All(rows, r => Assert.Equal(Typed, typed[(r, column)]));
        Assert.Equal(rows.Order(StringComparer.Ordinal), await ReportedAsync(s, column).ConfigureAwait(true));

        await PatchAsync(app, client, s, column, Typed, [(cleared, null, false), (spaces, "   ", false), (empty, null, true)]).ConfigureAwait(true);
        var file = await ExportAsync(app, client, s, "xlsx").ConfigureAwait(true);
        var preview = await PreviewAsync(
            app, client, s, EditText(file, column, (blankInFile, null), (spacesInFile, "   "))).ConfigureAwait(true);
        Assert.Equal(
            new[] { blankInFile, spacesInFile }.Order(StringComparer.Ordinal),
            preview.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("rowKey").GetString()!).Order(StringComparer.Ordinal));
        await ApplyAsync(app, client, s, preview).ConfigureAwait(true);

        var grid = await GridAsync(app, client, s).ConfigureAwait(true);
        Dictionary<string, string?> taken;
        using (var scope = app.Services.CreateScope())
        {
            taken = (await scope.ServiceProvider.GetRequiredService<CalculationInputBuilder>().BuildAsync(
                    s.Doc.TableInstanceId, rows, new PeriodKey(Mar),
                    new MethodologyDescriptor(
                        1, 1, "ANY", "1.0", CalculationLevel.Configuration, NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off),
                    CancellationToken.None).ConfigureAwait(true))
                .ToDictionary(i => i.SourceRowKey!, i => i.Arguments.SingleOrDefault(a => a.ArgumentCode == column)?.ValueString);
        }

        foreach (var row in rows)
        {
            var expected = row == empty ? null : Default;
            Assert.True(expected == grid.GetValueOrDefault((row, column)), $"{row}: grid {grid.GetValueOrDefault((row, column)) ?? "-"}");
            Assert.True(expected == taken[row], $"{row}: calculation {taken[row] ?? "-"}");
        }

        await AssertFilesAsync(app, client, s, grid).ConfigureAwait(true);

        // The edits came after the run of March and nothing was calculated again. In the year document the column belongs to another month.
        var old = OutOfDateColumns(await ExportAsync(app, client, s, "csv").ConfigureAwait(true));
        Assert.Equal(year, old.Count == 0);
        Assert.True(year || (old.Contains(s.Codes["CM"]) && old.Contains(s.Codes["CC11"])), string.Join(',', old));
        Assert.Empty(await ReportedAsync(s, column).ConfigureAwait(true));
        Assert.Empty(await RecalculationsAsync(s).ConfigureAwait(true));
    }

    private async Task<string> AddTextColumnAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var column = new ColumnDef(
            s.Doc.TableDefId, EcrCode.Create($"T_{s.Doc.TableDefId}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "T" }), 301, CellDataType.String);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET DefaultValue = {Default} WHERE Id = {column.Id}").ConfigureAwait(false);
        return column.Code;
    }

    /// <summary>Rows whose cell of the column the report view holds.</summary>
    private async Task<List<string>> ReportedAsync(Scenario s, string column)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.Database.SqlQuery<string>(
                $"SELECT DISTINCT RowKey AS Value FROM rpt.v_DocumentCells WHERE DocumentId = {s.Doc.DocumentId} AND ColumnCode = {column}")
            .OrderBy(k => k).ToListAsync().ConfigureAwait(false);
    }

    private static async Task PatchAsync(
        EcrApiFactory app, HttpClient client, Scenario s, string column, string? seen, (string Row, string? Value, bool IsEmpty)[] cells)
    {
        var slice = await client.GetFromJsonAsync<JsonElement>(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}", UriKind.Relative)).ConfigureAwait(false);
        var versions = slice.GetProperty("rows").EnumerateArray()
            .ToDictionary(r => r.GetProperty("rowKey").GetString()!, r => r.GetProperty("rowVersion").GetString());
        using var response = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Doc.TableInstanceId,
                periodKey = Mar,
                origin = "UserEdit",
                rows = cells.Select(c => new
                {
                    rowKey = c.Row,
                    baseVersion = versions[c.Row],
                    cells = new[] { new { columnCode = column, value = c.Value, isEmpty = c.IsEmpty, expected = new { value = seen } } },
                }).ToArray(),
            }).ConfigureAwait(false);
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"patch: {response.StatusCode} {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    private static byte[] EditText(byte[] file, string column, params (string Row, string? Text)[] edits)
    {
        using var workbook = new XLWorkbook(new MemoryStream(file));
        var block = Assert.Single(MapOf(workbook).Tables);
        foreach (var (row, text) in edits)
        {
            workbook.Worksheet(block.SheetName).Cell(
                block.Rows.Single(r => r.RowKey == row).Number, block.Columns.Single(c => c.Code == column).Number)
                .Value = text is null ? Blank.Value : text;
        }

        using var saved = new MemoryStream();
        workbook.SaveAs(saved);
        return saved.ToArray();
    }
}
