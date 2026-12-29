// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.SharedNumberWays.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

public abstract partial class MonthMirrorTestsBase
{
    private protected static readonly int[] OnlyJanuary = [1];
}

/// <summary>
/// fx-shared-number-of-approved-months: a number of one month follows this month, a formula that was changed itself reaches an approved month
/// by no way, and what the rule costs.
/// </summary>
/// <remarks>
/// A formula changes under a document only by a move to another version: a published version takes no edit. A move "from a month" is switched
/// off in the product, and with the switch on it begins with January in a year template. So the ways are the move itself, also when it passes
/// because the whole year is approved and nothing is written, and the calculation after a month was returned to work.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class MonthMirrorSharedNumberWaysTests(SqlServerFixture sql, ITestOutputHelper output) : MonthMirrorTestsBase(sql, output)
{
    private static readonly int[] AllMonths = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

    /// <summary>None, then January, then all others but October.</summary>
    private static readonly int[][] ApprovedStepByStep = [[], [1], [2, 3, 4, 5, 6, 7, 8, 9, 11, 12]];

    private const string FromMonthVariable = "ECR_Documents__VersionMigration__FromMonthEnabled";

    /// <summary>Commands of the check before a move of one document with approved months, before the rule.</summary>
    /// <remarks>
    /// 36, and two of the warning about typed numbers (F183): the codes and the source bindings of both versions, whatever the number of documents. And one of
    /// F342: which cells of both versions have a PI source and which one, so that a cell that loses it is named before the move. It is asked once,
    /// however many months are approved.
    /// </remarks>
    private const int MoveCheckCommands = 39;

    /// <summary>
    /// Commands more as soon as one month is approved, whatever the number of months, sheets and documents (F268: the check names the approved months that
    /// will get a mark). The bindings of both versions, once for all that asks for them; the closed months; the open pages of the sheets; which versions have
    /// a methodology; the sums over tables; the revision of the sources of documents; whether a calculation waits or a month was never calculated; which
    /// months are out of date.
    /// </summary>
    private const int ApprovedMonthCommands = 8;

    /// <summary>The stock at the end of the year is the number of December: it follows December while other months are approved.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 })]
    public Task The_stock_at_the_end_of_the_year_follows_december(int[] approved)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                // December gets its table when it is opened.
                await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}/tables?periodKey=202612").ConfigureAwait(false);
                await TypeAsync(app, client, page, ("M12", "5")).ConfigureAwait(false);
                await UntilAsync(async () => await SharedAsync(client, page).ConfigureAwait(false) == 5m).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                foreach (var month in approved)
                {
                    await ApproveNowAsync(s, month).ConfigureAwait(false);
                }

                await TypeAsync(app, client, page, ("M12", "7")).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                var byItself = await SharedAsync(client, page).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                var calculated = await SharedAsync(client, page).ConfigureAwait(false);
                var entries = await EntriesAsync(client, s, SharedNumber).ConfigureAwait(false);

                var seen = $"December was 5 and is 7, approved months: [{string.Join(", ", approved)}]; the stock is {byItself}, after a calculation "
                           + $"{calculated}; its issues: [{string.Join(", ", entries)}].";
                output.WriteLine("STOCK-FACT " + seen);
                Assert.True(byItself == 7m && calculated == 7m && entries.Count == 0, $"{seen} {await StateAsync(s).ConfigureAwait(false)}");
            },
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, SharedNumber, readsRegistry: false, monthFormula: false, source: "M12").ConfigureAwait(false);
                await using var db = s.Builder.CreateContext();
                await SetFormulaAsync(db, s, s.Doc.TemplateVersionId, SharedNumber, $"[{s.ColumnCodes["M12"]}]", [new FormulaRead("M12")]).ConfigureAwait(false);
                await MayCalculateAsync(s).ConfigureAwait(false);
            });

    /// <summary>
    /// The whole year is approved with 20. The next version makes 30 of the same months, then October goes back to work, and a person has everything
    /// calculated. Eleven months are still approved with 20, whether the move was refused or not.
    /// </summary>
    /// <param name="factor">Not the formula of the number is another one, but that of a shared factor it reads: 2 becomes 3.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_changed_formula_of_months_does_not_come_in_with_the_first_returned_month(bool factor)
        => OnChangedFormulaAsync(
            [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], factor,
            async (s, app, client, page, user, target) =>
            {
                var (status, answer) = await MovedToAsync(app, client, page, user, target).ConfigureAwait(false);
                var moved = await ShownAsync().ConfigureAwait(false);

                var sheet = s.Doc.SheetDefId;
                if (status == HttpStatusCode.OK)
                {
                    await using var db = s.Builder.CreateContext();
                    sheet = await db.SheetDefs.Where(x => x.TemplateVersionId == target && x.Code == s.Doc.SheetCode)
                        .Select(x => x.Id).SingleAsync().ConfigureAwait(false);
                }

                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s with { Doc = s.Doc with { SheetDefId = sheet } }, 10)).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                var returned = await ShownAsync().ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                var calculated = await ShownAsync().ConfigureAwait(false);

                var seen = $"Twelve months were approved with 20; the move answered {(int)status} and they show {moved}; October returned: {returned}; "
                           + $"after a calculation: {calculated}.";
                output.WriteLine("WAY-FACT " + seen);
                Assert.True(
                    moved == 20m && returned == 20m && calculated == 20m,
                    $"{seen} {answer} {await StateAsync(s).ConfigureAwait(false)}");

                Task<decimal?> ShownAsync() => factor ? SharedAsync(client, page) : ShownInJanuaryAsync(client, page);
            });

    /// <summary>
    /// The registry the number reads changes while the whole year is approved. October goes back to work, everything is calculated, October is
    /// approved again, and then November goes the same way. The other months have been approved with 10 all the time.
    /// </summary>
    /// <remarks>The later approval of October has seen the changed registry, and those of the other months have not: they decide.</remarks>
    /// <param name="ofMonths">The number is (January + October) * factor; otherwise a shared value * factor.</param>
    /// <param name="calculated">Somebody has everything calculated while all twelve months are approved, so nothing is written.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task A_kept_number_stays_when_a_returned_month_is_approved_again(bool ofMonths, bool calculated)
        => OnSharedNumberAsync(
            [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], total: ofMonths, expected: 10, registry: true,
            async (s, app, client, page) =>
            {
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                if (calculated)
                {
                    using var answer = await WorkflowStepAsync(client, s, "recalculate", new { periodKey = 202612, full = true }).ConfigureAwait(false);
                    output.WriteLine($"AGAIN-FACT the calculation of a year that is approved as a whole answered {(int)answer.StatusCode}");
                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                }

                var approved = await SharedAsync(client, page).ConfigureAwait(false);

                await ReturnAndCalculateAsync(10).ConfigureAwait(false);
                var returned = await SharedAsync(client, page).ConfigureAwait(false);
                await ApproveAgainNowAsync(s, 10).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                var again = await SharedAsync(client, page).ConfigureAwait(false);
                await ReturnAndCalculateAsync(11).ConfigureAwait(false);
                var second = await SharedAsync(client, page).ConfigureAwait(false);

                var seen = $"Twelve months were approved with 10; after the change of the registry {approved}, October returned and calculated {returned}, "
                           + $"October approved again {again}, November returned and calculated {second}.";
                output.WriteLine("AGAIN-FACT " + seen);
                Assert.True(approved == 10m && returned == 10m && again == 10m && second == 10m, $"{seen} {await StateAsync(s).ConfigureAwait(false)}");

                async Task ReturnAndCalculateAsync(int month)
                {
                    await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, month)).ConfigureAwait(false);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                    await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                }
            },
            factor: ofMonths);

    /// <summary>
    /// January to March are approved with 20, and only the later months are to go to the next version. That is switched off; with the switch on a
    /// year template goes there from January on, so it is a move like any other.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_move_of_the_later_months_does_not_bring_a_changed_formula_of_months(bool switchedOn)
    {
        try
        {
            await OnChangedFormulaAsync(
                [1, 2, 3], factor: false,
                async (s, app, client, page, user, target) =>
                {
                    var (status, answer) = await MoveFromAprilAsync(app, user, s, target).ConfigureAwait(true);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(true);
                    await CalculateAllAsync(app, client, page).ConfigureAwait(true);
                    var shown = await ShownInJanuaryAsync(client, page).ConfigureAwait(true);

                    var seen = $"January to March were approved with 20; the move from April answered {(int)status}, they show {shown}.";
                    output.WriteLine("WAY-FACT " + seen);
                    Assert.True(shown == 20m, $"{seen} {answer} {await StateAsync(s).ConfigureAwait(true)}");
                    if (!switchedOn)
                    {
                        Assert.True(status == HttpStatusCode.UnprocessableEntity, $"{seen} {answer}");
                        Assert.Contains("migrateFromMonthDisabled", answer, StringComparison.Ordinal);
                    }
                },
                beforeStart: () => Environment.SetEnvironmentVariable(FromMonthVariable, switchedOn ? "true" : null)).ConfigureAwait(true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(FromMonthVariable, null);
        }
    }

    /// <summary>
    /// The calculation that writes a number of the year: approved months cost nothing for a total, two commands more at the most where the formula
    /// reads something else too, and eleven of them cost what one does.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    public async Task Approved_months_do_not_make_the_calculation_of_a_shared_number_dearer()
    {
        var total = await PriceOfCalculationAsync(factor: false).ConfigureAwait(true);
        var factor = await PriceOfCalculationAsync(factor: true).ConfigureAwait(true);
        var (versions, versionPages) = await VersionsOfTheDatabaseAsync().ConfigureAwait(true);
        var seen = string.Create(
            CultureInfo.InvariantCulture,
            $"total: {Text(total)}; total * factor: {Text(factor)}; cfg.TemplateVersion: versions={versions} pages={versionPages}");
        output.WriteLine("SHARED-PRICE " + seen);
        output.WriteLine($"none:\n{factor[0].Table}\none:\n{factor[1].Table}\neleven:\n{factor[2].Table}");

        // Pages are those of the commands that name the approvals or are asked because of them (CommandPages).
        // What the two commands more may read: 100 to 140 pages were measured, 70 to 105 of them in the statements of the question. A statement that
        // reads the journal, the calculations or the versions whole takes thousands. What the server reads to set up the six table variables of the
        // question is not in it (CommandPages): 1,220 pages on one server and 1,510 on another, and up to 2,600 more when it makes the plan anew.
        const int OneQuestion = 300;

        // An approved month is one state more in the commands that read the states of the document, with the version of that month: 4 pages in a
        // total alone in its database, 9 beside the data of 300 tests. Another kind of formula reads the whole states once more: 14 pages.
        // F206: the server may look for the version of an approved month by reading cfg.TemplateVersion whole, once for each such month. How many
        // versions there are depends on the classes that ran in this database before, not on the document.
        var eachMonth = 20 + versionPages;

        // Which columns were added after the approvals (an approval without the column holds no number of it), and what changed since them.
        const int Questions = 2;
        Assert.True(total.All(p => p.Commands <= total[0].Commands), $"A total asks more with approved months. {seen}");
        Assert.True(factor[0].Commands <= total[0].Commands + 1, $"Another kind of formula asks more than one command. {seen}");
        Assert.True(factor.All(p => p.Commands <= factor[0].Commands + Questions), $"Approved months ask more than two commands. {seen}");
        Assert.True(factor[2].Commands <= factor[1].Commands, $"Eleven months ask more than one month does. {seen}");
        Assert.True(total.All(p => p.Pages <= total[0].Pages + (11 * eachMonth)), $"A total reads more with approved months. {seen}");
        Assert.True(factor[1].Pages <= factor[0].Pages + OneQuestion, $"The questions of an approved month read more than their limit. {seen}\n--- none:\n{factor[0].Table}\n--- one:\n{factor[1].Table}");

        // What the ten months cost a total is not a price of the questions.
        var ownMonths = total[2].Pages - total[1].Pages;
        Assert.True(factor[2].Pages <= factor[1].Pages + ownMonths + (10 * eachMonth), $"The question is asked for each month again. {seen}");

        // The commands that are the same without approvals may read more because of them too. The limit is wide: the plan the server has kept for the
        // cells of a table alone made 300 pages of 6, with and without approvals, and a cache filled again reads the formulas once more (800).
        foreach (var price in new[] { total, factor })
        {
            Assert.True(price.All(p => p.Others <= (2 * price[0].Others) + 500), $"The other commands read more with approved months. {seen}\n--- none:\n{price[0].Table}\n--- eleven:\n{price[2].Table}");
        }

        static string Text(List<(int Commands, long Pages, long Others, string Table)> price)
            => string.Create(
                CultureInfo.InvariantCulture,
                $"none/1/11 approved: commands={price[0].Commands}/{price[1].Commands}/{price[2].Commands} "
                + $"pages={price[0].Pages}/{price[1].Pages}/{price[2].Pages} "
                + $"others={price[0].Others}/{price[1].Others}/{price[2].Others}");
    }

    /// <summary>The check before a move, with a formula of months as the only difference: one ceiling, however many months are approved.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    public async Task Approved_months_do_not_make_the_check_before_a_move_dearer()
    {
        var none = await PriceOfCheckAsync([]).ConfigureAwait(true);
        var one = await PriceOfCheckAsync(OnlyJanuary).ConfigureAwait(true);
        var twelve = await PriceOfCheckAsync(AllMonths).ConfigureAwait(true);
        var seen = string.Create(
            CultureInfo.InvariantCulture,
            $"none/1/12 approved: commands={none.Commands}/{one.Commands}/{twelve.Commands} pages={none.Pages}/{one.Pages}/{twelve.Pages}");
        output.WriteLine("MOVE-PRICE " + seen);
        output.WriteLine($"none:\n{none.Text}\none:\n{one.Text}\ntwelve:\n{twelve.Text}");

        Assert.True(none.Commands <= MoveCheckCommands, $"{seen}\n{none.Text}");
        Assert.True(one.Commands <= MoveCheckCommands + ApprovedMonthCommands, $"{seen}\n{one.Text}");
        Assert.True(twelve.Commands <= one.Commands, $"{seen}\n--- one:\n{one.Text}\n--- twelve:\n{twelve.Text}");

        // The pages are those of the sessions of the check itself. Eleven months more are eleven states and what was kept with their approvals.
        Assert.True(none.Pages > 0 && one.Pages > 0 && twelve.Pages <= one.Pages + 500, seen);
    }

    /// <summary>
    /// The cheapest of three calculations with no, one and eleven approved months; October changes each time, so the number is written. A calculation
    /// that also filled a cache again has more commands and is not the cheapest.
    /// </summary>
    private async Task<List<(int Commands, long Pages, long Others, string Table)>> PriceOfCalculationAsync(bool factor)
    {
        var prices = new List<(int Commands, long Pages, long Others, string Table)>();
        HashSet<string> withoutApprovals = [];
        await OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await TypeAsync(app, client, page, ("M1", "5"), ("M10", "5"), ("PLAIN", "2")).ConfigureAwait(false);
                await UntilAsync(async () => await SharedAsync(client, page).ConfigureAwait(false) == (factor ? 20m : 10m)).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);

                var october = 5m;
                await RunAsync().ConfigureAwait(false);   // fills the caches
                foreach (var approve in ApprovedStepByStep)
                {
                    foreach (var month in approve)
                    {
                        await ApproveNowAsync(s, month).ConfigureAwait(false);
                    }

                    var seen = new List<(int Commands, long? Pages, long Others, string Table)>();
                    for (var i = 0; i < 3; i++)
                    {
                        seen.Add(await RunAsync().ConfigureAwait(false));
                    }

                    var known = seen.Where(p => p.Pages is not null).OrderBy(p => p.Commands).ThenBy(p => p.Pages).ToList();
                    Assert.True(known.Count > 0, $"The server kept no plan of the judged commands in three calculations.\n{seen[0].Table}");
                    prices.Add((seen.Min(p => p.Commands), known[0].Pages!.Value, known[0].Others, known[0].Table));
                }

                async Task<(int, long?, long, string)> RunAsync()
                {
                    october++;
                    var column = s.ColumnIds["M10"];
                    await using var scope = app.Services.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
                    await db.Database.OpenConnectionAsync().ConfigureAwait(false);   // one session for the whole calculation
                    Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                        $"UPDATE doc.CellValue SET ValueNumeric = {october} WHERE PeriodKey = {Oct} AND ColumnDefId = {column}").ConfigureAwait(false));

                    using var table = new CommandPages(sql.ConnectionString, ((SqlConnection)db.Database.GetDbConnection()).ServerProcessId);
                    var commands = await MeasureAsync(() => scope.ServiceProvider.GetRequiredService<RecalculationService>()
                        .RecalculateAllAsync(s.Doc.DocumentId, new PeriodKey(Jan), CancellationToken.None)).ConfigureAwait(false);
                    var after = await SessionPagesAsync(db).ConfigureAwait(false);
                    if (prices.Count == 0)
                    {
                        withoutApprovals.UnionWith(table.Kinds);
                    }

                    var (pages, others, found) = table.Read(after, withoutApprovals);
                    Assert.Equal((5m + october) * (factor ? 2 : 1), await SharedAsync(client, page).ConfigureAwait(false));
                    return (commands.Total, pages, others, found);
                }
            },
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, SharedNumber, readsRegistry: false, monthFormula: false, source: "M10").ConfigureAwait(false);
                await using var db = s.Builder.CreateContext();
                var sum = $"[{s.ColumnCodes["M1"]}] + [{s.ColumnCodes["M10"]}]";
                FormulaRead[] months = [new FormulaRead("M1"), new FormulaRead("M10")];
                await SetFormulaAsync(
                    db, s, s.Doc.TemplateVersionId, SharedNumber,
                    factor ? $"({sum}) * [{s.ColumnCodes["PLAIN"]}]" : sum,
                    factor ? [.. months, new FormulaRead("PLAIN")] : months).ConfigureAwait(false);
            }).ConfigureAwait(false);
        return prices;
    }

    private async Task<(int Commands, long Pages, string Text)> PriceOfCheckAsync(int[] approved)
    {
        var seen = new List<(int Commands, long Pages, string Text)>();
        await OnChangedFormulaAsync(
            approved, factor: false,
            async (s, app, _, _, user, target) =>
            {
                await CheckAsync().ConfigureAwait(false);   // fills the caches of the versions
                for (var i = 0; i < 3; i++)
                {
                    using var pages = new SessionPages(Measuring, sql.ConnectionString);
                    var commands = await MeasureAsync(CheckAsync).ConfigureAwait(false);
                    seen.Add((commands.Total, pages.Read, pages.Table));
                }

                async Task CheckAsync()
                {
                    using var dry = await MoveToAsync(app, user, s, target, dryRun: true).ConfigureAwait(false);
                    Assert.True(dry.StatusCode == HttpStatusCode.OK, $"{(int)dry.StatusCode}: {app.ErrorsText}");
                }
            }).ConfigureAwait(false);
        return seen.OrderBy(p => p.Commands).ThenBy(p => p.Pages).First();
    }

    /// <summary>October is 10 and the number of the year 20; the next version makes 30 of it.</summary>
    /// <param name="approved">Approved months.</param>
    /// <param name="factor">The formula of a shared factor changes from 2 to 3; otherwise that of the number itself.</param>
    /// <param name="act">Gets the user who may move the document, and the next version.</param>
    /// <param name="beforeStart">Runs before the host starts.</param>
    private async Task OnChangedFormulaAsync(
        int[] approved, bool factor, Func<Scenario, EcrApiFactory, HttpClient, YearlyPage, string, int, Task> act, Action? beforeStart = null)
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                approved,
                (s, app, client, page) => act(s, app, client, page, user, target),
                beforeStart: async s =>
                {
                    beforeStart?.Invoke();
                    var october = $"[{s.ColumnCodes["M10"]}]";
                    await PutAsync(s, Oct, s.RowKey, "M10", 10m).ConfigureAwait(false);
                    await MayCalculateAsync(s).ConfigureAwait(false);
                    if (!factor)
                    {
                        (target, user) = await NextVersionAsync(s, "M10", $"{october} * 2", $"{october} * 3", 20m).ConfigureAwait(false);
                        return;
                    }

                    await AddYearFormulaAsync(s, SharedNumber, readsRegistry: false, monthFormula: false, source: "M10").ConfigureAwait(false);
                    (target, user) = await NextVersionAsync(
                        s, [], "2", "3", 2m,
                        both: (version, id) => SetFormulaAsync(
                            version, s, id, SharedNumber, $"{october} * [{MovedColumn}]", [new FormulaRead("M10"), new FormulaRead(MovedColumn)])).ConfigureAwait(false);
                    var january = (await RowAsync(s, Jan, s.RowKey).ConfigureAwait(false)).Id;
                    await using var db = s.Builder.CreateContext();
                    var column = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.Code == SharedNumber)
                        .Select(c => c.Id).SingleAsync().ConfigureAwait(false);
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                        VALUES ({Jan}, {january}, {column}, {s.Doc.TableDefId}, 20, 1)
                        """).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(false);
        }
    }
}

public abstract partial class MonthMirrorTestsBase
{
    private protected static async Task TypeAsync(EcrApiFactory app, HttpClient client, YearlyPage page, params (string Alias, string Value)[] cells)
    {
        var row = await RowOnPageAsync(client, page, page.S.RowKey).ConfigureAwait(false);
        await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, cells)).ConfigureAwait(false);
    }

    /// <summary>A person has the whole year calculated.</summary>
    private protected static async Task CalculateAllAsync(EcrApiFactory app, HttpClient client, YearlyPage page)
    {
        using var answer = await WorkflowStepAsync(client, page.S, "recalculate", new { periodKey = 202612, full = true }).ConfigureAwait(false);
        var text = await answer.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(answer.IsSuccessStatusCode, $"{(int)answer.StatusCode}: {text} {app.ErrorsText}");
        await AfterTheMoveAsync(client, page).ConfigureAwait(false);
    }

    /// <summary>A month that was returned to work is submitted and approved at the real time, with the numbers it shows now.</summary>
    private protected static async Task ApproveAgainNowAsync(Scenario s, int month)
    {
        await using var db = s.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        var state = await db.ApprovalStates
            .SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.SheetDefId == s.Doc.SheetDefId && a.PeriodKey == 202600 + month).ConfigureAwait(false);
        state.Submit(userId: 1, DateTime.UtcNow);
        state.Approve(1, DateTime.UtcNow);
        var content = await new ApprovedContentStore(db).CaptureAsync(s.Doc.SheetDefId, CancellationToken.None).ConfigureAwait(false);
        state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await transaction.CommitAsync().ConfigureAwait(false);
    }

    private protected static async Task MayCalculateAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var role = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
            .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role, "Calculation.Recalculate"));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}

public sealed partial class MonthMirrorSharedNumberWaysTests
{
    private static async Task<(HttpStatusCode Status, string Answer)> MoveFromAprilAsync(EcrApiFactory app, string userName, Scenario s, int targetVersionId)
    {
        using var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        using var move = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/migrate-version", UriKind.Relative),
            new { targetVersionId, mode = "Safe", dryRun = false, range = "FromMonth", fromPeriodKey = 202604 }).ConfigureAwait(false);
        return (move.StatusCode, await move.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>The template versions of the database, and the pages of the table that holds them.</summary>
    private async Task<(long Versions, long Pages)> VersionsOfTheDatabaseAsync()
    {
        await using var db = sql.CreateContext();
        var versions = await db.TemplateVersions.LongCountAsync().ConfigureAwait(false);
        var pages = await db.Database.SqlQueryRaw<long>(
                """
                SELECT SUM(in_row_used_page_count) AS Value
                  FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID(N'cfg.TemplateVersion') AND index_id IN (0, 1)
                """)
            .SingleAsync().ConfigureAwait(false);
        return (versions, pages);
    }

    /// <summary>Pages the session of the connection has read.</summary>
    private static Task<long> SessionPagesAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
}
