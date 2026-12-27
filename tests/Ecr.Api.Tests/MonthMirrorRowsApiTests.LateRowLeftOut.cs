using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F13: an approved month does not change by itself. A row added later stays out of it, also out of the numbers of the year, which stand in
/// January, until the month is returned to work. Whoever adds the row is told so, with the rows and the months.
/// </summary>
public sealed partial class MonthMirrorLateRowsTests
{
    private static readonly decimal[] OctoberValues = [300m, 301m];

    /// <summary>
    /// The sum of a value of the year over all rows, in January. Neither the calculation after the edit nor the one an administrator orders for
    /// approved months counts the late row; the one after the return of January does.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    public Task A_row_added_after_the_approval_counts_in_the_sum_of_the_year_only_after_january_is_returned()
    {
        var total = 0;
        return OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("PLAIN", "3"))).ConfigureAwait(true);
                await QuietAsync(s).ConfigureAwait(true);
                Assert.Equal(4m, await SumOfYearAsync(s, total).ConfigureAwait(true));

                // A wrong number shows that the ordered calculation has really written the approved month.
                await using (var db = s.Builder.CreateContext())
                {
                    await db.CellValues.Where(c => c.ColumnDefId == total && c.PeriodKeyValue == Jan)
                        .ExecuteUpdateAsync(u => u.SetProperty(c => c.ValueNumeric, 1m)).ConfigureAwait(true);
                }

                await ApprovedTooAsync(app, s).ConfigureAwait(true);
                await UntilAsync(async () => await SumOfYearAsync(s, total).ConfigureAwait(false) != 1m).ConfigureAwait(true);
                await QuietAsync(s).ConfigureAwait(true);
                Assert.Equal(4m, await SumOfYearAsync(s, total).ConfigureAwait(true));

                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 1)).ConfigureAwait(true);
                await UntilAsync(async () => await SumOfYearAsync(s, total).ConfigureAwait(false) == 7m).ConfigureAwait(true);
                Assert.Equal(7m, await SumOfYearAsync(s, total).ConfigureAwait(true));
            },
            beforeStart: async s => total = await AddSumOfYearAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// A total of the year from the time when late rows still counted: January is approved with 7, of which 3 are of a late row. No calculation that
    /// starts by itself changes it: neither the one of the whole project, which the night and a publication order too, nor the cascade after an edit of
    /// October or of the late row itself, whichever comes first. The total says that it would be another number today. Only the calculation an
    /// administrator orders for approved months changes it, and it leaves the late row out.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    [InlineData(false, "button of the project")]
    [InlineData(true, "button of the project")]
    [InlineData(false, "edit in October")]
    [InlineData(true, "edit in October")]
    [InlineData(false, "late row 5")]
    [InlineData(true, "late row 5")]
    [InlineData(false, "late row 0")]
    [InlineData(true, "late row 0")]
    public Task An_approved_total_that_holds_a_late_row_changes_only_when_approved_months_are_ordered(bool byFormula, string first)
    {
        var total = 0;
        return OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("M10", "3"))).ConfigureAwait(true);
                await QuietAsync(s).ConfigureAwait(true);
                await CountedWithLateRowAsync(s, total, 7m).ConfigureAwait(true);

                foreach (var trigger in new[] { first, "button of the project", "edit in October", "late row 5" }.Distinct().Append("button of the project"))
                {
                    if (trigger.StartsWith("late row ", StringComparison.Ordinal))
                    {
                        var late = await RowOnPageAsync(client, page, "LATER").ConfigureAwait(true);
                        await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, late, ("M10", trigger[9..]))).ConfigureAwait(true);
                    }
                    else
                    {
                        await AskForCalculationAsync(s, app, client, trigger).ConfigureAwait(true);
                    }

                    await QuietAsync(s).ConfigureAwait(true);
                    var now = await SumOfYearAsync(s, total).ConfigureAwait(true);
                    Assert.True(now == 7m, $"{trigger}: the approved total of 7 is {now}. {await StateAsync(s).ConfigureAwait(true)}");
                    await using var db = s.Builder.CreateContext();
                    Assert.Equal(
                        [Ecr.Domain.Entities.Calculations.FormulaError.YearApprovedCode],
                        await db.FormulaErrors.Where(e => e.DocumentId == s.Doc.DocumentId && e.ColumnDefId == total)
                            .Select(e => e.ErrorCode).ToListAsync().ConfigureAwait(true));
                }

                await ApprovedTooAsync(app, s).ConfigureAwait(true);
                await UntilAsync(async () => await SumOfYearAsync(s, total).ConfigureAwait(false) != 7m).ConfigureAwait(true);
                Assert.Equal(300m, await SumOfYearAsync(s, total).ConfigureAwait(true)); // What the edit of October has typed into the approved row.
            },
            beforeStart: async s =>
            {
                total = await AddSumOfYearAsync(s, "M10", byFormula).ConfigureAwait(true);
                await AddOpenSheetAsync(s).ConfigureAwait(true);
            });
    }

    /// <summary>
    /// A total that was never calculated with the late row follows the input of the open months, as without such a row (owner, 22.12): after the
    /// row was added, and again after the total was calculated beside it. An edit of the late row changes nothing. Nor does a late row of another
    /// table that was there first: the total was calculated after it, but doesn't read it.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task A_total_calculated_without_the_late_row_goes_on_following_the_open_months(bool byFormula, bool afterLateRowElsewhere)
    {
        var elsewhere = 0;
        var total = 0;
        return OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                if (afterLateRowElsewhere)
                {
                    await AddLateRowAsync(s, elsewhere).ConfigureAwait(true);
                    await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, Oct, s.RowKey, ("M10", 299m))).ConfigureAwait(true);
                    await UntilAsync(async () => await SumOfYearAsync(s, total).ConfigureAwait(false) == 299m).ConfigureAwait(true);
                    await QuietAsync(s).ConfigureAwait(true);
                    Assert.Equal(299m, await SumOfYearAsync(s, total).ConfigureAwait(true));
                }

                await ExpectAsync(app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("M10", "3"))).ConfigureAwait(true);
                foreach (var october in OctoberValues)
                {
                    await QuietAsync(s).ConfigureAwait(true);
                    await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, Oct, s.RowKey, ("M10", october))).ConfigureAwait(true);
                    await UntilAsync(async () => await SumOfYearAsync(s, total).ConfigureAwait(false) == october).ConfigureAwait(true);
                    Assert.Equal(october, await SumOfYearAsync(s, total).ConfigureAwait(true));

                    await QuietAsync(s).ConfigureAwait(true);
                    var late = await RowOnPageAsync(client, page, "LATER").ConfigureAwait(true);
                    await ExpectAsync(
                        app, HttpStatusCode.OK,
                        page.PatchSeenRowAsync(client, late, ("M10", october == 300m ? "5" : "6"))).ConfigureAwait(true);
                    await QuietAsync(s).ConfigureAwait(true);
                    Assert.Equal(october, await SumOfYearAsync(s, total).ConfigureAwait(true));
                }
            },
            beforeStart: async s =>
            {
                elsewhere = await AddTableAsync(s, s.Doc.SheetDefId, "ELSEWHERE", "NOTE", CellDataType.Decimal, [("ELSEROW", null)]).ConfigureAwait(true);
                total = await AddSumOfYearAsync(s, "M10", byFormula).ConfigureAwait(true);
                await AddOpenSheetAsync(s).ConfigureAwait(true);
            });
    }

    /// <summary>
    /// The document moves to a version with a change on another sheet, so January may stay approved. The journal keeps the columns of the old
    /// version: what it says about the total still holds. A total that counts the late row keeps its number with the mark, also when the present
    /// version doesn't know the code of the old column; one that was calculated without the row goes on following October.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public async Task What_the_journal_says_about_a_late_row_holds_after_a_move_to_another_version(bool byFormula, bool counted, bool otherCode)
    {
        var (total, target, user) = (0, 0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                [1],
                async (s, app, client, page) =>
                {
                    await ExpectAsync(app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("M10", "3"))).ConfigureAwait(true);
                    await QuietAsync(s).ConfigureAwait(true);
                    if (counted)
                    {
                        await CountedWithLateRowAsync(s, total, 7m).ConfigureAwait(true);
                        await AskForCalculationAsync(s, app, client, "button of the project").ConfigureAwait(true);
                    }
                    else
                    {
                        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, Oct, s.RowKey, ("M10", 7m))).ConfigureAwait(true);
                        await UntilAsync(async () => await SumOfYearAsync(s, total).ConfigureAwait(false) == 7m).ConfigureAwait(true);
                    }

                    await QuietAsync(s).ConfigureAwait(true);
                    Assert.Equal(7m, await SumOfYearAsync(s, total).ConfigureAwait(true));

                    var (status, answer) = await MovedToAsync(app, client, page, user, target).ConfigureAwait(true);
                    Assert.True(status == HttpStatusCode.OK, $"{(int)status}: {answer} {app.ErrorsText}");
                    await QuietAsync(s).ConfigureAwait(true);
                    await using var db = s.Builder.CreateContext();
                    var moved = await ColumnOfVersionAsync(db, target, "SUMYEAR").ConfigureAwait(true);
                    Assert.NotEqual(total, moved.Id);
                    var afterMove = await SumOfYearAsync(s, moved.Id).ConfigureAwait(true);
                    Assert.True(afterMove == 7m, $"The total of 7 is {afterMove} after the move. {await StateAsync(s).ConfigureAwait(true)}");
                    if (otherCode)
                    {
                        await db.ColumnDefs.Where(c => c.Id == total).ExecuteUpdateAsync(u => u.SetProperty(c => c.Code, "SUMBEFORE")).ConfigureAwait(true);
                    }

                    await AskForCalculationAsync(s, app, client, "edit in October").ConfigureAwait(true);
                    var expected = counted ? 7m : 300m;
                    if (!counted)
                    {
                        await UntilAsync(async () => await SumOfYearAsync(s, moved.Id).ConfigureAwait(false) == expected).ConfigureAwait(true);
                    }

                    await QuietAsync(s).ConfigureAwait(true);
                    var now = await SumOfYearAsync(s, moved.Id).ConfigureAwait(true);
                    Assert.True(now == expected, $"October is 300: the total is {now}, not {expected}. {await StateAsync(s).ConfigureAwait(true)}");
                    string[] marks = counted ? [Ecr.Domain.Entities.Calculations.FormulaError.YearApprovedCode] : [];
                    Assert.Equal(
                        marks,
                        await db.FormulaErrors.Where(e => e.DocumentId == s.Doc.DocumentId && e.ColumnDefId == moved.Id)
                            .Select(e => e.ErrorCode).ToListAsync().ConfigureAwait(true));
                },
                beforeStart: async s =>
                {
                    total = await AddSumOfYearAsync(s, "M10", byFormula).ConfigureAwait(true);
                    await AddOpenSheetAsync(s).ConfigureAwait(true);
                    (target, user) = await NextVersionAsync(
                        s, [], "500", "500", 500m,
                        (db, version) => version == s.Doc.TemplateVersionId
                            ? Task.CompletedTask
                            : ChangeOpenSheetAsync(db, s, version, byFormula ? "M10" : null)).ConfigureAwait(true);
                }).ConfigureAwait(true);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(true);
        }
    }

    /// <summary>The next version has one column more on the open sheet. A cloned formula gets what it reads when it is saved, so here by hand.</summary>
    private static async Task ChangeOpenSheetAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, Scenario s, int version, string? readBySum)
    {
        var note = await (
            from t in db.TableDefs
            join x in db.SheetDefs on t.SheetDefId equals x.Id
            where x.TemplateVersionId == version && t.Code == "OPENT"
            select t.Id).SingleAsync().ConfigureAwait(false);
        db.ColumnDefs.Add(new ColumnDef(
            note, EcrCode.Create("MORE"), new LocalizedText(new Dictionary<string, string> { ["en"] = "More" }), 95, CellDataType.Decimal));
        if (readBySum is not null)
        {
            var sum = await ColumnOfVersionAsync(db, version, "SUMYEAR").ConfigureAwait(false);
            var table = await TableCodeAsync(s).ConfigureAwait(false);
            var code = s.ColumnCodes[readBySum];
            var read = await (
                from c in db.ColumnDefs
                join t in db.TableDefs on c.TableDefId equals t.Id
                join x in db.SheetDefs on t.SheetDefId equals x.Id
                where x.TemplateVersionId == version && x.Code == s.Doc.SheetCode && t.Code == table && c.Code == code
                select new { c.Id, c.TableDefId }).SingleAsync().ConfigureAwait(false);
            var formula = await db.FormulaDefs.Where(f => f.ColumnDefId == sum.Id).Select(f => f.Id).SingleAsync().ConfigureAwait(false);
            await db.FormulaDependencies.Where(d => d.FormulaDefId == formula).ExecuteDeleteAsync().ConfigureAwait(false);
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula, dependsOnKind: 0, read.TableDefId, rowKey: null, read.Id,
                filterJson: JsonSerializer.Serialize(new { where = $"[{code}] >= 0" }), periodOffset: null, sortOrder: 0));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static Task<ColumnDef> ColumnOfVersionAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, int version, string code)
        => (from c in db.ColumnDefs.AsNoTracking()
            join t in db.TableDefs on c.TableDefId equals t.Id
            join x in db.SheetDefs on t.SheetDefId equals x.Id
            where x.TemplateVersionId == version && c.Code == code
            select c).SingleAsync();

    /// <summary>
    /// The page of the year shows the late row, and its totals leave it out where January is approved: the stored total of the same column is 4, so
    /// 7 beside it would be a wrong number. The columns of the open months count the row. After the return of January every column does.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    public Task The_totals_of_the_page_of_the_year_leave_a_late_row_out_of_the_approved_month()
        => OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                await ExpectAsync(
                    app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("PLAIN", "3"), ("M10", "5"))).ConfigureAwait(true);
                var (plain, october) = (s.ColumnCodes["PLAIN"], s.ColumnCodes["M10"]);
                Assert.Equal(((4m, 1), (5m, 1)), await TotalsAsync().ConfigureAwait(true));

                var filtered = await TableQueryApiTests.QueryAsync(
                    client, Table(), new Ecr.Application.Documents.TableQuery.TableViewQuery(
                        [new Ecr.Application.Documents.TableQuery.QueryFilter(plain, "ge", "1")], [])).ConfigureAwait(true);
                Assert.Equal((2, 4m, 5m), (filtered.Matched, filtered.Totals[plain].Sum, filtered.Totals[october].Sum));

                using (var shown = await TableRowsPagingApiTests.GetAsync(client, Table()).ConfigureAwait(true))
                {
                    var root = shown.RootElement;
                    Assert.Equal(["LATER"], Marked(root, "rows", "rowKey", "addedAfterApproval"));
                    var columns = Marked(root, "columns", "code", "leavesLateRowsOut");
                    Assert.Equal((true, false), (columns.Contains(plain), columns.Contains(october)));
                }

                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 1)).ConfigureAwait(true);
                Assert.Equal(((7m, 2), (5m, 1)), await TotalsAsync().ConfigureAwait(true));

                string Table() => $"/api/v1/documents/{s.Doc.DocumentId}/tables/{page.TableInstanceId}";

                async Task<((decimal, int) Plain, (decimal, int) October)> TotalsAsync()
                {
                    using var totals = await TableRowsPagingApiTests.GetAsync(client, Table() + "/totals").ConfigureAwait(false);
                    var sums = TableRowsPagingApiTests.TotalsOf(totals.RootElement);
                    return (sums[plain], sums[october]);
                }

                static List<string?> Marked(JsonElement root, string list, string name, string mark)
                    => [.. root.GetProperty(list).EnumerateArray()
                        .Where(x => x.TryGetProperty(mark, out var value) && value.ValueKind == JsonValueKind.True)
                        .Select(x => x.GetProperty(name).GetString())];
            },
            beforeStart: s => PutAsync(s, Jan, s.RowKey, "PLAIN", 4m));

    /// <summary>E06 with F13: rows of two units, one of them late in the approved January: a total for each unit, without the late cell.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    public Task The_total_of_a_unit_leaves_a_late_row_of_the_approved_month_out()
    {
        var units = new List<int>();
        return OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                await ExpectAsync(
                    app, HttpStatusCode.OK,
                    page.PatchNewRowAsync(
                        client, "LATER", ("PLAIN", "3"), ("STR", units[0].ToString(CultureInfo.InvariantCulture)))).ConfigureAwait(true);
                Assert.Equal([(units[0], 4m, 1), (units[1], 5m, 1)], await TotalsAsync().ConfigureAwait(true));

                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 1)).ConfigureAwait(true);
                Assert.Equal([(units[0], 7m, 2), (units[1], 5m, 1)], await TotalsAsync().ConfigureAwait(true));

                async Task<List<(int Unit, decimal Sum, int Count)>> TotalsAsync()
                {
                    using var totals = await TableRowsPagingApiTests.GetAsync(
                        client, $"/api/v1/documents/{s.Doc.DocumentId}/tables/{page.TableInstanceId}/totals").ConfigureAwait(false);
                    return [.. totals.RootElement.GetProperty("columns").GetProperty(s.ColumnCodes["PLAIN"]).GetProperty("units").EnumerateArray()
                        .Select(u => (
                            u.GetProperty("unitId").GetInt32(),
                            decimal.Parse(u.GetProperty("sum").ToString(), CultureInfo.InvariantCulture),
                            u.GetProperty("count").GetInt32()))];
                }
            },
            beforeStart: async s =>
            {
                await PutAsync(s, Jan, s.RowKey, "PLAIN", 4m).ConfigureAwait(false);
                await using var db = s.Builder.CreateContext();
                units.AddRange(await db.Database.SqlQuery<int>($"SELECT TOP (2) Id AS Value FROM uom.Unit ORDER BY Id").ToListAsync().ConfigureAwait(false));

                // The first column becomes the unit column right after PLAIN; a second row has the other unit.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE cfg.ColumnDef SET Ordinal = Ordinal + 100 WHERE TableDefId = {s.Doc.TableDefId} AND Id NOT IN ({s.ColumnIds["STR"]}, {s.ColumnIds["PLAIN"]});
                    UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Unit}, Ordinal = 50 WHERE Id = {s.ColumnIds["STR"]};
                    """).ConfigureAwait(false);
                var second = await new Ecr.Infrastructure.Persistence.BulkCellLoader(db.Database.GetConnectionString()!, 1000)
                    .ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
                var january = s.Others[Jan];
                db.TableRows.Add(new TableRow(new PeriodKey(Jan), second, january.TableInstanceId, RowKey.Create("SECOND"), 2, DateTime.UtcNow));
                foreach (var (row, unit) in new[] { (january.RowIds[0], units[0]), (second, units[1]) })
                {
                    db.CellValues.Add(new CellValue(
                        new CellAddress(new PeriodKey(Jan), row, s.ColumnIds["STR"]), s.Doc.TableDefId, new CellValueData { ValueUnitId = unit }));
                }

                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(Jan), second, s.ColumnIds["PLAIN"]), s.Doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
                await db.SaveChangesAsync().ConfigureAwait(false);
            });
    }

    /// <summary>The answer to the added row names the approved months it is not in, and the row.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    [InlineData(false)]
    [InlineData(true)]
    public Task The_answer_names_the_approved_months_a_new_row_is_not_in(bool withValues)
        => OnYearlyPageAsync([1, 11], async (s, app, client, page) =>
        {
            var answer = await ExpectAsync(
                app, withValues ? HttpStatusCode.OK : HttpStatusCode.Created,
                withValues ? page.PatchNewRowAsync(client, "LATER", ("PLAIN", "4")) : page.PostRowAsync(client, "LATER")).ConfigureAwait(true);

            Assert.Equal("2026-01, 2026-11; hidden False; LATER; of 1", LeftOut(answer));
        });

    /// <summary>Many rows: a short list and the true number.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    public Task Of_many_rows_left_out_the_first_are_named_and_all_are_counted()
        => OnYearlyPageAsync([11], async (s, app, client, page) =>
        {
            var answer = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PatchAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
                    new
                    {
                        tableInstanceId = page.TableInstanceId,
                        periodKey = Jan,
                        origin = "UserEdit",
                        rows = Enumerable.Range(1, 7).Select(i => new
                        {
                            rowKey = $"R{i}",
                            baseVersion = (string?)null,
                            cells = new[] { new { columnCode = s.ColumnCodes["PLAIN"], value = "4" } },
                        }).ToArray(),
                    })).ConfigureAwait(true);

            Assert.Equal("2026-11; hidden False; R1, R2, R3, R4, R5; of 7", LeftOut(answer));
        });

    /// <summary>No approved month: there is nothing to say.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    public Task Without_an_approved_month_the_answer_says_nothing_of_rows_left_out()
        => OnYearlyPageAsync([], async (s, app, client, page) =>
        {
            var answer = await ExpectAsync(app, HttpStatusCode.Created, page.PostRowAsync(client, "LATER")).ConfigureAwait(true);
            Assert.Equal("nothing", LeftOut(answer));
        });

    /// <summary>A person whose role ends with October is told that there is another month, not which one.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    public Task An_approved_month_outside_the_role_is_not_named()
        => OnYearlyPageAsync([1, 11], async (s, app, _, page) =>
        {
            using var client = await SignInLimitedAsync(app, s, Jan, Oct).ConfigureAwait(true);
            var answer = await ExpectAsync(app, HttpStatusCode.Created, page.PostRowAsync(client, "LATER")).ConfigureAwait(true);

            Assert.Equal("2026-01; hidden True; LATER; of 1", LeftOut(answer));
        });

    private static string LeftOut(string answer)
    {
        using var parsed = JsonDocument.Parse(answer);
        if (!parsed.RootElement.TryGetProperty("leftOut", out var left) || left.ValueKind == JsonValueKind.Null)
        {
            return "nothing";
        }

        var names = string.Join(", ", left.GetProperty("rowNames").EnumerateArray().Select(n => n.GetString()));
        return $"{left.GetProperty("months").GetString()}; hidden {left.GetProperty("hiddenMonths").GetBoolean()}; {names}; of {left.GetProperty("rows").GetInt32()}";
    }

    private static async Task<decimal?> SumOfYearAsync(Scenario s, int column)
    {
        await using var db = s.Builder.CreateContext();
        return await db.CellValues.AsNoTracking().Where(c => c.ColumnDefId == column && c.PeriodKeyValue == Jan)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(false);
    }

    /// <summary>A row in January's table of a column, added now, with its record in the journal.</summary>
    private async Task AddLateRowAsync(Scenario s, int column)
    {
        await using var db = s.Builder.CreateContext();
        var table = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var instance = await db.TableInstances.Where(i => i.DocumentId == s.Doc.DocumentId && i.TableDefId == table && i.PeriodKeyValue == Jan)
            .Select(i => i.Id).SingleAsync().ConfigureAwait(false);
        var id = await new Ecr.Infrastructure.Persistence.BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        db.TableRows.Add(new TableRow(new PeriodKey(Jan), id, instance, RowKey.Create("LATEELSE"), 90, Now));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            VALUES (SYSUTCDATETIME(), {s.Doc.DocumentId}, {Jan}, {instance}, {table}, {id}, N'LATEELSE', 1, 1, N'UserEdit')
            """).ConfigureAwait(false);
    }

    /// <summary>
    /// What a calculation from the time when late rows still counted has left: the number, and its record in the journal, later than the row.
    /// </summary>
    private static async Task CountedWithLateRowAsync(Scenario s, int column, decimal number)
    {
        await using var db = s.Builder.CreateContext();
        var cell = await db.CellValues.AsNoTracking().Where(c => c.ColumnDefId == column && c.PeriodKeyValue == Jan)
            .Select(c => new { c.TableRowId, c.ValueNumeric }).SingleAsync().ConfigureAwait(false);
        await db.CellValues.Where(c => c.ColumnDefId == column && c.PeriodKeyValue == Jan)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.ValueNumeric, number)).ConfigureAwait(false);
        var (was, now) = (cell.ValueNumeric?.ToString(CultureInfo.InvariantCulture), number.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            SELECT DATEADD(MILLISECOND, 1, MAX(r.ChangedAt)), {Jan}, {s.Doc.DocumentId}, {cell.TableRowId}, N'R', {column}, {was}, {now}, 1, N'Recalculation'
              FROM aud.RowChange AS r
             WHERE r.DocumentId = {s.Doc.DocumentId}
            HAVING COUNT(*) > 0
            """).ConfigureAwait(false));
    }

    /// <summary>What an administrator orders: the calculation of January, approved sheets too.</summary>
    private static async Task ApprovedTooAsync(EcrApiFactory app, Scenario s)
    {
        await using var scope = app.Services.CreateAsyncScope();
        _ = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IRecalculationJob>(
            FormattableString.Invariant($"~doc{s.Doc.DocumentId}-{Jan}-approved-too"),
            new
            {
                s.Doc.DocumentId,
                PeriodKey = Jan,
                TriggeredByUserId = (int?)null,
                SheetDefId = (int?)null,
                RecalculateSubmitted = true,
                IncludeApproved = true,
                OverrideUserId = (int?)1,
                OverrideReason = "test",
                OverrideConfirmedAt = DateTime.UtcNow.AddHours(1),
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>A second table of the sheet with one row and a column that sums a column over all rows; the value in the row and the sum are 4.</summary>
    /// <returns>The column of the sum.</returns>
    private static async Task<int> AddSumOfYearAsync(Scenario s, string source = "PLAIN", bool byFormula = false)
    {
        await PutAsync(s, source == "M10" ? Oct : Jan, s.RowKey, source, 4m).ConfigureAwait(false);
        var second = await s.Builder.AddTableAsync(s.Doc, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 1, rowCount: 1)
            .ConfigureAwait(false);
        var january = await s.Builder.AddPeriodInstanceAsync(second, new PeriodKey(Jan)).ConfigureAwait(false);

        await using var db = s.Builder.CreateContext();
        var column = new ColumnDef(
            second.TableDefId, EcrCode.Create("SUMYEAR"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Sum of the year" }), 90,
            CellDataType.Formula);
        db.ColumnDefs.Add(column);
        var relation = new TableRelationDef(
            EcrCode.Create($"RL{Guid.NewGuid():N}"[..12].ToUpperInvariant()), s.Doc.TableDefId, second.TableDefId, TableRelationKind.Rollup,
            """{"keys":[]}""");
        relation.Update(
            s.Doc.TableDefId, second.TableDefId, TableRelationKind.Rollup, relation.MatchJson,
            $$"""{"sourceColumn":"{{s.ColumnCodes[source]}}","targetColumn":"SUMYEAR","aggregate":"sum"}""",
            TableRelationDef.OnSourceChangeRecalc, isActive: true);
        if (byFormula)
        {
            await db.SaveChangesAsync().ConfigureAwait(false);
            var table = await db.TableDefs.AsNoTracking().Where(t => t.Id == s.Doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
            var condition = $"[{s.ColumnCodes[source]}] >= 0";
            var formula = new FormulaDef(
                second.TableDefId, FormulaScope.Column, $"SUM([{table}].[WHERE {condition}].[{s.ColumnCodes[source]}])", ExpressionDialect.Template);
            formula.AssignColumn(column.Id);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds[source],
                filterJson: JsonSerializer.Serialize(new { where = condition }), periodOffset: null, sortOrder: 0));
        }
        else
        {
            db.Add(relation);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        db.CellValues.Add(new CellValue(
            new CellAddress(new PeriodKey(Jan), january.RowIds[0], column.Id), second.TableDefId,
            new CellValueData { ValueNumeric = 4m, IsCalculated = true }));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await MayRecalculateAsync(s).ConfigureAwait(false);
        return column.Id;
    }
}
