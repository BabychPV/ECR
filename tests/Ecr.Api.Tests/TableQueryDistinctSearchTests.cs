using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging PR 4: the set filter list holds the first N values; a search on the server reaches the rest. The search
/// text may be document data, so it travels in the body (<c>POST …/columns/{code}/distinct</c>), never in the address or the
/// log. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryDistinctSearchTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private const int Cap = 40;
    private readonly SqlServerFixture sql = database.Sql;

    [Fact]
    public async Task Search_finds_a_value_beyond_the_cap_and_counts_all_matches()
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, 300, yearly: false).ConfigureAwait(true);
        var (user, deniedQuoted) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: true).ConfigureAwait(true);
        var limits = new Dictionary<string, string>
        {
            ["ECR_Documents__Paging__DistinctCap"] = Cap.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ECR_Documents__Paging__MaxSearchLength"] = "10",
        };
        EcrApiFactory app;
        HttpClient client;
        try
        {
            foreach (var (key, value) in limits)
            {
                Environment.SetEnvironmentVariable(key, value);
            }

            app = new EcrApiFactory(sql);
            client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        }
        finally
        {
            foreach (var key in limits.Keys)
            {
                Environment.SetEnvironmentVariable(key, null);
            }
        }

        using var _app = app;
        using var _client = client;
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var (columns, rows) = await TableQueryApiTests.ClientViewAsync(client, table).ConfigureAwait(true);
        var text = columns.First(c => c.DataType == "String");
        var url = $"{table}/columns/{text.Code}/distinct";
        var all = TableQueryEngine.Distinct(rows, text);
        var rare = all[^1].Value;

        using (var list = await TableRowsPagingApiTests.GetAsync(client, url).ConfigureAwait(true))
        {
            Assert.DoesNotContain(rare, ValuesOf(list)); // control: the list alone does not reach it
        }

        // The rare value, typed in another case; a broad search is cut to the cap again; no search is the list itself.
        foreach (var search in new[] { rare.ToUpperInvariant(), "ITEM 1", " item ", null, "", "no such" })
        {
            var needle = search?.Trim() ?? string.Empty;
            var expected = all.Where(d => d.Value.Contains(needle, StringComparison.OrdinalIgnoreCase)).ToList();
            var (status, json) = await SearchAsync(client, url, search).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(expected.Take(Cap).Select(d => d.Value), ValuesOf(json));
            Assert.Equal(expected.Count, json.RootElement.GetProperty("totalDistinct").GetInt32());
            Assert.Equal(expected.Count > Cap, json.RootElement.GetProperty("truncated").GetBoolean());
            json.Dispose();
        }

        Assert.Contains(rare, all.Where(d => d.Value.Contains(rare, StringComparison.OrdinalIgnoreCase)).Select(d => d.Value));

        // Too long: 422 with the limit. A denied column answers as one that does not exist.
        var (longStatus, tooLong) = await SearchAsync(client, url, new string('x', 11)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, longStatus);
        Assert.Equal("err.ECR-REQ-0422.tableQuerySearchTooLong", tooLong.RootElement.GetProperty("messageKey").GetString());
        tooLong.Dispose();
        var refusals = new List<string?>();
        foreach (var code in new[] { deniedQuoted.Trim('"'), "NO_SUCH_COLUMN" })
        {
            var (status, refused) = await SearchAsync(client, $"{table}/columns/{code}/distinct", "item").ConfigureAwait(true);
            refusals.Add($"{(int)status} {refused.RootElement.GetProperty("messageKey").GetString()}");
            refused.Dispose();
        }

        Assert.All(refusals, r => Assert.Equal("422 err.ECR-REQ-0422.tableQueryColumn", r));

        // The text of a search is not written anywhere.
        const string Secret = "zq-7-marker";
        var (_, secret) = await SearchAsync(client, url, Secret[..10]).ConfigureAwait(true);
        secret.Dispose();
        Assert.DoesNotContain(app.ServerLog, line => line.Contains(Secret[..10], StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> ValuesOf(JsonDocument list)
        => [.. list.RootElement.GetProperty("values").EnumerateArray().Select(v => v.GetProperty("value").GetString()!)];

    private static async Task<(HttpStatusCode Status, JsonDocument Body)> SearchAsync(HttpClient client, string url, string? search)
    {
        using var response = await client.PostAsJsonAsync(new Uri(url, UriKind.Relative), new { search }).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(body.Length > 0, $"POST distinct: {response.StatusCode} without a body");
        return (response.StatusCode, JsonDocument.Parse(body));
    }
}
