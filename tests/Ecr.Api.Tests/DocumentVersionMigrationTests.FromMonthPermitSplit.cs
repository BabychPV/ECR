// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthPermitSplit.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-import-split-month: after a move «from a month» the permit history has the column ids of the current version for every period,
/// while an older month keeps the ids it was filled with. Writing a cell of such a month, in the grid or by a workbook, still has to
/// see that two permits share it.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>The February cell of row 1: a number, entered before the move.</summary>
    private static string SharedColumn(FromMonthWorld w) => $"C2_{w.S.Tag}";

    private static readonly JsonSerializerOptions SplitMapJson = new(JsonSerializerDefaults.Web);

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-import-split-month")]
    public async Task One_number_for_a_shared_month_before_the_move_is_refused()
    {
        var (w, _) = await L5ArrangePermitWorldAsync().ConfigureAwait(true);
        using (w)
        {
            var (status, body) = await WriteFebruaryAsync(w, new { columnCode = SharedColumn(w), value = (object?)"40", isEmpty = false })
                .ConfigureAwait(true);

            Assert.True(status == HttpStatusCode.UnprocessableEntity, $"{status}: {body} {w.App.ErrorsText}");
            Assert.Equal("ECR-CELL-4225", JsonDocument.Parse(body).RootElement.GetProperty("errorCode").GetString());
        }
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-import-split-month")]
    public async Task Clearing_a_divided_cell_before_the_move_asks_for_the_parts_seen_and_takes_them_along()
    {
        var (w, _) = await L5ArrangePermitWorldAsync().ConfigureAwait(true);
        using (w)
        {
            await DivideFebruaryAsync(w).ConfigureAwait(true);

            var unseen = await WriteFebruaryAsync(w, new { columnCode = SharedColumn(w), value = (object?)null, isEmpty = true }).ConfigureAwait(true);
            Assert.True(unseen.Status == HttpStatusCode.Conflict, $"{unseen.Status}: {unseen.Body} {w.App.ErrorsText}");
            Assert.Equal(2, await FebruaryPartsAsync(w).ConfigureAwait(true));

            var seen = await WriteFebruaryAsync(
                w, new { columnCode = SharedColumn(w), value = (object?)null, isEmpty = true, expectedParts = new decimal?[] { 500m, 402m } })
                .ConfigureAwait(true);
            Assert.True(seen.Status == HttpStatusCode.OK, $"{seen.Status}: {seen.Body} {w.App.ErrorsText}");
            Assert.Equal(0, await FebruaryPartsAsync(w).ConfigureAwait(true));

            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var removed = await db.Database.SqlQuery<int>(
                    $"SELECT COUNT(*) AS Value FROM aud.StructureChange WHERE EntityType = 'CellPermitPart' AND Operation = 'Remove' AND JSON_VALUE(OldJson, '$.documentId') = CAST({w.DocumentId} AS nvarchar(20))")
                .SingleAsync().ConfigureAwait(true);
            Assert.Equal(1, removed);
        }
    }

    [Theory(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-import-split-month")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_import_into_a_month_before_the_move_names_the_shared_cell(bool divided)
    {
        var (w, _) = await L5ArrangePermitWorldAsync().ConfigureAwait(true);
        using (w)
        {
            if (divided)
            {
                await DivideFebruaryAsync(w).ConfigureAwait(true);
            }

            var preview = await PreviewFebruaryAsync(w, divided ? null : 40).ConfigureAwait(true);

            Assert.Empty(preview.GetProperty("changes").EnumerateArray());
            var split = Assert.Single(preview.GetProperty("splitCells").EnumerateArray());
            Assert.Equal(SharedColumn(w), split.GetProperty("columnCode").GetString());
            Assert.Equal(divided, split.GetProperty("canReplace").GetBoolean());
            Assert.Equal(2, split.GetProperty("parts").GetArrayLength());

            if (!divided)
            {
                return;
            }

            using var applied = await w.Client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{w.DocumentId.ToString(CultureInfo.InvariantCulture)}/import/apply", UriKind.Relative),
                new
                {
                    previewToken = preview.GetProperty("previewToken").GetString(),
                    overwriteRows = new[]
                    {
                        new
                        {
                            tableCode = split.GetProperty("tableCode").GetString(),
                            rowKey = split.GetProperty("rowKey").GetString(),
                            tableInstanceId = split.GetProperty("tableInstanceId").GetInt64(),
                            columnCode = SharedColumn(w),
                        },
                    },
                }).ConfigureAwait(true);
            var body = await applied.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(applied.StatusCode == HttpStatusCode.OK, $"{applied.StatusCode}: {body} {w.App.ErrorsText}");
            Assert.Equal(0, await FebruaryPartsAsync(w).ConfigureAwait(true));
        }
    }

    /// <summary>Parts of the February cell as they were entered before the move: under the ids of the old version.</summary>
    private async Task DivideFebruaryAsync(FromMonthWorld w)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var column = await FebruaryColumnAsync(db, w).ConfigureAwait(false);
        var entries = await db.PermitSegments.AsNoTracking().Where(s => s.DocumentId == w.DocumentId)
            .Select(s => s.RegistryEntryId).SingleAsync().ConfigureAwait(false);
        var rowKey = w.Instances[209902].RowKeys[0];
        db.Set<CellPermitPart>().AddRange(
            new CellPermitPart(
                209902, w.DocumentId, column.TableDefId, null, rowKey, column.Id, 1, entries, new DateOnly(2099, 2, 1), new DateOnly(2099, 2, 14), 500m),
            new CellPermitPart(
                209902, w.DocumentId, column.TableDefId, null, rowKey, column.Id, 2, entries, L5RestFrom, new DateOnly(2099, 2, 28), 402m));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<int> FebruaryPartsAsync(FromMonthWorld w)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.Set<CellPermitPart>().AsNoTracking().CountAsync(p => p.DocumentId == w.DocumentId).ConfigureAwait(false);
    }

    private static async Task<Domain.Entities.Configuration.ColumnDef> FebruaryColumnAsync(
        Infrastructure.Persistence.EcrDbContext db, FromMonthWorld w)
        => (await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == w.S.Doc.TableDefId).ToListAsync().ConfigureAwait(false))
            .Single(c => c.Code.ToString() == SharedColumn(w));

    private async Task<(HttpStatusCode Status, string Body)> WriteFebruaryAsync(FromMonthWorld w, object cell)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var rowId = w.Instances[209902].RowIds[0];
        var version = await db.TableRows.AsNoTracking().Where(r => r.Id == rowId).Select(r => r.RowVersion).SingleAsync().ConfigureAwait(false);
        using var response = await w.Client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{w.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = w.Instances[209902].TableInstanceId,
                periodKey = 209902,
                origin = "UserEdit",
                rows = new[] { new { rowKey = w.Instances[209902].RowKeys[0], baseVersion = Convert.ToBase64String(version), cells = new[] { cell } } },
            }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private async Task<JsonElement> PreviewFebruaryAsync(FromMonthWorld w, int? value)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var column = await FebruaryColumnAsync(db, w).ConfigureAwait(false);
        using var workbook = new XLWorkbook();
        var main = workbook.Worksheets.Add("MAIN");
        if (value is { } number)
        {
            main.Cell(2, 1).Value = number;
        }

        var block = new ExcelTableBlock(
            w.Instances[209902].TableInstanceId, column.TableDefId, "MAIN_FILE", "MAIN", HeaderRow: 1,
            Columns: [new ExcelColumnRef(column.Id, SharedColumn(w), 1, false, null)],
            Rows: [new ExcelRowRef(w.Instances[209902].RowKeys[0], 2)]);
        workbook.Worksheets.Add(ExcelWorkbookMap.SheetName).Cell(1, 1).Value = JsonSerializer.Serialize(
            new ExcelWorkbookMap(w.DocumentId, 209902, w.SourceVersionId, [block]), SplitMapJson);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        using var content = new MultipartFormDataContent();
        using var file = new ByteArrayContent(stream.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(file, "file", "book.xlsx");
        using var response = await w.Client.PostAsync(
            new Uri($"/api/v1/documents/{w.DocumentId.ToString(CultureInfo.InvariantCulture)}/import/preview", UriKind.Relative), content)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"preview: {response.StatusCode}: {body} {w.App.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }
}
