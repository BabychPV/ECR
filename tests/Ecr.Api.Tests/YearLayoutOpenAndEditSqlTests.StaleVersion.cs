// tests/Ecr.Api.Tests/YearLayoutOpenAndEditSqlTests.StaleVersion.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A save based on an old version of a cell is refused, whatever month the cell was opened in and whoever saves first.
/// </summary>
public sealed partial class YearLayoutOpenAndEditSqlTests
{
    private const int Dec = 209912;

    /// <summary>What the late user does with the cell.</summary>
    public enum Save
    {
        /// <summary>A new value: typing, paste, fill, undo and the page-leave request all send this.</summary>
        Value,

        /// <summary>The cell is cleared.</summary>
        Clear,
    }

    /// <summary>Both users open the row, the first saves, the second saves the same cell from what he opened.</summary>
    [Theory]
    [InlineData(Shape.Year, "M11", Nov, Jan, Save.Value, false)]
    [InlineData(Shape.Year, "M11", Jan, Nov, Save.Value, false)]
    [InlineData(Shape.Year, "Shared", Jan, Nov, Save.Value, false)]
    [InlineData(Shape.Year, "Shared", Nov, Jan, Save.Value, false)]
    [InlineData(Shape.Monthly, "M11", Nov, Jan, Save.Value, false)]
    [InlineData(Shape.Monthly, "M11", Jan, Nov, Save.Value, false)]
    [InlineData(Shape.Monthly, "Shared", Jan, Nov, Save.Value, false)]
    [InlineData(Shape.Monthly, "Shared", Nov, Jan, Save.Value, false)]
    [InlineData(Shape.Monthly, "M11", Dec, Jan, Save.Value, false)]
    [InlineData(Shape.Monthly, "M11", Nov, Jan, Save.Clear, false)]
    [InlineData(Shape.Monthly, "M11", Nov, Jan, Save.Value, true)]
    public async Task Second_save_from_an_old_version_is_refused(
        Shape shape, string column, int firstView, int secondView, Save save, bool sameUser)
    {
        var s = await ArrangeAsync(shape, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(shape);
            using var first = await SignInAsync(app, s).ConfigureAwait(true);
            using var other = sameUser ? null : await SignInAsync(app, s).ConfigureAwait(true);
            var second = other ?? first;
            var keys = await RowKeysAsync(s).ConfigureAwait(true);
            var firstRows = await OpenAsync(first, s, firstView).ConfigureAwait(true);
            var secondRows = await OpenAsync(second, s, secondView).ConfigureAwait(true);

            var saved = await SaveAsync(first, s, firstView, (firstRows[keys[0]], column, "50")).ConfigureAwait(true);
            Assert.True(saved.Status == HttpStatusCode.OK, $"{saved.Status}\n{saved.Body}\n{app.ErrorsText}");
            var late = await SaveAsync(
                second, s, secondView, (secondRows[keys[0]], column, save == Save.Clear ? null : "60")).ConfigureAwait(true);

            var stored = await StoredInRowAsync(s, keys[0], column).ConfigureAwait(true);
            Assert.True(
                late.Status == HttpStatusCode.Conflict && stored == 50m,
                $"second save: {(int)late.Status}, stored {stored?.ToString("0.##", CultureInfo.InvariantCulture) ?? "nothing"} instead of 50");
            Assert.Contains("ECR-CELL-0409", late.Body, StringComparison.Ordinal);
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>Two rows in one request, only the second is out of date: nothing of the request is stored.</summary>
    [Fact]
    public async Task One_old_row_refuses_the_whole_request()
    {
        var s = await ArrangeAsync(Shape.Monthly, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Monthly);
            using var first = await SignInAsync(app, s).ConfigureAwait(true);
            using var second = await SignInAsync(app, s).ConfigureAwait(true);
            var keys = await RowKeysAsync(s).ConfigureAwait(true);
            var november = await OpenAsync(first, s, Nov).ConfigureAwait(true);
            var january = await OpenAsync(second, s, Jan).ConfigureAwait(true);

            var saved = await SaveAsync(first, s, Nov, (november[keys[1]], "M11", "50")).ConfigureAwait(true);
            Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
            var late = await SaveAsync(
                second, s, Jan, (january[keys[0]], "M11", "61"), (january[keys[1]], "M11", "62")).ConfigureAwait(true);

            Assert.Equal(
                (HttpStatusCode.Conflict, 11m, 50m),
                (late.Status, await StoredInRowAsync(s, keys[0], "M11").ConfigureAwait(true),
                    await StoredInRowAsync(s, keys[1], "M11").ConfigureAwait(true)));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// What must not change: different cells of one row from two months both succeed, from one month the second is refused
    /// (the version is of the row), and a user's own next edit succeeds.
    /// </summary>
    [Theory]
    [InlineData(Nov, Jan, HttpStatusCode.OK)]
    [InlineData(Dec, Jan, HttpStatusCode.OK)]
    [InlineData(Jan, Jan, HttpStatusCode.Conflict)]
    public async Task Different_cells_of_a_row_behave_as_before(int firstView, int secondView, HttpStatusCode expected)
    {
        var s = await ArrangeAsync(Shape.Monthly, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Monthly);
            using var first = await SignInAsync(app, s).ConfigureAwait(true);
            using var second = await SignInAsync(app, s).ConfigureAwait(true);
            var key = (await RowKeysAsync(s).ConfigureAwait(true))[0];
            var firstRows = await OpenAsync(first, s, firstView).ConfigureAwait(true);
            var secondRows = await OpenAsync(second, s, secondView).ConfigureAwait(true);

            var saved = await SaveAsync(first, s, firstView, (firstRows[key], "M11", "50")).ConfigureAwait(true);
            Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
            Assert.Equal(
                expected, (await SaveAsync(second, s, secondView, (secondRows[key], "Shared", "60")).ConfigureAwait(true)).Status);

            if (expected == HttpStatusCode.OK)
            {
                // The page keeps what the user typed ("50", not the stored "50.0000000000000000") and the version of the answer.
                var next = await SaveAsync(
                    first, s, firstView, (After(firstRows[key], saved.Body, s, "M11", "50"), "M11", "51")).ConfigureAwait(true);
                Assert.True(next.Status == HttpStatusCode.OK, next.Body);
            }
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The refusal names the cell and both values; with the value it named the user may insist.</summary>
    [Theory]
    [InlineData(Nov, Jan)]
    [InlineData(Jan, Jan)]
    public async Task Refusal_names_both_values_and_the_user_can_keep_his_own(int firstView, int secondView)
    {
        var s = await ArrangeAsync(Shape.Year, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            var mine = (await OpenAsync(client, s, secondView).ConfigureAwait(true))[s.RowKey];
            var theirs = (await OpenAsync(client, s, firstView).ConfigureAwait(true))[s.RowKey];

            Assert.Equal(HttpStatusCode.OK, (await SaveAsync(client, s, firstView, (theirs, "M11", "50")).ConfigureAwait(true)).Status);
            var refused = await SaveAsync(client, s, secondView, (mine, "M11", "60")).ConfigureAwait(true);

            Assert.True(refused.Status == HttpStatusCode.Conflict, refused.Body);
            var conflict = Assert.Single(FindConflicts(JsonDocument.Parse(refused.Body).RootElement).EnumerateArray());
            Assert.Equal(s.Codes["M11"], conflict.GetProperty("columnCode").GetString());
            Assert.Equal("60", conflict.GetProperty("yourValue").ToString());
            Assert.Equal(50m, decimal.Parse(conflict.GetProperty("theirValue").ToString(), CultureInfo.InvariantCulture));
            Assert.Equal(s.UserName, conflict.GetProperty("theirUser").GetString());

            var kept = await SendAsync(client, s, secondView, [(JsonSerializer.SerializeToElement(new
            {
                rowKey = s.RowKey,
                rowVersion = conflict.GetProperty("currentVersion").GetString(),
            }), "M11", new { columnCode = s.Codes["M11"], value = "60", expected = new { value = conflict.GetProperty("theirValue") } })])
                .ConfigureAwait(true);
            Assert.True(kept.Status == HttpStatusCode.OK, kept.Body);
            Assert.Equal(60m, await StoredInRowAsync(s, s.RowKey, "M11").ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>A save that does not say what it saw: refused only where the row version says nothing about the cell.</summary>
    [Fact]
    public async Task Without_the_value_seen_only_a_cell_of_another_month_is_refused()
    {
        var s = await ArrangeAsync(Shape.Year, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);

            async Task<(HttpStatusCode Status, string Body)> SaveOldWayAsync(string column)
            {
                var row = (await OpenAsync(client, s, Jan).ConfigureAwait(false))[s.RowKey];
                return await SendAsync(client, s, Jan, [(row, column, new { columnCode = s.Codes[column], value = "60" })]).ConfigureAwait(false);
            }

            Assert.Equal(HttpStatusCode.OK, (await SaveOldWayAsync("M1").ConfigureAwait(true)).Status);
            Assert.Equal(HttpStatusCode.OK, (await SaveOldWayAsync("Shared").ConfigureAwait(true)).Status);

            var refused = await SaveOldWayAsync("M11").ConfigureAwait(true);
            Assert.True(refused.Status == HttpStatusCode.Conflict, refused.Body);
            Assert.Contains("ECR-CELL-0409", refused.Body, StringComparison.Ordinal);
            Assert.Contains("Reload the page", refused.Body, StringComparison.Ordinal);
            Assert.Equal(11m, await StoredInRowAsync(s, s.RowKey, "M11").ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>Changed and changed back is not a conflict; saving what the cell already holds loses nothing.</summary>
    [Fact]
    public async Task A_value_that_came_back_and_an_equal_value_are_not_conflicts()
    {
        var s = await ArrangeAsync(Shape.Monthly, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Monthly);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            var january = (await OpenAsync(client, s, Jan).ConfigureAwait(true))[s.RowKey];
            foreach (var value in new[] { "50", "11" })
            {
                var november = (await OpenAsync(client, s, Nov).ConfigureAwait(true))[s.RowKey];
                Assert.Equal(HttpStatusCode.OK, (await SaveAsync(client, s, Nov, (november, "M11", value)).ConfigureAwait(true)).Status);
            }

            Assert.Equal(HttpStatusCode.OK, (await SaveAsync(client, s, Jan, (january, "M11", "60")).ConfigureAwait(true)).Status);

            var december = (await OpenAsync(client, s, Dec).ConfigureAwait(true))[s.RowKey];
            january = (await OpenAsync(client, s, Jan).ConfigureAwait(true))[s.RowKey];
            Assert.Equal(HttpStatusCode.OK, (await SaveAsync(client, s, Jan, (january, "M11", "70")).ConfigureAwait(true)).Status);
            Assert.Equal(HttpStatusCode.OK, (await SaveAsync(client, s, Dec, (december, "M11", "70.0")).ConfigureAwait(true)).Status);
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>AC-D: both save the same cell at the same moment from two months that do not own it: exactly one wins.</summary>
    [Theory]
    [InlineData(Shape.Year)]
    [InlineData(Shape.Monthly)]
    public async Task Of_two_saves_of_one_cell_from_two_months_exactly_one_wins(Shape shape)
    {
        var s = await ArrangeAsync(shape, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(shape);
            using var first = await SignInAsync(app, s).ConfigureAwait(true);
            using var second = await SignInAsync(app, s).ConfigureAwait(true);
            var instances = new[] { await InstanceAsync(s, Jan).ConfigureAwait(true), await InstanceAsync(s, Dec).ConfigureAwait(true) };

            for (var round = 1; round <= Rounds; round++)
            {
                var january = await RowAsync(first, app, s, instances[0]).ConfigureAwait(true);
                var december = await RowAsync(second, app, s, instances[1]).ConfigureAwait(true);
                var values = new[] { 5000m + round, 6000m + round };
                var answers = await TogetherAsync(
                    () => PatchAsync(first, s, instances[0], Jan, january, ("M11", values[0])),
                    () => PatchAsync(second, s, instances[1], Dec, december, ("M11", values[1]))).ConfigureAwait(true);

                var statuses = $"round {round}: {answers[0].Status}, {answers[1].Status}\n{answers[0].Body}\n{answers[1].Body}\n{app.ErrorsText}";
                Assert.True(answers.Count(a => a.Status == HttpStatusCode.OK) == 1, statuses);
                Assert.True(answers.Count(a => a.Status == HttpStatusCode.Conflict) == 1, statuses);
                Assert.Equal(
                    values[answers[0].Status == HttpStatusCode.OK ? 0 : 1],
                    await StoredInRowAsync(s, s.RowKey, "M11").ConfigureAwait(true));
            }

            Assert.DoesNotContain(app.ServerErrors, e => e.Contains("deadlock", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The same value from two months at the same moment (a repeat while the first save is still committing): both succeed,
    /// and the journal holds one change, not a second one over a value that was already there.
    /// </summary>
    [Fact]
    public async Task Two_equal_saves_at_the_same_moment_are_no_conflict()
    {
        var s = await ArrangeAsync(Shape.Year, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var first = await SignInAsync(app, s).ConfigureAwait(true);
            using var second = await SignInAsync(app, s).ConfigureAwait(true);
            var (jan, dec) = (await InstanceAsync(s, Jan).ConfigureAwait(true), await InstanceAsync(s, Dec).ConfigureAwait(true));

            for (var round = 1; round <= Rounds; round++)
            {
                var january = await RowAsync(first, app, s, jan).ConfigureAwait(true);
                var december = await RowAsync(second, app, s, dec).ConfigureAwait(true);
                var value = 7000m + round;
                var answers = await TogetherAsync(
                    () => PatchAsync(first, s, jan, Jan, january, ("M11", value)),
                    () => PatchAsync(second, s, dec, Dec, december, ("M11", value))).ConfigureAwait(true);

                Assert.All(answers, a => Assert.True(a.Status == HttpStatusCode.OK, $"round {round}: {a.Status}\n{a.Body}"));
            }

            await using var db = s.Builder.CreateContext();
            var column = s.Ids["M11"];
            var changes = await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.CellChange WHERE DocumentId = {s.Doc.DocumentId} AND ColumnDefId = {column}")
                .SingleAsync().ConfigureAwait(true);
            Assert.Equal(Rounds, changes);
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// AC-P: the check costs no command of its own - the values are read by the command that locks the row. The number is the
    /// one measured before the check, for the same warm save of one cell of another month.
    /// </summary>
    [Fact]
    public async Task The_check_adds_no_command_to_a_save()
    {
        const int MaxCommands = 40;
        var s = await ArrangeAsync(Shape.Year, calculated: true, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year, databaseQueue: true);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            List<Command> commands = [];
            for (var round = 1; round <= 3; round++)
            {
                var row = (await OpenAsync(client, s, Jan).ConfigureAwait(true))[s.RowKey];
                commands = await RecordAsync(async () =>
                {
                    var saved = await SaveAsync(client, s, Jan, (row, "M11", $"6{round}")).ConfigureAwait(false);
                    Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
                }).ConfigureAwait(true);
            }

            // SaveAsync itself looks the instance up once.
            var own = commands.Count - 1;
            output.WriteLine($"Commands of one save: {own}.");
            Assert.InRange(own, 1, MaxCommands);
            Assert.Single(commands, c => c.Text.Contains("INTO @touched", StringComparison.Ordinal)
                                         && c.Text.Contains("JOIN doc.CellValue", StringComparison.Ordinal));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Every column type, through a month that does not own the cell: what the slice gave is accepted as the value seen, and
    /// a value changed since is not.
    /// </summary>
    [Fact]
    public async Task Every_type_is_compared_by_its_stored_value()
    {
        var s = await ArrangeAsync(Shape.Year, calculated: false, MethodologyEngine.Script, typed: true).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            object Entry(int index) => s.Ids[$"Entry{index}"];
            object Unit(int index) => s.Ids[$"Unit{index}"];

            foreach (var (column, a, b, c) in new (string, object, object, object)[]
                     {
                         ("Shared", "0.1000000000000001", "0.1000000000000002", "3"),
                         ("Text", "0012", "12", "x"),
                         ("Date", "2026-09-15", "2026-09-16", "2026-09-17"),
                         ("Lookup", Entry(1), Entry(2), Entry(1)),
                         ("Unit", Unit(1), Unit(2), Unit(1)),
                         ("Bool", true, false, true),
                     })
            {
                async Task<HttpStatusCode> FromAsync(int view, object value, JsonElement? row = null)
                {
                    row ??= (await OpenAsync(client, s, view).ConfigureAwait(false))[s.RowKey];
                    var answer = await SaveAsync(client, s, view, (row.Value, column, value)).ConfigureAwait(false);
                    Assert.True(answer.Status is HttpStatusCode.OK or HttpStatusCode.Conflict, $"{column}: {answer.Body}");
                    return answer.Status;
                }

                Assert.True(await FromAsync(Nov, a).ConfigureAwait(true) == HttpStatusCode.OK, $"{column}: over an empty cell");
                var old = (await OpenAsync(client, s, Nov).ConfigureAwait(true))[s.RowKey];
                Assert.True(await FromAsync(Dec, b).ConfigureAwait(true) == HttpStatusCode.OK, $"{column}: over the value of the slice");
                Assert.True(await FromAsync(Nov, c, old).ConfigureAwait(true) == HttpStatusCode.Conflict, $"{column}: over an old value");
            }
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A manual value instead of a formula: over the computed one - always (nobody typed it), over a manual one somebody has
    /// put meanwhile - refused.
    /// </summary>
    [Fact]
    public async Task A_manual_value_over_a_formula_does_not_overwrite_another_manual_one()
    {
        var s = await ArrangeAsync(Shape.Year, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, $"[{s.Codes["M11"]}] * 7", ExpressionDialect.Template);
                formula.AssignColumn(s.Ids["F11"]);
                formula.SetAllowManualOverride(true);
                db.FormulaDefs.Add(formula);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            var january = (await OpenAsync(client, s, Jan).ConfigureAwait(true))[s.RowKey];
            var december = (await OpenAsync(client, s, Dec).ConfigureAwait(true))[s.RowKey];

            Task<(HttpStatusCode Status, string Body)> OverrideAsync(int view, JsonElement row, string value)
                => SendAsync(client, s, view, [(row, "F11", new
                {
                    columnCode = s.Codes["F11"], value, overrideReason = "measured", expected = new { value = Seen(row, s.Codes["F11"]) },
                })]);

            var first = await OverrideAsync(Jan, january, "50").ConfigureAwait(true);
            Assert.True(first.Status == HttpStatusCode.OK, first.Body);
            var second = await OverrideAsync(Dec, december, "60").ConfigureAwait(true);
            Assert.True(second.Status == HttpStatusCode.Conflict, $"{second.Status}\n{second.Body}");
            Assert.Equal(50m, await StoredInRowAsync(s, s.RowKey, "F11").ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    private static JsonElement FindConflicts(JsonElement problem)
    {
        if (problem.TryGetProperty("conflicts", out var direct))
        {
            return direct;
        }

        return problem.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Object)
            .Select(p => p.Value.TryGetProperty("conflicts", out var inner) ? inner : (JsonElement?)null)
            .First(c => c is not null)!.Value;
    }

    private static async Task AddTypedColumnsAsync(EcrDbContext db, TestDocument doc, Dictionary<string, int> ids)
    {
        var registry = new RegistryDef(
            EcrCode.Create($"SEEN_{Guid.NewGuid():N}"[..20]), Name("Seen"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        for (var i = 1; i <= 2; i++)
        {
            var entry = new RegistryEntry(registry.Id, EcrCode.Create($"E{i}"), Name($"Entry {i}"));
            db.RegistryEntries.Add(entry);
            await db.SaveChangesAsync().ConfigureAwait(false);
            ids[$"Entry{i}"] = (int)entry.Id;
        }

        var units = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).Take(2).ToListAsync().ConfigureAwait(false);
        (ids["Unit1"], ids["Unit2"]) = (units[0], units[1]);

        foreach (var (alias, type) in new[]
                 {
                     ("Date", CellDataType.Date), ("Lookup", CellDataType.Lookup), ("Unit", CellDataType.Unit), ("Bool", CellDataType.Bool),
                 })
        {
            var column = new ColumnDef(doc.TableDefId, EcrCode.Create($"{alias}_{doc.TableDefId}"), Name(alias), 200 + (int)type, type);
            db.ColumnDefs.Add(column);
            if (type == CellDataType.Lookup)
            {
                db.Entry(column).Property(c => c.LookupRegistryDefId).CurrentValue = registry.Id;
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            ids[alias] = column.Id;
        }

        static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
    }

    private static async Task<List<string>> RowKeysAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == Jan && r.TableInstanceId == s.Doc.TableInstanceId)
            .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync().ConfigureAwait(false);
    }

    private static async Task<long> InstanceAsync(Scenario s, int view)
    {
        await using var db = s.Builder.CreateContext();
        return await db.TableInstances.AsNoTracking()
            .Where(i => i.PeriodKeyValue == view && i.DocumentId == s.Doc.DocumentId).Select(i => i.Id).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>What the user holds after opening the table in this month: rows by key.</summary>
    private static async Task<Dictionary<string, JsonElement>> OpenAsync(HttpClient client, Scenario s, int view)
    {
        var text = await client.GetStringAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{await InstanceAsync(s, view).ConfigureAwait(false)}", UriKind.Relative))
            .ConfigureAwait(false);
        return JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray()
            .ToDictionary(r => r.GetProperty("rowKey").GetString()!, r => r.Clone());
    }

    /// <summary>The row in the page after an own save: the typed value and the version from the answer.</summary>
    private static JsonElement After(JsonElement row, string answer, Scenario s, string column, string typed)
    {
        var key = row.GetProperty("rowKey").GetString()!;
        var cells = row.GetProperty("cells").EnumerateObject().ToDictionary(c => c.Name, c => (object?)c.Value);
        cells[s.Codes[column]] = typed;
        return JsonSerializer.SerializeToElement(new
        {
            rowKey = key,
            rowVersion = JsonDocument.Parse(answer).RootElement.GetProperty("rowVersions").GetProperty(key).GetString(),
            cells,
        });
    }

    private static Task<(HttpStatusCode Status, string Body)> SaveAsync(
        HttpClient client, Scenario s, int view, params (JsonElement Row, string Column, object? Value)[] cells)
        => SendAsync(client, s, view, cells.Select(c => (c.Row, c.Column, (object)new
        {
            columnCode = s.Codes[c.Column],
            value = c.Value,
            expected = new { value = Seen(c.Row, s.Codes[c.Column]) },
        })));

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpClient client, Scenario s, int view, IEnumerable<(JsonElement Row, string Column, object Cell)> cells)
    {
        using var response = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = await InstanceAsync(s, view).ConfigureAwait(false),
                periodKey = view,
                origin = "UserEdit",
                rows = cells.Select(c => new
                {
                    rowKey = c.Row.GetProperty("rowKey").GetString(),
                    baseVersion = c.Row.GetProperty("rowVersion").GetString(),
                    cells = new[] { c.Cell },
                }).ToArray(),
            }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>The number of the cell, in whichever month it lies; more than one month is an error.</summary>
    private static async Task<decimal?> StoredInRowAsync(Scenario s, string rowKey, string column)
    {
        await using var db = s.Builder.CreateContext();
        var columnId = s.Ids[column];
        return await (
                from cell in db.CellValues.AsNoTracking()
                where cell.ColumnDefId == columnId
                join row in db.TableRows.AsNoTracking()
                    on new { P = cell.PeriodKeyValue, R = cell.TableRowId } equals new { P = row.PeriodKeyValue, R = row.Id }
                where row.RowKeyValue == rowKey
                select cell.ValueNumeric)
            .SingleOrDefaultAsync().ConfigureAwait(false);
    }
}
