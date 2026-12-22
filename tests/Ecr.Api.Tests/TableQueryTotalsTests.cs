using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging §4: <c>POST …/query</c> carries the totals of the MATCHING data rows - the sums over the full
/// <c>/compact</c> slice this reader gets, filtered in memory by the same query - with the watermark of <c>GET …/totals</c>.
/// Denied, hidden and owner-blocked columns never appear. The table is the one of <see cref="TableTotalsParityTests"/>, where
/// almost no column is a plain stored cell. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryTotalsTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private readonly SqlServerFixture sql = database.Sql;

    [Fact]
    public async Task Filtered_totals_equal_the_slice_filtered_in_memory_for_every_mask()
    {
        var s = await TableTotalsParityTests.ArrangeAsync(sql).ConfigureAwait(true);
        var (all, _) = await TableRowsPagingApiTests.ReaderAsync(sql, s.Doc, denyColumn: false).ConfigureAwait(true);
        var (deny, _) = await TableRowsPagingApiTests.ReaderAsync(sql, s.Doc, denyColumn: true).ConfigureAwait(true);
        var march = await TableTotalsParityTests.ScopedReaderAsync(sql, s.Doc, 202603, 202603).ConfigureAwait(true);
        var denyPredicate = await TableTotalsParityTests.DenyAsync(sql, s.Doc, s.Doc.ColumnDefIds[0]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var table = $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}";
        var narrowed = 0;
        foreach (var (name, user, absent) in new[]
                 {
                     ("all", all, new[] { "M1" }),
                     ("deny", deny, new[] { "M1", "C3" }),
                     ("march", march, new[] { "M1", "C2", "C3", "CC11" }),
                     ("denyPredicate", denyPredicate, new[] { "M1", "C1" }),
                 })
        {
            using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
            using var slice = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact").ConfigureAwait(true);
            var (columns, rows) = await TableQueryApiTests.ClientViewAsync(client, table).ConfigureAwait(true);
            foreach (var query in Queries(columns))
            {
                var order = TableQueryEngine.Apply(columns, rows, query, "en").Order.ToHashSet(StringComparer.Ordinal);
                var matching = rows.Where(r => TableQueryEngine.IsDataRow(r) && order.Contains(r.RowKey)).Select(r => r.RowKey)
                    .ToHashSet(StringComparer.Ordinal);
                narrowed += matching.Count > 0 && matching.Count < rows.Count ? 1 : 0;
                var expected = TableRowsPagingApiTests.ExpectedTotals(slice.RootElement, matching);
                using var answer = await PostAsync(client, table, query).ConfigureAwait(true);
                var actual = TableRowsPagingApiTests.TotalsOf(answer.RootElement, "totals");
                foreach (var code in expected.Keys.Union(actual.Keys).Order(StringComparer.Ordinal))
                {
                    Assert.True(
                        expected.GetValueOrDefault(code) == actual.GetValueOrDefault(code),
                        $"{name}, {JsonSerializer.Serialize(query)}, {code}: slice {expected.GetValueOrDefault(code)}, query {actual.GetValueOrDefault(code)}");
                }

                Assert.All(absent, code => Assert.DoesNotContain(s.Codes[code], actual.Keys));
                Assert.Equal(JsonValueKind.String, answer.RootElement.GetProperty("watermark").ValueKind);
            }
        }

        // Control: most queries keep some rows and drop some - else the equality is only that of the whole table.
        Assert.True(narrowed >= 6, $"only {narrowed} queries narrowed the table");
    }

    /// <summary>
    /// The same meaning as in <c>GET …/totals</c>: an older transaction still open below a committed edit of this table -
    /// not settled, <c>null</c>; once it ends, the edit is in the sums and its version is at or below the watermark.
    /// </summary>
    [Fact]
    public async Task Watermark_is_null_while_an_older_transaction_is_open_and_covers_the_edit_afterwards()
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, 20, yearly: false).ConfigureAwait(true);
        var (other, _) = await TableRowsPagingApiTests.SeedAsync(sql, 1, yearly: false).ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var (columns, _) = await TableQueryApiTests.ClientViewAsync(client, table).ConfigureAwait(true);
        var number = columns.First(c => c.DataType is "Int" or "Decimal").Code;
        var query = new TableViewQuery([new QueryFilter(number, "notEmpty")], []);

        await using var older = new SqlConnection(sql.ConnectionString);
        await older.OpenAsync().ConfigureAwait(true);
        await using (var transaction = (SqlTransaction)await older.BeginTransactionAsync().ConfigureAwait(true))
        {
            await TouchAsync(older, transaction, other).ConfigureAwait(true);
            await using (var edit = new SqlConnection(sql.ConnectionString))
            {
                await edit.OpenAsync().ConfigureAwait(true);
                await TouchAsync(edit, null, doc).ConfigureAwait(true);
            }

            using var unsettled = await PostAsync(client, table, query).ConfigureAwait(true);
            Assert.Equal(JsonValueKind.Null, unsettled.RootElement.GetProperty("watermark").ValueKind);
            await transaction.RollbackAsync().ConfigureAwait(true);
        }

        using var settled = await PostAsync(client, table, query).ConfigureAwait(true);
        var watermark = Convert.FromBase64String(settled.RootElement.GetProperty("watermark").GetString()!);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var highest = (await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.TableInstanceId == doc.TableInstanceId)
                .Select(r => r.RowVersion).ToListAsync().ConfigureAwait(true))
            .Max(v => Convert.ToHexString(v));
        Assert.True(string.CompareOrdinal(Convert.ToHexString(watermark), highest) >= 0);
    }

    private static async Task TouchAsync(SqlConnection connection, SqlTransaction? transaction, TestDocument doc)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE doc.TableRow SET IsOrphaned = IsOrphaned WHERE PeriodKey = @period AND Id = @row;";
        command.Parameters.AddWithValue("@period", doc.PeriodKey.Value);
        command.Parameters.AddWithValue("@row", doc.RowIds[0]);
        Assert.Equal(1, await command.ExecuteNonQueryAsync().ConfigureAwait(false));
    }

    /// <summary>Sort only, a filter per number column (stored, owned elsewhere, calculated), a text filter, one that matches nothing.</summary>
    private static IEnumerable<TableViewQuery> Queries(List<QueryColumn> columns)
    {
        var numbers = columns.Where(c => c.DataType is "Int" or "Decimal" or "Calculated").ToList();
        yield return new TableViewQuery([], [new QuerySort(numbers[0].Code, "desc")]);
        foreach (var column in numbers)
        {
            yield return new TableViewQuery([new QueryFilter(column.Code, "notEmpty")], []);
        }

        if (columns.FirstOrDefault(c => c.DataType == "String") is { } text)
        {
            yield return new TableViewQuery([new QueryFilter(text.Code, "equals", "PICK")], []);
        }

        yield return new TableViewQuery([new QueryFilter(numbers[0].Code, "lt", "-1")], []);
    }

    private static async Task<JsonDocument> PostAsync(HttpClient client, string table, TableViewQuery query)
    {
        using var response = await client.PostAsJsonAsync(new Uri($"{table}/query", UriKind.Relative), query).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"POST query: {response.StatusCode}: {body[..Math.Min(body.Length, 1000)]}");
        return JsonDocument.Parse(body);
    }
}
