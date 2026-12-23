using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Documents.TableQuery;
using Xunit;

namespace Ecr.Application.Tests.Documents.TableQuery;

/// <summary>
/// One rule for both ends: <c>tests/fixtures/manual-cells.json</c> is run by vitest against the client's <c>manualIndexOf</c> (a table
/// of one page, <c>manualCells.fixture.test.ts</c>) and here against the server's index (a longer table).
/// </summary>
public sealed class ManualCellIndexFixtureTests
{
    private static readonly Lazy<JsonDocument> Fixture = new(() => JsonDocument.Parse(File.ReadAllText(FixturePath())));

    public static TheoryData<string> CaseIds()
        => [.. Fixture.Value.RootElement.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("id").GetString()!)];

    [Theory]
    [MemberData(nameof(CaseIds))]
    public void Server_index_gives_the_cells_of_the_client(string id)
    {
        var item = Fixture.Value.RootElement.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("id").GetString() == id);
        var rows = Texts(item, "rows");
        var columns = Texts(item, "columns");
        var marks = Texts(item, "marks").Select(key => key.Split(':')).ToList();

        // Ids of what is not in the table are outside both lists, as those of a deleted row or a hidden column.
        long RowId(string key) => rows.IndexOf(key) is var i and >= 0 ? 100 + i : 999;
        int ColumnId(string code) => columns.IndexOf(code) is var i and >= 0 ? 10 + i : 99;
        var mask = new SliceCellMask(
            rows.ToDictionary(RowId, key => key), columns.Select(code => (ColumnId(code), code)), new HashSet<int>());
        var index = ManualCellIndex.Of(
            rows, mask, [.. columns.Select(ColumnId)], marks.Select(m => (mask.RowKeyOf(RowId(m[0])), ColumnId(m[1]))));

        Assert.Equal(Texts(item, "expect"), index.Cells.Select(c => $"{c.RowKey}:{c.ColumnCode}"));
    }

    private static List<string> Texts(JsonElement item, string name)
        => [.. item.GetProperty(name).EnumerateArray().Select(v => v.GetString()!)];

    private static string FixturePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Ecr.sln not found."), "tests", "fixtures", "manual-cells.json");
    }
}
