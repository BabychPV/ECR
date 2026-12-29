using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F313: the import lets through what the page lets a person type, and refuses what the page refuses.</summary>
public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>
    /// A number over a formula in a month two permits share: the page takes it whole (F04), the import set it aside and the person had no way in.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F313")]
    [InlineData(CellDataType.Formula, true)]
    [InlineData(CellDataType.Decimal, true)]
    [InlineData(CellDataType.Decimal, false)]
    public async Task A_number_over_a_formula_in_a_shared_month_is_imported_as_it_is_typed(CellDataType type, bool monthColumn)
    {
        var s = await ArrangeOverridableAsync(type, monthColumn).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);

        var preview = await PreviewBookAsync(app, client, s, (s.DataColumnCode, 20m)).ConfigureAwait(true);

        Assert.True(preview.GetProperty("changes").GetArrayLength() == 1, preview.ToString());
        var aside = preview.GetProperty("splitCells");
        Assert.True(aside.ValueKind == JsonValueKind.Null || aside.GetArrayLength() == 0, preview.ToString());
        var (status, body) = await ApplyBookAsync(client, s, preview).ConfigureAwait(true);
        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
        Assert.Equal(20m, await CellAsync(s).ConfigureAwait(true));

        // Then the page asks for its parts, as after typing.
        Assert.Equal((false, type == CellDataType.Formula, "null,null"), await HistoryCellAsync(client, s, asked: true).ConfigureAwait(true));
    }

    /// <summary>An empty cell of the file over a required one that has a value: refused by name in the preview, and the value stays.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F313")]
    public async Task An_empty_cell_of_a_required_column_is_refused_by_the_import_as_by_the_page()
    {
        var s = await ArrangeAsync("year").ConfigureAwait(true);
        var other = await TextColumnAsync(s).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.ColumnDefs.Where(c => c.Id == s.DataColumnId).ExecuteUpdateAsync(u => u.SetProperty(c => c.IsRequired, true)).ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using (var typed = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.TableInstanceId,
                periodKey = 202601,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKey,
                        baseVersion = await RowVersionAsync(s).ConfigureAwait(true),
                        cells = new object[] { new { columnCode = s.DataColumnCode, value = (string?)null } },
                    },
                },
            }).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, typed.StatusCode);
        }

        // The empty cell of the other column still clears its value.
        var preview = await PreviewBookAsync(app, client, s, null, (s.DataColumnCode, null), (other, null)).ConfigureAwait(true);

        Assert.Equal([other], preview.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("columnCode").GetString()));
        var refused = Assert.Single(preview.GetProperty("rejected").EnumerateArray());
        Assert.Equal(
            (s.DataColumnCode, "err.ECR-CELL-0422.importRequiredEmptied"),
            (refused.GetProperty("columnCode").GetString(), refused.GetProperty("messageKey").GetString()));
        Assert.Equal(12m, await CellAsync(s).ConfigureAwait(true));
    }
}
