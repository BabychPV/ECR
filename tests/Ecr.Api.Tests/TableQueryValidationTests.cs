using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging PR 4: what <c>POST …/query</c> answers to a request the grid would not send. Never a 500, and never
/// a silent guess: an operator the column does not have is a 422, not «contains»; list sizes are bounded by
/// <c>Documents:Paging</c>. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryValidationTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private readonly SqlServerFixture sql = database.Sql;

    /// <summary>Bodies by case; <c>#T</c> - a text column, <c>#N</c> - a number column.</summary>
    private static readonly (string Case, string Body)[] Refused =
    [
        ("body null", "null"),
        ("empty object", "{}"),
        ("filters missing", """{"sort":[]}"""),
        ("sort missing", """{"filters":[]}"""),
        ("filters null", """{"filters":null,"sort":[]}"""),
        ("sort null", """{"filters":[],"sort":null}"""),
        ("filter element null", """{"filters":[null],"sort":[]}"""),
        ("sort element null", """{"filters":[],"sort":[null]}"""),
        ("filter col null", """{"filters":[{"col":null,"op":"empty"}],"sort":[]}"""),
        ("filter col missing", """{"filters":[{"op":"empty"}],"sort":[]}"""),
        ("sort col null", """{"filters":[],"sort":[{"col":null,"dir":"asc"}]}"""),
        ("op missing", """{"filters":[{"col":"#T","v":"x"}],"sort":[]}"""),
        ("op unknown, text", """{"filters":[{"col":"#T","op":"matches","v":"x"}],"sort":[]}"""),
        ("op unknown, number", """{"filters":[{"col":"#N","op":"matches","v":"1"}],"sort":[]}"""),
        ("op of another kind, text", """{"filters":[{"col":"#T","op":"between","v":"1","v2":"2"}],"sort":[]}"""),
        ("op of another kind, number", """{"filters":[{"col":"#N","op":"contains","v":"1"}],"sort":[]}"""),
        ("op in another case", """{"filters":[{"col":"#T","op":"Contains","v":"x"}],"sort":[]}"""),
        ("dir unknown", """{"filters":[],"sort":[{"col":"#T","dir":"sideways"}]}"""),
        ("dir missing", """{"filters":[],"sort":[{"col":"#T"}]}"""),
        ("vs element null", """{"filters":[{"col":"#T","op":"empty","vs":[null]}],"sort":[]}"""),
        ("operand is a number", """{"filters":[{"col":"#N","op":"eq","v":1}],"sort":[]}"""),
        ("not json", """{"filters":["""),
    ];

    [Fact]
    public async Task Malformed_or_unknown_conditions_are_a_422_with_a_reason_and_never_a_500()
    {
        using var world = await ArrangeAsync([]).ConfigureAwait(true);
        var answers = new List<string>();
        foreach (var (name, body) in Refused)
        {
            answers.Add($"{name}: {await world.PostAsync(body).ConfigureAwait(true)}");
        }

        var wrong = answers.Where(a => !a.Contains(": 422 ECR-REQ-0422 err.ECR-REQ-0422.", StringComparison.Ordinal)).ToList();
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));

        // An unfinished condition (no operand yet) does not restrict - the grid's own rule, unchanged.
        Assert.Equal("200", await world.PostAsync("""{"filters":[{"col":"#T","op":"contains"}],"sort":[]}""").ConfigureAwait(true));
    }

    /// <summary>
    /// What a formula gives is not known from the first rows (here they hold nothing yet), so the operator says how it is compared:
    /// neither number nor text operators are refused. An operator of a value list is not one a formula column has.
    /// </summary>
    [Fact]
    public async Task Formula_column_takes_number_and_text_operators_whatever_its_first_rows_hold()
    {
        using var world = await ArrangeAsync([], formula: true).ConfigureAwait(true);
        string Body(string op) => $$"""{"filters":[{"col":"{{world.Formula}}","op":"{{op}}","v":"1","v2":"2"}],"sort":[]}""";
        foreach (var op in new[] { "eq", "ne", "lt", "le", "gt", "ge", "between", "contains", "equals", "startsWith", "empty", "notEmpty" })
        {
            Assert.Equal($"{op} 200", $"{op} {await world.PostAsync(Body(op)).ConfigureAwait(true)}");
        }

        Assert.Equal("422 ECR-REQ-0422 err.ECR-REQ-0422.tableQueryInvalid", await world.PostAsync(Body("in")).ConfigureAwait(true));
    }

    [Fact]
    public async Task List_sizes_are_bounded_by_options_and_a_set_filter_takes_every_value_distinct_lists()
    {
        using var world = await ArrangeAsync(new()
        {
            ["ECR_Documents__Paging__MaxFilters"] = "3",
            ["ECR_Documents__Paging__MaxSortLevels"] = "2",
            ["ECR_Documents__Paging__MaxFilterValues"] = "1", // below DistinctCap: the cap wins
            ["ECR_Documents__Paging__DistinctCap"] = "40",
        }).ConfigureAwait(true);

        static string Repeat(string item, int n) => string.Join(',', Enumerable.Repeat(item, n));
        static string Filters(int n) => "{\"filters\":[" + Repeat("""{"col":"#T","op":"notEmpty"}""", n) + "],\"sort\":[]}";
        static string Sorts(int n) => "{\"filters\":[],\"sort\":[" + Repeat("""{"col":"#T","dir":"asc"}""", n) + "]}";
        static string Values(int n) => "{\"filters\":[{\"col\":\"#T\",\"op\":\"notEmpty\",\"vs\":[" + Repeat("\"x\"", n) + "]}],\"sort\":[]}";

        foreach (var (allowed, refused) in new[] { (Filters(3), Filters(4)), (Sorts(2), Sorts(3)), (Values(40), Values(41)) })
        {
            Assert.Equal("200", await world.PostAsync(allowed).ConfigureAwait(true));
            Assert.Equal("422 ECR-REQ-0422 err.ECR-REQ-0422.tableQueryTooLarge", await world.PostAsync(refused).ConfigureAwait(true));
        }
    }

    private sealed record World(EcrApiFactory App, HttpClient Client, string Table, string Text, string Number, string? Formula) : IDisposable
    {
        /// <summary>Status, error code and message key of the answer.</summary>
        public async Task<string> PostAsync(string body)
        {
            using var content = new StringContent(
                body.Replace("#T", Text, StringComparison.Ordinal).Replace("#N", Number, StringComparison.Ordinal), Encoding.UTF8, "application/json");
            using var response = await Client.PostAsync(new Uri($"{Table}/query", UriKind.Relative), content).ConfigureAwait(false);
            var status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return status;
            }

            var answer = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (answer.Length == 0)
            {
                return $"{status} (no body)";
            }

            using var json = JsonDocument.Parse(answer);
            string? Field(string name) => json.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
            return $"{status} {Field("errorCode")} {Field("messageKey")}";
        }

        public void Dispose()
        {
            Client.Dispose();
            App.Dispose();
        }
    }

    private async Task<World> ArrangeAsync(Dictionary<string, string> environment, bool formula = false)
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, 5, yearly: false).ConfigureAwait(false);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(false);
        if (formula)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            db.ColumnDefs.Add(new ColumnDef(
                doc.TableDefId, EcrCode.Create($"F_{doc.TableDefId}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Formula" }), 200, CellDataType.Formula));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        try
        {
            foreach (var (key, value) in environment)
            {
                Environment.SetEnvironmentVariable(key, value);
            }

            var app = new EcrApiFactory(sql);
            var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(false);
            var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
            var (columns, _) = await TableQueryApiTests.ClientViewAsync(client, table).ConfigureAwait(false);
            return new World(
                app, client, table,
                columns.First(c => c.DataType == "String").Code,
                columns.First(c => c.DataType is "Int" or "Decimal").Code,
                columns.FirstOrDefault(c => c.DataType == "Formula")?.Code);
        }
        finally
        {
            foreach (var key in environment.Keys)
            {
                Environment.SetEnvironmentVariable(key, null);
            }
        }
    }
}
