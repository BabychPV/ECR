using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Xunit;

namespace Ecr.Application.Tests.Documents.TableQuery;

/// <summary>
/// R10 gate (doc-server-paging §2): the golden fixture <c>tests/fixtures/table-query-matrix.json</c> is run by vitest
/// against the client engine (<c>tableQuery.fixture.test.ts</c>) and here against its C# port. Every case runs in both
/// suites; a case with a field neither suite knows fails the schema check, so a new kind of case cannot pass unseen.
/// Synthetic data only.
/// </summary>
public sealed class TableQueryMatrixFixtureTests
{
    private static readonly Lazy<JsonDocument> Fixture = new(() => JsonDocument.Parse(File.ReadAllText(FixturePath())));

    private static readonly HashSet<string> CaseKeys = ["id", "table", "locale", "query", "expect", "distinct"];
    private static readonly HashSet<string> TableKeys = ["columns", "rows", "labels"];
    private static readonly HashSet<string> ColumnKeys = ["code", "dataType", "scale", "defaultValue", "lookupRegistryDefId"];
    private static readonly HashSet<string> RowKeys = ["rowKey", "rowKind", "parentRowKey", "cells", "defaults"];
    private static readonly HashSet<string> FilterKeys = ["col", "op", "v", "v2", "vs"];
    private static readonly HashSet<string> ExpectKeys = ["order", "matched", "total", "groups", "dropped"];
    private static readonly HashSet<string> DistinctKeys = ["col", "limit", "expect", "totalDistinct"];

    private static string FixturePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(
            dir?.FullName ?? throw new InvalidOperationException("Ecr.sln not found."), "tests", "fixtures", "table-query-matrix.json");
    }

    private static JsonElement Cases => Fixture.Value.RootElement.GetProperty("cases");

    private static JsonElement Tables => Fixture.Value.RootElement.GetProperty("tables");

    public static TheoryData<string> CaseIds()
    {
        var data = new TheoryData<string>();
        foreach (var item in Cases.EnumerateArray())
        {
            data.Add(item.GetProperty("id").GetString()!);
        }

        return data;
    }

    private static void OnlyKeys(JsonElement element, HashSet<string> allowed, string where)
    {
        foreach (var property in element.EnumerateObject())
        {
            Assert.True(allowed.Contains(property.Name), $"{where}: field '{property.Name}' is not run by the engine suites.");
        }
    }

    [Fact]
    public void Fixture_has_only_fields_both_suites_run_and_unique_case_ids()
    {
        Assert.Equal(1, Fixture.Value.RootElement.GetProperty("version").GetInt32());
        foreach (var (name, table) in Tables.EnumerateObject().Select(p => (p.Name, p.Value)))
        {
            OnlyKeys(table, TableKeys, name);
            foreach (var column in table.GetProperty("columns").EnumerateArray())
            {
                OnlyKeys(column, ColumnKeys, name);
            }

            foreach (var row in table.GetProperty("rows").EnumerateArray())
            {
                OnlyKeys(row, RowKeys, name);
            }
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Cases.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString()!;
            Assert.True(ids.Add(id), $"duplicate case id {id}");
            OnlyKeys(item, CaseKeys, id);
            OnlyKeys(item.GetProperty("expect"), ExpectKeys, id);
            foreach (var filter in item.GetProperty("query").GetProperty("filters").EnumerateArray())
            {
                OnlyKeys(filter, FilterKeys, id);
            }

            if (item.TryGetProperty("distinct", out var distinct))
            {
                OnlyKeys(distinct, DistinctKeys, id);
            }
        }

        Assert.True(ids.Count >= 100, $"the matrix shrank to {ids.Count} cases");
    }

    [Theory]
    [MemberData(nameof(CaseIds))]
    public void Server_engine_gives_the_client_engine_result(string id)
    {
        var item = Cases.EnumerateArray().Single(c => c.GetProperty("id").GetString() == id);
        var table = Tables.GetProperty(item.GetProperty("table").GetString()!);
        var columns = table.GetProperty("columns").EnumerateArray().Select(ColumnOf).ToList();
        var rows = table.GetProperty("rows").EnumerateArray().Select(RowOf).ToList();
        var labels = table.TryGetProperty("labels", out var l) ? l : default;
        string? LabelOf(QueryColumn column, string value)
            => column.LookupRegistryDefId is { } registry
               && labels.ValueKind == JsonValueKind.Object
               && labels.TryGetProperty(registry.ToString(System.Globalization.CultureInfo.InvariantCulture), out var byId)
               && byId.TryGetProperty(value, out var label)
                ? label.GetString()
                : value;

        var query = item.GetProperty("query").Deserialize<TableViewQuery>()!;
        var result = TableQueryEngine.Apply(columns, rows, query, item.GetProperty("locale").GetString(), LabelOf);

        var expect = item.GetProperty("expect");
        Assert.Equal(Strings(expect.GetProperty("order")), result.Order);
        Assert.Equal(expect.GetProperty("matched").GetInt32(), result.Matched);
        Assert.Equal(expect.GetProperty("total").GetInt32(), result.Total);
        Assert.Equal(Strings(expect.GetProperty("dropped")), result.Dropped);
        var groups = expect.GetProperty("groups").EnumerateObject()
            .ToDictionary(p => p.Name, p => new GroupCount(p.Value[0].GetInt32(), p.Value[1].GetInt32()));
        Assert.Equal(groups.OrderBy(g => g.Key, StringComparer.Ordinal), result.Groups.OrderBy(g => g.Key, StringComparer.Ordinal));

        if (item.TryGetProperty("distinct", out var distinct))
        {
            var column = columns.Single(c => c.Code == distinct.GetProperty("col").GetString());
            var all = TableQueryEngine.Distinct(rows, column);
            var expected = distinct.GetProperty("expect").EnumerateArray()
                .Select(d => new DistinctCount(d.GetProperty("value").GetString()!, d.GetProperty("count").GetInt32()));
            Assert.Equal(expected, all.Take(distinct.GetProperty("limit").GetInt32()));
            Assert.Equal(distinct.GetProperty("totalDistinct").GetInt32(), all.Count);
        }
    }

    private static List<string> Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    private static QueryColumn ColumnOf(JsonElement c)
        => new(
            c.GetProperty("code").GetString()!,
            c.GetProperty("dataType").GetString()!,
            c.TryGetProperty("scale", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : null,
            c.TryGetProperty("defaultValue", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null,
            c.TryGetProperty("lookupRegistryDefId", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt32() : null);

    private static QueryRow RowOf(JsonElement r)
        => new(
            r.GetProperty("rowKey").GetString()!,
            r.GetProperty("rowKind").GetString()!,
            r.TryGetProperty("parentRowKey", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null,
            r.GetProperty("cells").EnumerateObject().ToDictionary(x => x.Name, x => ValueOf(x.Value), StringComparer.Ordinal),
            r.TryGetProperty("defaults", out var d)
                ? d.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!, StringComparer.Ordinal)
                : null);

    /// <summary>A JSON value as <c>JSON.parse</c> gives it to the client.</summary>
    private static object? ValueOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
