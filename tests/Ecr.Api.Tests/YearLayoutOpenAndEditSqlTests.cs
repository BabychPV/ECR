// tests/Ecr.Api.Tests/YearLayoutOpenAndEditSqlTests.cs
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// SQL of opening a table and of editing one cell when months live in columns: opening reads no formula cell it does
/// not return, and the row claim of an edit always names the partition of its row, also when every edited cell belongs
/// to another month. The rows shown and the outcome of concurrent edits stay the same.
/// </summary>
/// <remarks>
/// A database of its own: all far months share the last partition, so the rows of other tests can make its index a level deeper between two
/// measurements, and the claim of a row reads a page more.
/// </remarks>
[Collection(SqlServerOwnCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class YearLayoutOpenAndEditSqlTests(SqlServerFixture sql, ITestOutputHelper output) : IClassFixture<SqlServerFixture>
{
    /// <summary>How the template keeps the months of a year.</summary>
    public enum Shape
    {
        /// <summary>One year layout with month columns.</summary>
        Year,

        /// <summary>A copy per month whose tables have months in columns.</summary>
        Monthly,

        /// <summary>One year layout; the table is of the kind "one instance per period", so the year keeps it once.</summary>
        YearOneInstance,
    }

    private const string Password = "Year-Open-Edit-Sql-2026!";
    private const string FlagVariable = "ECR_Collection__MonthColumnRouting";
    private const string Output = "OUT_OPEN";
    private const int Jan = 209901;
    private const int Nov = 209911;
    private const int Rounds = 20;

    private static readonly DateTime Now = new(2026, 11, 14, 10, 0, 0, DateTimeKind.Utc);

    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>Content of the slice: identical before and after the change, for every shape and engine.</summary>
    [Theory]
    [InlineData(Shape.Year, true, MethodologyEngine.Script)]
    [InlineData(Shape.Year, true, MethodologyEngine.Formulas)]
    [InlineData(Shape.Year, false, MethodologyEngine.Script)]
    [InlineData(Shape.Monthly, true, MethodologyEngine.Script)]
    [InlineData(Shape.Monthly, true, MethodologyEngine.Formulas)]
    [InlineData(Shape.Monthly, false, MethodologyEngine.Script)]
    public async Task Slice_shows_the_same_numbers(Shape shape, bool calculated, MethodologyEngine engine)
    {
        var s = await ArrangeAsync(shape, calculated, engine).ConfigureAwait(true);
        try
        {
            using var app = Boot(shape);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);

            var cells = (await RowAsync(client, app, s, s.Doc.TableInstanceId).ConfigureAwait(true)).GetProperty("cells");

            // Entered month column: the owner month, in both shapes.
            Assert.Equal(11m, Number(cells, s.Codes["M11"]));

            if (!calculated)
            {
                Assert.False(cells.TryGetProperty(s.Codes["F11"], out _));
                return;
            }

            // The year layout takes calculated numbers and formula cells from the owner month; monthly copies show their own.
            Assert.Equal(999m, Number(cells, s.Codes["CC1"]));
            Assert.Equal(shape == Shape.Year ? 111m : 999m, Number(cells, s.Codes["CC11"]));
            Assert.Equal(shape == Shape.Year ? 77m : null, Number(cells, s.Codes["F11"]));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>AC-P (a): the formula cells of the owner months were read and thrown away on every open.</summary>
    [Fact]
    public async Task Opening_a_table_does_not_read_formula_cells_it_never_returns()
    {
        var s = await ArrangeAsync(Shape.Year, calculated: true, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);

            var commands = await RecordAsync(async () =>
            {
                using var response = await client.GetAsync(new Uri(
                    $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/compact", UriKind.Relative))
                    .ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}\n{body}\n{app.ErrorsText}");
            }).ConfigureAwait(true);

            // The recorder sees the owner numbers of this very path, so "none" below is not an empty recording.
            Assert.Contains(commands, c => c.Text.Contains("calc.CalculationResult", StringComparison.Ordinal));
            var wasted = commands
                .Where(c => c.Text.Contains("doc.CellValue", StringComparison.Ordinal)
                            && c.Text.Contains("IsCalculated = 1", StringComparison.Ordinal))
                .ToList();
            Assert.True(wasted.Count == 0, $"Formula cell reads while opening a table: {wasted.Count}.\n{wasted.FirstOrDefault()?.Text}");
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>AC-P (b): the claim names its partition, so its price does not depend on other documents.</summary>
    [Theory]
    [InlineData(Shape.Year)]
    [InlineData(Shape.Monthly)]
    public async Task Claim_of_a_row_edited_only_in_another_month_names_its_period(Shape shape)
    {
        var s = await ArrangeAsync(shape, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        var others = new List<TestDocument>();
        try
        {
            using var app = Boot(shape);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);

            async Task<Command> ClaimAsync(decimal value)
            {
                var row = await RowAsync(client, app, s, s.Doc.TableInstanceId).ConfigureAwait(false);
                var commands = await RecordAsync(async () =>
                {
                    using var response = await PatchAsync(client, s, s.Doc.TableInstanceId, Jan, row, ("M11", value))
                        .ConfigureAwait(false);
                    Assert.True(
                        response.StatusCode == HttpStatusCode.OK,
                        $"{response.StatusCode}\n{await response.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
                }).ConfigureAwait(false);

                return Assert.Single(commands, c => c.Text.Contains("r.RowVersion = source.RowVersion", StringComparison.Ordinal));
            }

            var claim = await ClaimAsync(12m).ConfigureAwait(true);
            others.Add(await NeighbourAsync().ConfigureAwait(true));
            var few = await ClaimReadsAsync(claim, s.Doc.RowIds[0]).ConfigureAwait(true);
            while (others.Count < 20)
            {
                others.Add(await NeighbourAsync().ConfigureAwait(true));
            }

            var many = await ClaimReadsAsync(claim, s.Doc.RowIds[0]).ConfigureAwait(true);
            output.WriteLine($"{shape}: TableRow reads of one claim: {few} next to 1 document, {many} next to 20.");

            Assert.True(
                claim.Text.Contains("r.PeriodKey = @pk", StringComparison.Ordinal),
                $"The claim has no period: {few} reads next to 1 document, {many} next to 20.\n{claim.Text}");
            Assert.Equal(Jan, claim.Parameters.Single(p => p.Name == "@pk").Value);
            Assert.Equal(few, many);
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// AC-D: two users start from the same version of a row and edit different months of it at the same moment. Exactly
    /// one wins, the other gets <c>ECR-CELL-0409</c>, and nothing of the loser is stored.
    /// </summary>
    [Theory]
    [InlineData(Shape.Year)]
    [InlineData(Shape.Monthly)]
    public async Task Two_users_editing_different_months_of_a_row_one_wins_and_the_other_gets_409(Shape shape)
    {
        var s = await ArrangeAsync(shape, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(shape);
            using var first = await SignInAsync(app, s).ConfigureAwait(true);
            using var second = await SignInAsync(app, s).ConfigureAwait(true);

            for (var round = 1; round <= Rounds; round++)
            {
                var row = await RowAsync(first, app, s, s.Doc.TableInstanceId).ConfigureAwait(true);
                var before = (M11: await StoredAsync(s, "M11", Nov).ConfigureAwait(true), M12: await StoredAsync(s, "M12", 209912).ConfigureAwait(true));
                var (m11, m12) = (1000m + round, 2000m + round);

                var answers = await TogetherAsync(
                    () => PatchAsync(first, s, s.Doc.TableInstanceId, Jan, row, ("M11", m11)),
                    () => PatchAsync(second, s, s.Doc.TableInstanceId, Jan, row, ("M12", m12))).ConfigureAwait(true);

                var statuses = $"round {round}: {answers[0].Status}, {answers[1].Status}\n{answers[0].Body}\n{answers[1].Body}\n{app.ErrorsText}";
                Assert.True(answers.Count(a => a.Status == HttpStatusCode.OK) == 1, statuses);
                var refused = Assert.Single(answers, a => a.Status != HttpStatusCode.OK);
                Assert.True(refused.Status == HttpStatusCode.Conflict, statuses);
                Assert.Contains("ECR-CELL-0409", refused.Body, StringComparison.Ordinal);

                var firstWon = answers[0].Status == HttpStatusCode.OK;
                Assert.Equal(firstWon ? m11 : before.M11, await StoredAsync(s, "M11", Nov).ConfigureAwait(true));
                Assert.Equal(firstWon ? before.M12 : m12, await StoredAsync(s, "M12", 209912).ConfigureAwait(true));
            }
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// AC-D: the same row opened in two months, each user editing a cell the other month owns. Every row of one request is
    /// claimed or touched by the other in the opposite role, so a changed lock order would show up as a deadlock (500).
    /// </summary>
    [Fact]
    public async Task Crossed_edits_from_two_months_never_deadlock()
    {
        var s = await ArrangeAsync(Shape.Monthly, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Monthly);
            using var first = await SignInAsync(app, s).ConfigureAwait(true);
            using var second = await SignInAsync(app, s).ConfigureAwait(true);

            for (var round = 1; round <= Rounds; round++)
            {
                var january = await RowAsync(first, app, s, s.Doc.TableInstanceId).ConfigureAwait(true);
                var november = await RowAsync(second, app, s, s.NovemberInstanceId).ConfigureAwait(true);

                var answers = await TogetherAsync(
                    () => PatchAsync(first, s, s.Doc.TableInstanceId, Jan, january, ("M11", 3000m + round)),
                    () => PatchAsync(second, s, s.NovemberInstanceId, Nov, november, ("M1", 4000m + round))).ConfigureAwait(true);

                Assert.All(answers, a => Assert.True(
                    a.Status is HttpStatusCode.OK or HttpStatusCode.Conflict, $"round {round}: {a.Status}\n{a.Body}\n{app.ErrorsText}"));
                Assert.Contains(answers, a => a.Status == HttpStatusCode.OK);
            }

            Assert.DoesNotContain(app.ServerErrors, e => e.Contains("deadlock", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private sealed record Scenario(
        TestDocumentBuilder Builder, TestDocument Doc, long NovemberInstanceId, string RowKey, string UserName,
        Dictionary<string, string> Codes, Dictionary<string, int> Ids);

    private sealed record Command(string Text, IReadOnlyList<(string Name, object? Value, SqlDbType Type, int Size)> Parameters);

    /// <summary>The application; <paramref name="databaseQueue"/> - as installations run it, and as the ceilings of a save are meant.</summary>
    private EcrApiFactory Boot(Shape shape, TimeSpan? revisionWindow = null, bool databaseQueue = false)
    {
        // The year layout routes by the version registry; monthly copies only by the installation flag.
        Environment.SetEnvironmentVariable(FlagVariable, shape == Shape.Monthly ? "true" : "false");
        try
        {
            var app = new EcrApiFactory(sql, stampCacheSeconds: 300, revisionWindow: revisionWindow)
            {
                Settings = databaseQueue ? new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" } : [],
            };
            app.Server.PreserveExecutionContext = true;
            return app;
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, Scenario s)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = s.UserName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>SQL of the action itself: background jobs of the host are not recorded.</summary>
    private static async Task<List<Command>> RecordAsync(Func<Task> action)
    {
        var commands = new ConcurrentQueue<Command>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true })
            {
                return false;
            }

            commands.Enqueue(new Command(
                command.CommandText,
                [.. command.Parameters.Cast<DbParameter>().OfType<SqlParameter>()
                    .Select(p => (p.ParameterName, p.Value, p.SqlDbType, p.Size))]));
            return true;
        });

        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            flag.Value = false;
            Measuring.Value = null;
        }

        counter.AssertObserved();
        return [.. commands];
    }

    private static async Task<(HttpStatusCode Status, string Body)[]> TogetherAsync(params Func<Task<HttpResponseMessage>>[] calls)
    {
        using var start = new SemaphoreSlim(0);
        var running = calls.Select(call => Task.Run(async () =>
        {
            await start.WaitAsync().ConfigureAwait(false);
            using var response = await call().ConfigureAwait(false);
            return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        })).ToArray();
        start.Release(calls.Length);
        return await Task.WhenAll(running).ConfigureAwait(false);
    }

    private static decimal? Number(JsonElement cells, string code)
        => cells.TryGetProperty(code, out var value) && value.ValueKind != JsonValueKind.Null
            ? decimal.Parse(
                value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText(), CultureInfo.InvariantCulture)
            : null;

    private static async Task<JsonElement> RowAsync(HttpClient client, EcrApiFactory app, Scenario s, long instanceId)
    {
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{instanceId}", UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}\n{text}\n{app.ErrorsText}");
        return JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray()
            .First(r => r.GetProperty("rowKey").GetString() == s.RowKey).Clone();
    }

    private static Task<HttpResponseMessage> PatchAsync(
        HttpClient client, Scenario s, long instanceId, int period, JsonElement row, (string Alias, decimal Value) cell)
        => client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = instanceId,
                periodKey = period,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKey,
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        cells = new[]
                        {
                            new
                            {
                                columnCode = s.Codes[cell.Alias],
                                value = (object)cell.Value.ToString(CultureInfo.InvariantCulture),
                                expected = new { value = Seen(row, s.Codes[cell.Alias]) },
                            },
                        },
                    },
                },
            });

    /// <summary>The raw value of the cell in the opened row, as the page keeps it.</summary>
    private static JsonElement? Seen(JsonElement row, string code)
        => row.GetProperty("cells").TryGetProperty(code, out var value) ? value : null;

    private static async Task<decimal?> StoredAsync(Scenario s, string alias, int period)
    {
        await using var db = s.Builder.CreateContext();
        var column = s.Ids[alias];
        return await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == period && c.ColumnDefId == column)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(false);
    }

    /// <summary>Another document with rows in the same month (its own template and project).</summary>
    private Task<TestDocument> NeighbourAsync()
        => new TestDocumentBuilder(sql.ConnectionString).BuildAsync(Jan, columnCount: 1, rowCount: 200);

    /// <summary>
    /// Replays the claim against the current version of the row in a transaction that is rolled back; logical reads of
    /// <c>doc.TableRow</c>.
    /// </summary>
    private async Task<long> ClaimReadsAsync(Command claim, long rowId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync().ConfigureAwait(false);
        await using var current = connection.CreateCommand();
        current.Transaction = transaction;
        current.CommandText = $"SELECT RowVersion FROM doc.TableRow WHERE PeriodKey = {Jan} AND Id = @id;";
        current.Parameters.Add("@id", SqlDbType.BigInt).Value = rowId;
        var version = (byte[])(await current.ExecuteScalarAsync().ConfigureAwait(false))!;

        await using var replay = connection.CreateCommand();
        replay.Transaction = transaction;
        replay.CommandText = $"SET STATISTICS IO ON;\n{claim.Text}\nSET STATISTICS IO OFF;";
        foreach (var (name, value, type, size) in claim.Parameters)
        {
            replay.Parameters.Add(name, type, size).Value = name == "@v0" ? version : value ?? DBNull.Value;
        }

        // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
        await replay.ExecuteNonQueryAsync().ConfigureAwait(false);
        await transaction.RollbackAsync().ConfigureAwait(false);

        var reads = messages
            .SelectMany(m => Regex.Matches(
                m, @"'TableRow'\.[^\r\n]*?logical reads\s+(\d+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)))
            .Select(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
        Assert.NotEmpty(reads);
        return reads.Sum();
    }

    private static async Task CleanUpAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE calc.CalculationRun SET Status = 'Superseded' WHERE ProjectId = {s.Doc.ProjectId} AND Status <> 'Superseded'")
            .ConfigureAwait(false);
        await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId]).ConfigureAwait(false);
    }

    /// <summary>
    /// A document opened in January with an instance in November and December, every month open. With
    /// <paramref name="calculated"/>: result columns of months 1 and 11 (999 in the January run, 111 in the November
    /// run) and a formula column of month 11 whose cell lives in November (77).
    /// </summary>
    private async Task<Scenario> ArrangeAsync(Shape shape, bool calculated, MethodologyEngine engine, bool typed = false)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Jan, columnCount: 2, rowCount: 2, rowMode: TableRowMode.Mixed,
            layoutKind: shape == Shape.YearOneInstance ? TableLayoutKind.PerPeriodInstance : TableLayoutKind.MonthsInColumns,
            monthColumns: 12).ConfigureAwait(false);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var userName = $"yoe_{tag}";
        var ids = new Dictionary<string, int>();
        var methodologyVersionId = 0;

        await using (var db = builder.CreateContext())
        {
            foreach (var (alias, month, type) in new[]
                     {
                         ("CC1", 1, CellDataType.Calculated), ("CC11", 11, CellDataType.Calculated), ("F11", 11, CellDataType.Formula),
                     })
            {
                if (!calculated && type == CellDataType.Calculated)
                {
                    continue;
                }

                var column = new ColumnDef(
                    doc.TableDefId, EcrCode.Create($"{alias}_{doc.TableDefId}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = alias }), 100 + ids.Count, type);
                column.SetMonth(true, (byte)month);
                db.ColumnDefs.Add(column);
                await db.SaveChangesAsync().ConfigureAwait(false);
                ids[alias] = column.Id;
            }

            if (typed)
            {
                await AddTypedColumnsAsync(db, doc, ids).ConfigureAwait(false);
            }

            if (calculated)
            {
                var methodology = new Methodology(
                    EcrCode.Create($"YOE{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Open and edit" }));
                db.Methodologies.Add(methodology);
                await db.SaveChangesAsync().ConfigureAwait(false);
                var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, engine);
                db.MethodologyVersions.Add(version);
                db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, ids["CC1"], methodology.Id, Output, "{}"));
                db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, ids["CC11"], methodology.Id, Output, "{}"));
                await db.SaveChangesAsync().ConfigureAwait(false);
                methodologyVersionId = version.Id;
            }

            if (shape != Shape.Monthly)
            {
                var template = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId).ConfigureAwait(false);
                db.Entry(template).Property(v => v.Layout).CurrentValue = TemplateLayout.YearWithMonthColumns;
            }

            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            for (var m = 1; m <= 12; m++)
            {
                var key = (2099 * 100) + m;
                var period = key == Jan
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Jan).ConfigureAwait(false)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m,
                        new DateOnly(2099, m, 1), new DateOnly(2099, m, DateTime.DaysInMonth(2099, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            var user = new User(userName, userName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            var role = new Role(
                EcrCode.Create($"YOE{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Open and edit" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
            db.RolePermissions.Add(new RolePermission(role.Id, "Registry.View"));
            db.RolePermissions.Add(new RolePermission(role.Id, EditRules.OverrideFormulaPermission));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Submit));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var november = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Nov)).ConfigureAwait(false);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(209912)).ConfigureAwait(false);

        foreach (var month in new[] { 1, 11, 12 })
        {
            ids[$"M{month}"] = doc.MonthColumnDefIds[month - 1];
        }

        ids["Shared"] = doc.ColumnDefIds[1];
        ids["Text"] = doc.ColumnDefIds[0];

        await using (var db = builder.CreateContext())
        {
            var rowKey = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == Jan && r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
            var columnIds = ids.Values.ToList();
            var codeOf = await db.ColumnDefs.AsNoTracking().Where(c => columnIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Code).ConfigureAwait(false);

            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(Nov), november.RowIds[0], ids["M11"]), doc.TableDefId, new CellValueData { ValueNumeric = 11m }));
            if (calculated)
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(Nov), november.RowIds[0], ids["F11"]), doc.TableDefId,
                    new CellValueData { ValueNumeric = 77m, IsCalculated = true }));
                var january = new CalculationRun(doc.ProjectId, Jan, triggeredByUserId: null, Now);
                var novemberRun = new CalculationRun(doc.ProjectId, Nov, triggeredByUserId: null, Now);
                foreach (var run in new[] { january, novemberRun })
                {
                    run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
                    run.MakeCurrent();
                    db.CalculationRuns.Add(run);
                }

                await db.SaveChangesAsync().ConfigureAwait(false);
                var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO calc.CalculationResult
                        (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                    VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {january.Id}, {methodologyVersionId}, {Jan}, {doc.DocumentId},
                            {rowKey}, {Output}, CAST(999 AS decimal(34,16)), {unit}, {doc.TableInstanceId}),
                           (NEXT VALUE FOR calc.CalculationResultSeq, {novemberRun.Id}, {methodologyVersionId}, {Nov}, {doc.DocumentId},
                            {rowKey}, {Output}, CAST(111 AS decimal(34,16)), {unit}, {november.TableInstanceId})
                    """).ConfigureAwait(false);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            return new Scenario(
                builder, doc, november.TableInstanceId, rowKey, userName, ids.Where(p => codeOf.ContainsKey(p.Value) && !p.Key.StartsWith("Entry", StringComparison.Ordinal) && !p.Key.StartsWith("Unit", StringComparison.Ordinal) || p.Key == "Unit")
                    .ToDictionary(p => p.Key, p => codeOf[p.Value]), ids);
        }
    }
}
