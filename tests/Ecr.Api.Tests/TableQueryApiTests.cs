using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging PR 4 (AC-U, AC-D): <c>POST …/query</c> and <c>GET …/columns/{code}/distinct</c> over tables created
/// here - 300 and 10 000 rows x 60 columns, monthly and yearly template - give exactly what the client engine gives over
/// the full slice the same reader sees (same rows, same values, same mask, same UI language), a column outside the
/// reader's view is one 422 whatever the reason, and a table just over one page orders as one just under it.
/// Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryApiTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly SqlServerFixture sql = database.Sql;

    [Theory]
    [InlineData(300, false, "en")]
    [InlineData(300, true, "kk")]
    [InlineData(10_000, false, "ru")]
    [InlineData(10_000, true, "en")]
    public async Task Apply_gives_the_client_engine_result_over_the_full_slice(int rowCount, bool yearly, string acceptLanguage)
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, rowCount, yearly).ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(acceptLanguage);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var (columns, rows) = await ClientViewAsync(client, table).ConfigureAwait(true);
        var locale = acceptLanguage == "kk" ? "kz" : acceptLanguage;

        foreach (var query in QueriesFor(columns))
        {
            var expected = TableQueryEngine.Apply(columns, rows, query, locale);
            var actual = await QueryAsync(client, table, query).ConfigureAwait(true);
            AssertSame(expected, actual, JsonSerializer.Serialize(query));
        }
    }

    /// <summary>
    /// R3: a column under Deny is not in the reader's view - filtering, sorting or listing it is the SAME 422 as for a
    /// code that does not exist (no oracle), and a query on the other columns equals the engine over the masked slice.
    /// </summary>
    [Fact]
    public async Task Denied_column_is_the_same_422_as_an_unknown_one_and_the_rest_equals_the_masked_slice()
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, 300, yearly: false).ConfigureAwait(true);
        var (user, deniedQuoted) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: true).ConfigureAwait(true);
        var denied = deniedQuoted.Trim('"');
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var (columns, rows) = await ClientViewAsync(client, table).ConfigureAwait(true);
        Assert.DoesNotContain(columns, c => c.Code == denied);

        var bodies = new List<string>();
        foreach (var code in new[] { denied, "NO_SUCH_COLUMN" })
        {
            bodies.Add(await RejectedAsync(client, $"{table}/query", new TableViewQuery([new QueryFilter(code, "notEmpty")], [])).ConfigureAwait(true));
            bodies.Add(await RejectedAsync(client, $"{table}/query", new TableViewQuery([], [new QuerySort(code, "asc")])).ConfigureAwait(true));
            bodies.Add(await RejectedAsync(client, $"{table}/columns/{code}/distinct", null).ConfigureAwait(true));
        }

        Assert.Equal(bodies[..3], bodies[3..]);

        foreach (var query in QueriesFor(columns))
        {
            AssertSame(TableQueryEngine.Apply(columns, rows, query, "en"), await QueryAsync(client, table, query).ConfigureAwait(true), denied);
        }
    }

    /// <summary>
    /// R10 threshold: the same synthetic table at <c>pageRows - 1</c> rows (fits one page: client engine) and at
    /// <c>pageRows + 1</c> rows (server) orders its common rows identically.
    /// </summary>
    [Fact]
    public async Task Same_table_under_and_over_one_page_gives_one_order()
    {
        var (probe, _) = await TableRowsPagingApiTests.SeedAsync(sql, 1, yearly: false).ConfigureAwait(true);
        var (probeUser, _) = await TableRowsPagingApiTests.ReaderAsync(sql, probe, denyColumn: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        int pageRows;
        using (var probeClient = await TableRowsPagingApiTests.SignInAsync(app, probeUser).ConfigureAwait(true))
        {
            using var frame = await TableRowsPagingApiTests.GetAsync(
                probeClient, $"/api/v1/documents/{probe.DocumentId}/tables/{probe.TableInstanceId}/compact?rows=0").ConfigureAwait(true);
            pageRows = frame.RootElement.GetProperty("paging").GetProperty("pageRows").GetInt32();
        }

        var under = await SideAsync(app, pageRows - 1).ConfigureAwait(true);
        var over = await SideAsync(app, pageRows + 1).ConfigureAwait(true);
        Assert.True(under.Total <= pageRows && over.Total > pageRows);

        // Each document has its own template: the same query by column position, rows compared by natural position.
        foreach (var (query, overQuery) in QueriesFor(under.Columns).Zip(QueriesFor(over.Columns)))
        {
            // Under one page the client engine runs; over it, the server.
            var client = TableQueryEngine.Apply(under.Columns, under.Rows, query, "en").Order.Select(k => under.Position[k]).ToList();
            var server = (await QueryAsync(over.Client, over.Table, overQuery).ConfigureAwait(true)).RowKeys
                .Select(k => over.Position[k]).Where(p => p < under.Total).ToList();
            Assert.Equal(client, server);
        }

        under.Client.Dispose();
        over.Client.Dispose();
    }

    /// <summary>
    /// Owner decision 21.12 (R8): the set filter list is the first N values by count, N = <c>Documents:Paging:DistinctCap</c>,
    /// with <c>truncated</c> and <c>totalDistinct</c> M - the same values and counts as the client engine's list.
    /// </summary>
    [Fact]
    public async Task Distinct_is_cut_to_the_cap_with_truncated_and_total()
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, 300, yearly: false).ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        Environment.SetEnvironmentVariable("ECR_Documents__Paging__DistinctCap", "40");
        EcrApiFactory app;
        HttpClient client;
        try
        {
            app = new EcrApiFactory(sql);
            client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ECR_Documents__Paging__DistinctCap", null);
        }

        using var _app = app;
        using var _client = client;
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var (columns, rows) = await ClientViewAsync(client, table).ConfigureAwait(true);
        foreach (var column in new[] { columns.First(c => c.DataType == "String"), columns.First(c => c.DataType != "String") })
        {
            var expected = TableQueryEngine.Distinct(rows, column);
            using var json = await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{column.Code}/distinct").ConfigureAwait(true);
            var r = json.RootElement;
            Assert.Equal(40, r.GetProperty("cap").GetInt32());
            Assert.Equal(expected.Count, r.GetProperty("totalDistinct").GetInt32());
            Assert.Equal(expected.Count > 40, r.GetProperty("truncated").GetBoolean());
            Assert.Equal(
                expected.Take(40).Select(d => (d.Value, d.Count)),
                r.GetProperty("values").EnumerateArray().Select(v => (v.GetProperty("value").GetString()!, v.GetProperty("count").GetInt32())));
        }
    }

    private sealed record Side(HttpClient Client, string Table, List<QueryColumn> Columns, List<QueryRow> Rows,
        Dictionary<string, int> Position, int Total);

    private async Task<Side> SideAsync(EcrApiFactory app, int rowCount)
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, rowCount, yearly: false).ConfigureAwait(false);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(false);
        var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(false);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var (columns, rows) = await ClientViewAsync(client, table).ConfigureAwait(false);
        var position = rows.Select((row, i) => (row.RowKey, i)).ToDictionary(x => x.RowKey, x => x.i, StringComparer.Ordinal);
        return new Side(client, table, columns, rows, position, rows.Count);
    }

    /// <summary>Queries built only from data types: a numeric range with a two-level sort, a text search, a plain sort, blanks.</summary>
    internal static IEnumerable<TableViewQuery> QueriesFor(IReadOnlyList<QueryColumn> columns)
    {
        var numbers = columns.Where(c => c.DataType is "Int" or "Decimal").ToList();
        var text = columns.First(c => c.DataType == "String");
        yield return new TableViewQuery(
            [new QueryFilter(numbers[0].Code, "between", "100", "900,5")],
            [new QuerySort(text.Code, "asc"), new QuerySort(numbers[1].Code, "desc")]);
        yield return new TableViewQuery([new QueryFilter(text.Code, "contains", "ITEM 1")], [new QuerySort(numbers[2].Code, "desc")]);
        yield return new TableViewQuery([], [new QuerySort(numbers[^1].Code, "asc")]);
        yield return new TableViewQuery([new QueryFilter(numbers[1].Code, "empty")], []);
        yield return new TableViewQuery([new QueryFilter(text.Code, "startsWith", "item 4"), new QueryFilter(numbers[3].Code, "ge", "500")], []);
    }

    internal static async Task<TableQueryResultDto> QueryAsync(HttpClient client, string table, TableViewQuery query)
    {
        using var response = await client.PostAsJsonAsync(new Uri($"{table}/query", UriKind.Relative), query).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"POST query: {response.StatusCode}: {body[..Math.Min(body.Length, 1000)]}");
        return JsonSerializer.Deserialize<TableQueryResultDto>(body, Web)!;
    }

    private static async Task<string> RejectedAsync(HttpClient client, string url, TableViewQuery? query)
    {
        using var response = query is null
            ? await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false)
            : await client.PostAsJsonAsync(new Uri(url, UriKind.Relative), query).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{url}: {response.StatusCode}: {body}");
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var key = root.TryGetProperty("messageKey", out var k) ? k.GetString()
            : root.TryGetProperty("details", out var d) && d.TryGetProperty("messageKey", out var dk) ? dk.GetString() : body;
        Assert.Equal("err.ECR-REQ-0422.tableQueryColumn", key);
        var fields = string.Join(',', root.EnumerateObject().Select(p => p.Name).Where(n => n is not ("traceId" or "instance")).Order(StringComparer.Ordinal));
        return $"{(int)response.StatusCode} {key} {fields}";
    }

    private static void AssertSame(QueryOutcome expected, TableQueryResultDto actual, string because)
    {
        Assert.True(expected.Order.SequenceEqual(actual.RowKeys), $"order differs: {because}");
        Assert.Equal(expected.Matched, actual.Matched);
        Assert.Equal(expected.Total, actual.Total);
        Assert.Equal(
            expected.Groups.OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => (g.Key, g.Value.Shown, g.Value.Total)),
            actual.Groups.OrderBy(g => g.RowKey, StringComparer.Ordinal).Select(g => (g.RowKey, g.Shown, g.Total)));
    }

    /// <summary>
    /// The whole table exactly as the grid gets it (<c>/compact</c> without <c>rows</c>: the reader's columns and masked
    /// cells, decimals normalized) in the engine's model.
    /// </summary>
    internal static async Task<(List<QueryColumn> Columns, List<QueryRow> Rows)> ClientViewAsync(HttpClient client, string table)
    {
        using var json = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact").ConfigureAwait(false);
        var root = json.RootElement;
        var columns = root.GetProperty("slice").GetProperty("columns").EnumerateArray()
            .Select(c => new QueryColumn(
                c.GetProperty("code").GetString()!,
                c.GetProperty("dataType").GetString()!,
                c.TryGetProperty("scale", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : null,
                c.TryGetProperty("defaultValue", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null,
                c.TryGetProperty("lookupRegistryDefId", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : null))
            .ToList();
        var cellColumns = root.GetProperty("cellColumns").EnumerateArray().Select(c => c.GetString()!).ToList();
        var rows = root.GetProperty("rows").EnumerateArray().Select(r =>
        {
            var cells = new Dictionary<string, object?>(StringComparer.Ordinal);
            var pairs = r.GetProperty("c");
            for (var i = 0; i + 1 < pairs.GetArrayLength(); i += 2)
            {
                cells[cellColumns[pairs[i].GetInt32()]] = pairs[i + 1].ValueKind switch
                {
                    JsonValueKind.String => pairs[i + 1].GetString(),
                    JsonValueKind.Number => pairs[i + 1].GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                };
            }

            return new QueryRow(
                r.GetProperty("k").GetString()!,
                r.GetProperty("t").GetString()!,
                r.TryGetProperty("p", out var p) ? p.GetString() : null,
                cells,
                r.TryGetProperty("d", out var defaults)
                    ? defaults.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!, StringComparer.Ordinal)
                    : null);
        }).ToList();
        return (columns, rows);
    }
}
