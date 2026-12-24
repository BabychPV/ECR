using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging: what a long table says about ALL its rows must not depend on the pages the reader has scrolled to - the rows
/// whose reference is lost (<c>GET …/rows/lost-references</c>) and the numbers typed as text in the totals. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableLostReferenceRowsApiTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private readonly SqlServerFixture sql = database.Sql;

    [Fact]
    public async Task Every_live_row_with_a_lost_reference_is_listed_with_its_place_and_the_masking_of_the_slice()
    {
        var (doc, keys) = await TableRowsPagingApiTests.SeedAsync(sql, 300, yearly: false).ConfigureAwait(true);
        var (user, denied) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: true).ConfigureAwait(true);
        using var app = Host();
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var url = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";

        using (var none = await TableRowsPagingApiTests.GetAsync(client, $"{url}/rows/lost-references").ConfigureAwait(true))
        {
            Assert.Equal(0, none.RootElement.GetProperty("total").GetInt32());
            Assert.Empty(Positions(none));
        }

        // Row 260 is deleted: nobody sees it, so it is no problem to solve.
        await ExecuteAsync($"UPDATE doc.TableRow SET IsOrphaned = 1 WHERE Id IN ({doc.RowIds[3]}, {doc.RowIds[250]}, {doc.RowIds[260]})").ConfigureAwait(true);
        await ExecuteAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE Id = {doc.RowIds[260]}").ConfigureAwait(true);

        using var found = await TableRowsPagingApiTests.GetAsync(client, $"{url}/rows/lost-references").ConfigureAwait(true);
        using var slice = await TableRowsPagingApiTests.GetAsync(client, $"{url}/compact").ConfigureAwait(true);
        Assert.Equal(2, found.RootElement.GetProperty("total").GetInt32());
        Assert.Equal([3, 250], Positions(found));
        var whole = slice.RootElement.GetProperty("rows").EnumerateArray().Select(r => r.GetRawText()).ToList();
        var listed = found.RootElement.GetProperty("page").GetProperty("page").GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal([keys[3], keys[250]], listed.Select(r => r.GetProperty("k").GetString()!));
        Assert.All(listed, r => Assert.Contains(r.GetRawText(), whole));
        Assert.DoesNotContain(denied, found.RootElement.GetRawText(), StringComparison.Ordinal);

        // A table of a document the reader has no right to is the same 404 as for its rows.
        var (other, _) = await TableRowsPagingApiTests.SeedAsync(sql, 10, yearly: false).ConfigureAwait(true);
        using var hidden = await client.GetAsync(new Uri(
            $"/api/v1/documents/{other.DocumentId}/tables/{other.TableInstanceId}/rows/lost-references", UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [Fact]
    public async Task More_rows_than_one_page_holds_are_counted_all_and_listed_from_the_top()
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, 300, yearly: false).ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        await ExecuteAsync($"UPDATE doc.TableRow SET IsOrphaned = 1 WHERE TableInstanceId = {doc.TableInstanceId}").ConfigureAwait(true);
        using var app = Host();
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);

        using var found = await TableRowsPagingApiTests.GetAsync(
            client, $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}/rows/lost-references").ConfigureAwait(true);
        Assert.Equal(300, found.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(Enumerable.Range(0, 150), Positions(found));
    }

    /// <summary>A number typed as text is an addend by the grid's own reading; where that depends on the reader's language it is none.</summary>
    [Fact]
    public async Task A_number_kept_as_text_is_summed_as_the_grid_reads_it()
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, 20, yearly: false).ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        var column = doc.ColumnDefIds[5];
        await ExecuteAsync($"UPDATE doc.CellValue SET ValueNumeric = NULL, ValueString = NULL, IsEmpty = 1 WHERE ColumnDefId = {column}").ConfigureAwait(true);
        string[] texts = ["0,5", "12.5", "1 234,5", "1,234,567", "1.234,5", "1,234", "5,", "(3)", "n/a"];
        for (var i = 0; i < texts.Length; i++)
        {
            await ExecuteAsync(
                $"UPDATE doc.CellValue SET ValueString = @text, IsEmpty = 0 WHERE ColumnDefId = {column} AND TableRowId = {doc.RowIds[i]}",
                new SqlParameter("@text", texts[i])).ConfigureAwait(true);
        }

        var code = (await TableRowsPagingApiTests.CodesAsync(sql, doc).ConfigureAwait(true))[column];
        using var app = Host();
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        using var totals = await TableRowsPagingApiTests.GetAsync(
            client, $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}/totals").ConfigureAwait(true);

        Assert.Equal((0.5m + 12.5m + 1234.5m + 1234567m + 1234.5m, 5), TableRowsPagingApiTests.TotalsOf(totals.RootElement)[code]);
    }

    private EcrApiFactory Host() => new(sql)
    {
        Settings = new Dictionary<string, string> { ["Documents:Paging:CellBudget"] = "6000", ["Documents:Paging:MaxRows"] = "150" },
    };

    private static IEnumerable<int> Positions(JsonDocument answer)
        => answer.RootElement.GetProperty("positions").EnumerateArray().Select(p => p.GetInt32());

    private async Task ExecuteAsync(FormattableString text, params SqlParameter[] parameters)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.NotEqual(0, await db.Database.ExecuteSqlRawAsync(text.ToString(CultureInfo.InvariantCulture), parameters).ConfigureAwait(false));
    }
}
