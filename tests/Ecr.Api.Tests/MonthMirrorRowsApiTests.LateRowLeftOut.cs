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
public sealed partial class MonthMirrorRowsApiTests
{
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
                await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(true);
                Assert.Equal(4m, await SumOfYearAsync(s, total).ConfigureAwait(true));

                // A wrong number shows that the ordered calculation has really written the approved month.
                await using (var db = s.Builder.CreateContext())
                {
                    await db.CellValues.Where(c => c.ColumnDefId == total && c.PeriodKeyValue == Jan)
                        .ExecuteUpdateAsync(u => u.SetProperty(c => c.ValueNumeric, 1m)).ConfigureAwait(true);
                }

                await ApprovedTooAsync(app, s).ConfigureAwait(true);
                await UntilAsync(async () => await SumOfYearAsync(s, total).ConfigureAwait(false) != 1m).ConfigureAwait(true);
                await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(true);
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
    /// October. Only the one an administrator orders for approved months does, and it leaves the late row out.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    [InlineData(false)]
    [InlineData(true)]
    public Task An_approved_total_that_holds_a_late_row_changes_only_when_approved_months_are_ordered(bool byFormula)
    {
        var total = 0;
        return OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("M10", "3"))).ConfigureAwait(true);
                await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(true);
                await using (var db = s.Builder.CreateContext())
                {
                    Assert.Equal(1, await db.CellValues.Where(c => c.ColumnDefId == total && c.PeriodKeyValue == Jan)
                        .ExecuteUpdateAsync(u => u.SetProperty(c => c.ValueNumeric, 7m)).ConfigureAwait(true));
                }

                foreach (var trigger in new[] { "button of the project", "button of the project", "edit in October" })
                {
                    await AskForCalculationAsync(s, app, client, trigger).ConfigureAwait(true);
                    await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(true);
                    var now = await SumOfYearAsync(s, total).ConfigureAwait(true);
                    Assert.True(now == 7m, $"{trigger}: the approved total of 7 is {now}. {await StateAsync(s).ConfigureAwait(true)}");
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
