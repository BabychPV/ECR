using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging: the frame (<c>/compact?rows=…</c>) says whether ANY live row of the table has a label, so the client can
/// lay the label column out at once and the columns do not shift when a labelled row scrolls in. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableRowLabelsFlagTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private const int Rows = 120;
    private readonly SqlServerFixture sql = database.Sql;

    [Theory]
    [InlineData("only the last row", true)]
    [InlineData("no row", false)]
    [InlineData("only a deleted row", false)]
    [InlineData("dynamic rows without a template row", false)]
    public async Task Frame_and_first_page_say_whether_any_live_row_has_a_label(string labelled, bool expected)
    {
        var (doc, keys) = await TableRowsPagingApiTests.SeedAsync(sql, Rows, yearly: false).ConfigureAwait(true);
        var last = doc.RowDefIds[^1];
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($$"""
                UPDATE cfg.RowDef SET LabelL10n = CASE WHEN Id = {{last}} THEN LabelL10n ELSE N'{"en":""}' END WHERE TableDefId = {{doc.TableDefId}};
                """).ConfigureAwait(true);
            switch (labelled)
            {
                case "no row":
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $$"""UPDATE cfg.RowDef SET LabelL10n = N'{"en":""}' WHERE Id = {{last}};""").ConfigureAwait(true);
                    break;
                case "only a deleted row":
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE doc.TableRow SET IsDeleted = 1 WHERE TableInstanceId = {doc.TableInstanceId} AND RowKey = {keys[^1]};").ConfigureAwait(true);
                    break;
                case "dynamic rows without a template row":
                    // A dynamic table has no rows in the template, so its live rows have no label at all.
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE cfg.TableDef SET RowMode = {(int)TableRowMode.Dynamic} WHERE Id = {doc.TableDefId};
                        UPDATE doc.TableRow SET RowKey = CONCAT(N'DYN', Id), RowDefId = NULL WHERE TableInstanceId = {doc.TableInstanceId};
                        DELETE cfg.RowDef WHERE TableDefId = {doc.TableDefId};
                        """).ConfigureAwait(true);
                    break;
            }
        }

        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        using var all = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact").ConfigureAwait(true);
        Assert.Equal(expected, Labelled(all)); // the whole slice is the reference

        foreach (var rows in new[] { 0, 20 })
        {
            using var page = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact?rows={rows}").ConfigureAwait(true);
            Assert.False(Labelled(page)); // control: nothing on this page shows it
            Assert.Equal(expected, page.RootElement.GetProperty("hasRowLabels").GetBoolean());
        }
    }

    private static bool Labelled(JsonDocument compact)
        => compact.RootElement.GetProperty("rows").EnumerateArray()
            .Any(r => r.TryGetProperty("l", out var label) && !string.IsNullOrEmpty(label.GetString()));
}
