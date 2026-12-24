using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging §2, «Only rows with manual values» of a table longer than one page: the filter (<c>POST …/query</c> with
/// <c>manualOnly</c>), the counter and the ‹ › steps (<c>GET …/manual-cells</c>) are over the whole table, whatever pages the
/// reader has loaded, and name exactly the cells the slice calls manual. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableManualCellsApiTests(PagingDatabase database, ITestOutputHelper output) : IClassFixture<PagingDatabase>
{
    private const int LongTable = 2000;
    private static readonly DateTime Now = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Fact]
    public async Task Rows_4_and_1980_are_found_counted_and_stepped_through_without_reading_a_page()
    {
        var s = await SeedAsync(LongTable, (3, 1), (1979, 2)).ConfigureAwait(true);
        using var app = PinnedCaches.Create(database.Sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, s.User).ConfigureAwait(true);

        using var view = await QueryAsync(client, s, new { filters = Array.Empty<object>(), sort = Array.Empty<object>(), manualOnly = true }).ConfigureAwait(true);
        Assert.Equal([s.Keys[3], s.Keys[1979]], Keys(view));
        Assert.Equal(2, view.RootElement.GetProperty("matched").GetInt32());
        Assert.Equal(2, view.RootElement.GetProperty("total").GetInt32());

        using var opened = await ManualAsync(client, s).ConfigureAwait(true);
        Assert.Equal(2, Count(opened));
        Assert.Equal(Token(opened), view.RootElement.GetProperty("manualToken").GetString());

        // First step, on to the last row of an unread page, round to the start; back from the start - the last one.
        var first = await StepAsync(client, s, "step=1").ConfigureAwait(true);
        Assert.Equal((s.Keys[3], s.Code(1), 3, 0), first);
        var second = await StepAsync(client, s, From(first, 1)).ConfigureAwait(true);
        Assert.Equal((s.Keys[1979], s.Code(2), 1979, 1), second);
        Assert.Equal(first, await StepAsync(client, s, From(second, 1)).ConfigureAwait(true));
        Assert.Equal(second, await StepAsync(client, s, "step=-1").ConfigureAwait(true));
    }

    [Fact]
    public async Task The_other_conditions_and_the_sort_apply_to_the_rows_with_manual_values()
    {
        var s = await SeedAsync(300, (10, 1), (20, 1), (200, 1)).ConfigureAwait(true);
        using var app = PinnedCaches.Create(database.Sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, s.User).ConfigureAwait(true);
        using var frame = await TableRowsPagingApiTests.GetAsync(client, $"{s.Url}").ConfigureAwait(true);
        var number = s.Code(4);
        var values = frame.RootElement.GetProperty("rows").EnumerateArray()
            .ToDictionary(r => r.GetProperty("rowKey").GetString()!, r => decimal.Parse(r.GetProperty("cells").GetProperty(number).ToString(), CultureInfo.InvariantCulture));
        var manual = new[] { s.Keys[10], s.Keys[20], s.Keys[200] };
        var limit = manual.Max(k => values[k]);

        using var view = await QueryAsync(client, s, new
        {
            filters = new[] { new { col = number, op = "lt", v = limit.ToString(CultureInfo.InvariantCulture) } },
            sort = new[] { new { col = number, dir = "desc" } },
            manualOnly = true,
        }).ConfigureAwait(true);
        Assert.Equal(manual.Where(k => values[k] < limit).OrderByDescending(k => values[k]), Keys(view));
        Assert.Equal(3, view.RootElement.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task A_step_from_a_cell_that_is_gone_lands_on_the_nearest_one()
    {
        var s = await SeedAsync(300, (10, 1), (20, 1), (200, 1)).ConfigureAwait(true);
        using var app = PinnedCaches.Create(database.Sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, s.User).ConfigureAwait(true);
        var middle = await StepAsync(client, s, From((s.Keys[10], s.Code(1), 10, 0), 1)).ConfigureAwait(true);
        Assert.Equal(s.Keys[20], middle.RowKey);
        using var before = await ManualAsync(client, s).ConfigureAwait(true);

        // The value under the cursor went back to its source, then its row was deleted: neither gives an empty jump.
        await SqlAsync(s, $"DELETE FROM doc.CellFormulaOverride WHERE TableRowId = {s.Doc.RowIds[20]}").ConfigureAwait(true);
        using var after = await ManualAsync(client, s, From(middle, 1)).ConfigureAwait(true);
        Assert.Equal(2, Count(after));
        Assert.NotEqual(Token(before), Token(after));
        Assert.Equal(s.Keys[200], Cell(after).RowKey);
        Assert.Equal(s.Keys[10], (await StepAsync(client, s, From(middle, -1)).ConfigureAwait(true)).RowKey);

        await SqlAsync(s, $"UPDATE doc.TableRow SET IsDeleted = 1 WHERE Id = {s.Doc.RowIds[20]}").ConfigureAwait(true);
        Assert.Equal(s.Keys[200], (await StepAsync(client, s, From(middle, 1)).ConfigureAwait(true)).RowKey);
        Assert.Equal(s.Keys[10], (await StepAsync(client, s, From(middle, -1)).ConfigureAwait(true)).RowKey);

        await SqlAsync(s, $"DELETE FROM doc.CellFormulaOverride WHERE TableInstanceId = {s.Doc.TableInstanceId}").ConfigureAwait(true);
        using var none = await ManualAsync(client, s, From(middle, 1)).ConfigureAwait(true);
        Assert.Equal(0, Count(none));
        Assert.Equal(JsonValueKind.Null, none.RootElement.GetProperty("cell").ValueKind);
    }

    [Fact]
    public async Task What_the_reader_does_not_see_is_neither_counted_nor_listed()
    {
        // Column 3 is denied, column 5 hidden, row 30 deleted; the same three answers as the slice.
        var s = await SeedAsync(300, (10, 1), (15, 2), (16, 4), (30, 1), (40, 1)).ConfigureAwait(true);
        await SqlAsync(s, $"UPDATE cfg.ColumnDef SET IsHidden = 1 WHERE Id = {s.Doc.ColumnDefIds[4]}").ConfigureAwait(true);
        await SqlAsync(s, $"UPDATE doc.TableRow SET IsDeleted = 1 WHERE Id = {s.Doc.RowIds[30]}").ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(database.Sql, s.Doc, denyColumn: true).ConfigureAwait(true);
        using var app = PinnedCaches.Create(database.Sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);

        using var slice = await TableRowsPagingApiTests.GetAsync(client, s.Url).ConfigureAwait(true);
        var inSlice = slice.RootElement.GetProperty("formulaOverride").GetProperty("manualCells").EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal([$"{s.Keys[10]}:{s.Code(1)}", $"{s.Keys[40]}:{s.Code(1)}"], inSlice.OrderBy(k => s.Keys.IndexOf(k.Split(':')[0])));

        using var view = await QueryAsync(client, s, new { filters = Array.Empty<object>(), sort = Array.Empty<object>(), manualOnly = true }).ConfigureAwait(true);
        Assert.Equal([s.Keys[10], s.Keys[40]], Keys(view));
        using var opened = await ManualAsync(client, s).ConfigureAwait(true);
        Assert.Equal(2, Count(opened));
    }

    [Fact]
    public async Task A_table_whose_cells_cannot_be_manual_has_none()
    {
        var s = await SeedAsync(300, withFormula: false, (10, 1)).ConfigureAwait(true);
        using var app = PinnedCaches.Create(database.Sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, s.User).ConfigureAwait(true);
        using var opened = await ManualAsync(client, s, "step=1").ConfigureAwait(true);
        Assert.Equal(0, Count(opened));
    }

    /// <summary>
    /// The cost: the same SQL commands for 2 and for 40,000 manual cells of 2,000 rows, the filter one command more than any other
    /// Apply, the answer of a step constant in size, and the marks read from the index alone.
    /// </summary>
    [Fact]
    public async Task Cost_does_not_grow_in_commands_or_in_the_answer_up_to_40_000_marks()
    {
        var few = await SeedAsync(LongTable, (3, 1), (1979, 2)).ConfigureAwait(true);
        var many = await SeedAsync(LongTable).ConfigureAwait(true);
        await SqlAsync(many, $"""
            INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind)
            SELECT r.PeriodKey, r.Id, c.Id, r.TableInstanceId, REPLICATE(N'x', 200), (SELECT MIN(Id) FROM sec.[User]), SYSUTCDATETIME(), 0
              FROM doc.TableRow AS r
              CROSS JOIN (SELECT TOP (20) Id FROM cfg.ColumnDef WHERE TableDefId = {many.Doc.TableDefId} ORDER BY Ordinal) AS c
             WHERE r.TableInstanceId = {many.Doc.TableInstanceId};
            UPDATE STATISTICS doc.CellFormulaOverride;
            """).ConfigureAwait(true);

        using var app = PinnedCaches.Create(database.Sql);
        app.Server.PreserveExecutionContext = true;
        var commands = new List<SqlCommand>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true })
            {
                return false;
            }

            lock (commands)
            {
                commands.Add(((SqlCommand)command).Clone());
            }

            return true;
        });

        var results = new List<(int Marks, int Step, int Filter, int Plain, int Bytes, long MarkReads, long AllReads)>();
        foreach (var s in new[] { few, many })
        {
            using var client = await TableRowsPagingApiTests.SignInAsync(app, s.User).ConfigureAwait(true);
            var plain = new { filters = new[] { new { col = s.Code(4), op = "notEmpty" } }, sort = Array.Empty<object>() };
            var manual = new { plain.filters, plain.sort, manualOnly = true };
            using (await QueryAsync(client, s, plain).ConfigureAwait(true))
            using (await QueryAsync(client, s, manual).ConfigureAwait(true))
            using (await ManualAsync(client, s, "step=1").ConfigureAwait(true))
            {
            }

            async Task<List<SqlCommand>> OfAsync(Func<Task> call)
            {
                commands.Clear();
                var flag = new StrongBox<bool>(true);
                Measuring.Value = flag;
                try
                {
                    await call().ConfigureAwait(false);
                }
                finally
                {
                    flag.Value = false;
                    Measuring.Value = null;
                }

                return [.. commands];
            }

            var marks = 0;
            var bytes = 0;
            var step = await OfAsync(async () =>
            {
                using var answer = await ManualAsync(client, s, "step=-1").ConfigureAwait(false);
                marks = Count(answer);
                bytes = answer.RootElement.GetRawText().Length;
            }).ConfigureAwait(true);
            var filter = await OfAsync(async () => (await QueryAsync(client, s, manual).ConfigureAwait(false)).Dispose()).ConfigureAwait(true);
            var apply = await OfAsync(async () => (await QueryAsync(client, s, plain).ConfigureAwait(false)).Dispose()).ConfigureAwait(true);
            var (reads, _, _) = await PagedOpenLoadKit.LogicalReadsAsync(database.Sql.ConnectionString, step).ConfigureAwait(true);
            results.Add((marks, step.Count, filter.Count, apply.Count, bytes, reads.GetValueOrDefault("CellFormulaOverride"), reads.Values.Sum()));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{marks} marks: step {step.Count} SQL commands, {bytes} bytes, {results[^1].MarkReads} logical reads of the marks, {results[^1].AllReads} in all; "
                + $"filter {filter.Count} commands, a plain Apply {apply.Count}"));
            output.WriteLine(string.Join(", ", reads.Select(r => $"{r.Key} {r.Value}")));
        }

        Assert.Equal([2, 40_000], results.Select(r => r.Marks));
        Assert.All(results, r => Assert.Equal((results[0].Step, results[0].Filter, results[0].Plain), (r.Step, r.Filter, r.Plain)));
        Assert.All(results, r => Assert.Equal(r.Plain + 1, r.Filter));
        Assert.All(results, r => Assert.True(r.Step <= 9, $"a step took {r.Step} SQL commands"));
        Assert.All(results, r => Assert.True(r.Bytes <= 250, $"a step answered {r.Bytes} bytes"));

        // 40,000 index entries (period, instance, row, column, kind, binding: ~40 bytes) are ~200-260 pages; the reasons, 400 bytes
        // each, would be over 2,000.
        Assert.True(results[1].MarkReads <= 600, $"the marks took {results[1].MarkReads} logical reads");
    }

    private sealed record Seeded(TestDocument Doc, List<string> Keys, Dictionary<int, string> Codes, string User)
    {
        public string Url => $"/api/v1/documents/{Doc.DocumentId}/tables/{Doc.TableInstanceId}";

        public string Code(int column) => Codes[Doc.ColumnDefIds[column]];
    }

    private Task<Seeded> SeedAsync(int rows, params (int Row, int Column)[] marks) => SeedAsync(rows, withFormula: true, marks);

    /// <summary>A table of <paramref name="rows"/> x 60 columns with manual marks; the last column has a formula, so cells can be manual.</summary>
    private async Task<Seeded> SeedAsync(int rows, bool withFormula, params (int Row, int Column)[] marks)
    {
        var (doc, keys) = await TableRowsPagingApiTests.SeedAsync(database.Sql, rows, yearly: false).ConfigureAwait(false);
        await using (var db = new TestDocumentBuilder(database.Sql.ConnectionString).CreateContext())
        {
            if (withFormula)
            {
                var formula = new FormulaDef(doc.TableDefId, FormulaScope.Column, "1 + 1", ExpressionDialect.Template);
                formula.AssignColumn(doc.ColumnDefIds[^1]);
                formula.SetAllowManualOverride(true);
                db.FormulaDefs.Add(formula);
            }

            var author = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
            foreach (var (row, column) in marks)
            {
                db.CellFormulaOverrides.Add(new CellFormulaOverride(
                    new CellAddress(doc.PeriodKey, doc.RowIds[row], doc.ColumnDefIds[column]), doc.TableInstanceId, "manual", author, Now));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return new Seeded(
            doc, keys, await TableRowsPagingApiTests.CodesAsync(database.Sql, doc).ConfigureAwait(false),
            (await TableRowsPagingApiTests.ReaderAsync(database.Sql, doc, denyColumn: false).ConfigureAwait(false)).User);
    }

    private async Task SqlAsync(Seeded s, string text)
    {
        _ = s;
        await using var connection = new SqlConnection(database.Sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = new SqlCommand(text, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task<JsonDocument> QueryAsync(HttpClient client, Seeded s, object body)
    {
        using var response = await client.PostAsJsonAsync(new Uri($"{s.Url}/query", UriKind.Relative), body).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text[..Math.Min(text.Length, 800)]}");
        return JsonDocument.Parse(text);
    }

    private static Task<JsonDocument> ManualAsync(HttpClient client, Seeded s, string query = "")
        => TableRowsPagingApiTests.GetAsync(client, $"{s.Url}/manual-cells{(query.Length == 0 ? string.Empty : "?" + query)}");

    private static async Task<(string RowKey, string ColumnCode, int Position, int Index)> StepAsync(HttpClient client, Seeded s, string query)
    {
        using var answer = await ManualAsync(client, s, query).ConfigureAwait(false);
        return Cell(answer);
    }

    private static string From((string RowKey, string ColumnCode, int Position, int Index) at, int step)
        => string.Create(CultureInfo.InvariantCulture, $"step={step}&rowKey={Uri.EscapeDataString(at.RowKey)}&columnCode={at.ColumnCode}&index={at.Index}");

    private static (string RowKey, string ColumnCode, int Position, int Index) Cell(JsonDocument answer)
    {
        var cell = answer.RootElement.GetProperty("cell");
        return (cell.GetProperty("rowKey").GetString()!, cell.GetProperty("columnCode").GetString()!,
            cell.GetProperty("position").GetInt32(), cell.GetProperty("index").GetInt32());
    }

    private static int Count(JsonDocument answer) => answer.RootElement.GetProperty("count").GetInt32();

    private static string? Token(JsonDocument answer) => answer.RootElement.GetProperty("token").GetString();

    private static List<string> Keys(JsonDocument view)
        => [.. view.RootElement.GetProperty("rowKeys").EnumerateArray().Select(k => k.GetString()!)];
}
