using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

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
public sealed class TableTotalsOrdinaryRowsTests(PagingDatabase database, ITestOutputHelper output) : IClassFixture<PagingDatabase>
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

    /// <summary>
    /// 2,000 rows: naming the four rows to leave out costs no SQL command and no more pages of the cells than a table without them.
    /// </summary>
    [Fact]
    public async Task The_rows_left_out_cost_no_command_and_no_more_pages()
    {
        var results = new List<(int Commands, long CellReads, long AllReads, int Bytes)>();
        foreach (var structured in new[] { false, true })
        {
            var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, 2_000, yearly: false).ConfigureAwait(true);
            if (structured)
            {
                _ = await AddStructureAsync(doc).ConfigureAwait(true);
            }

            var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
            using var app = PinnedCaches.Create(sql);
            app.Server.PreserveExecutionContext = true;
            using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
            var url = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}/totals";
            (await TableRowsPagingApiTests.GetAsync(client, url).ConfigureAwait(true)).Dispose();

            var commands = new List<SqlCommand>();
            var bytes = 0;
            using (new SqlClientCommandCounter(new CommandTally(), command =>
                   {
                       if (Measuring.Value)
                       {
                           lock (commands)
                           {
                               commands.Add(((SqlCommand)command).Clone());
                           }
                       }

                       return Measuring.Value;
                   }))
            {
                Measuring.Value = true;
                using var answer = await TableRowsPagingApiTests.GetAsync(client, url).ConfigureAwait(true);
                Measuring.Value = false;
                bytes = answer.RootElement.GetRawText().Length;
            }

            // A parallel plan of a large table took every worker thread at 100 people (error 8642, seen by the load measurement).
            var sums = commands.Where(c => c.CommandText.Contains("SUM(c.ValueNumeric)", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(sums);
            Assert.All(sums, c => Assert.Contains("MAXDOP 1", c.CommandText, StringComparison.Ordinal));

            var (reads, _, skipped) = await PagedOpenLoadKit.LogicalReadsAsync(sql.ConnectionString, commands).ConfigureAwait(true);
            Assert.Equal(0, skipped);
            results.Add((commands.Count, reads.GetValueOrDefault("CellValue"), reads.Values.Sum(), bytes));
            output.WriteLine($"structure {structured}: {commands.Count} commands, {bytes} bytes, {PagedOpenLoadKit.FormatReads(reads)}");
        }

        Assert.Equal(results[0].Commands, results[1].Commands);
        Assert.True(
            results[1].CellReads <= results[0].CellReads * 1.05,
            $"pages of the cells: {results[1].CellReads} with rows left out, {results[0].CellReads} without");
    }

    private static readonly AsyncLocal<bool> Measuring = new();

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
