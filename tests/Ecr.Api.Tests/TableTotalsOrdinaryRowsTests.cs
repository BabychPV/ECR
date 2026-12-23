using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Total counts ordinary rows only, as the grid does for a table of one page (<c>gridTotals.ts</c>, <c>isDataRow</c>): a balance or a
/// group row already holds a sum of other rows. The same for <c>GET …/totals</c> and for the totals of <c>POST …/query</c>, on the
/// table of <see cref="TableTotalsParityTests"/> (stored cells, months of other periods, methodology numbers, defaults) and on a plain
/// one, where the database adds the cells. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableTotalsOrdinaryRowsTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    /// <summary>One row of each kind that is not an ordinary one, by its place in the table; row 3 has row defaults.</summary>
    private static readonly (int Row, RowKind Kind)[] Structure =
        [(1, RowKind.Group), (3, RowKind.Balance), (5, RowKind.Header), (7, RowKind.Note)];

    private readonly SqlServerFixture sql = database.Sql;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Totals_count_ordinary_rows_only(bool yearLayout)
    {
        var doc = yearLayout
            ? (await TableTotalsParityTests.ArrangeAsync(sql).ConfigureAwait(true)).Doc
            : (await TableRowsPagingApiTests.SeedAsync(sql, 20, yearly: false).ConfigureAwait(true)).Doc;
        var ordinary = await AddStructureAsync(doc).ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        using var slice = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact").ConfigureAwait(true);
        var expected = TableRowsPagingApiTests.ExpectedTotals(slice.RootElement, ordinary);

        // Control: the other rows do hold numbers, so a sum over every row is another one.
        var everyRow = TableRowsPagingApiTests.ExpectedTotals(slice.RootElement);
        Assert.Contains(expected.Keys, code => expected[code] != everyRow[code]);

        using (var totals = await TableRowsPagingApiTests.GetAsync(client, $"{table}/totals").ConfigureAwait(true))
        {
            AssertSame(expected, TableRowsPagingApiTests.TotalsOf(totals.RootElement));

            // The size of the table is still the number of all its rows.
            Assert.Equal(slice.RootElement.GetProperty("rows").GetArrayLength(), totals.RootElement.GetProperty("totalRows").GetInt32());
        }

        // Sorted only: every ordinary row matches, the answer is the one of the whole table.
        var (columns, _) = await TableQueryApiTests.ClientViewAsync(client, table).ConfigureAwait(true);
        var number = columns.First(c => c.DataType is "Int" or "Decimal").Code;
        using var response = await client.PostAsJsonAsync(
            new Uri($"{table}/query", UriKind.Relative), new TableViewQuery([], [new QuerySort(number, "desc")])).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.IsSuccessStatusCode, body);
        using var sorted = JsonDocument.Parse(body);
        AssertSame(expected, TableRowsPagingApiTests.TotalsOf(sorted.RootElement, "totals"));
    }

    private static void AssertSame(Dictionary<string, (decimal Sum, int Count)> expected, Dictionary<string, (decimal Sum, int Count)> actual)
        => Assert.All(
            expected.Keys.Union(actual.Keys),
            code => Assert.True(
                expected.GetValueOrDefault(code) == actual.GetValueOrDefault(code),
                $"{code}: ordinary rows {expected.GetValueOrDefault(code)}, answer {actual.GetValueOrDefault(code)}"));

    /// <summary>Turns some rows of the template into structure; the keys of the ordinary rows that are left.</summary>
    private async Task<HashSet<string>> AddStructureAsync(TestDocument doc)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        foreach (var (row, kind) in Structure)
        {
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.RowDef SET RowKind = {(byte)kind} WHERE Id = {doc.RowDefIds[row]}").ConfigureAwait(false));
        }

        var structure = Structure.Select(s => doc.RowDefIds[s.Row]).ToHashSet();
        return (await db.RowDefs.AsNoTracking().Where(r => r.TableDefId == doc.TableDefId).ToListAsync().ConfigureAwait(false))
            .Where(r => !structure.Contains(r.Id)).Select(r => r.RowKeyValue).ToHashSet(StringComparer.Ordinal);
    }
}
