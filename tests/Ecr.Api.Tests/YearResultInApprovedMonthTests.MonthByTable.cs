// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.MonthByTable.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// The script of May takes a column of January from a table it reads by name, and January changes. May is never submitted with the old number: it is
    /// calculated again after the edit, or refused if that is switched off or the formula was not worked out.
    /// Mutations: <c>ReaderMonthMarks.MarkByTablesAsync</c> that does nothing - every refusal is red; <c>EditAutoRecalculation</c> without the months of
    /// tables - the two cases that are calculated are red.
    /// </summary>
    /// <param name="how">What gives January its number.</param>
    /// <param name="auto">The recalculation after an edit is on, as the product has it.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("formula", false)]
    [InlineData("formula", true)]
    [InlineData("failed formula", false)]
    [InlineData("failed formula", true)]
    [InlineData("typed", false)]
    [InlineData("typed", true)]
    public async Task May_that_takes_January_from_a_table_read_by_name_is_not_submitted_with_the_old_number(string how, bool auto)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await using (var db = w.Builder.CreateContext())
        {
            var typed = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("T_M01"), Name("T"), 10, CellDataType.Decimal);
            typed.SetMonth(true, 1);
            var formula = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("N_M01"), Name("N"), 11, CellDataType.Decimal);
            formula.SetMonth(true, 1);
            db.ColumnDefs.AddRange(typed, formula);
            await db.SaveChangesAsync();
            await AddFormulaAsync(db, w, formula, "[T_M01] * 2", typed.Id, rowKey: null);
        }

        var reader = await AddReaderSheetAsync(w, how == "typed" ? "T[1]" : "N[1]");
        var gate = new FormulaGate();
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = auto ? "true" : "false" },
            ExtraServices = services =>
            {
                services.AddSingleton(gate);
                services.AddScoped<FormulaRecalculationJob>();
                services.AddScoped<IFormulaRecalculationJob, GatedFormulaJob>();
            },
        };
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        await PatchCommonAsync(app, worker, w, "T_M01", 1m);
        await RecalculateSheetAsync(app, worker, w, null);
        var (old, right) = how == "typed" ? (2m, 6m) : (3m, 11m);
        Assert.Equal(old, (await NumbersOfMayAsync(w)).Second);

        gate.Fails = how == "failed formula";
        await PatchCommonAsync(app, worker, w, "T_M01", 5m);
        gate.Fails = false;
        Assert.Equal(how == "failed formula", gate.Failed > 0);

        if (!auto || how == "failed formula")
        {
            Assert.Equal(old, (await NumbersOfMayAsync(w)).Second);
            AssertRefused(await SubmitMayAsync(worker, w, reader), "err.ECR-SUB-4221.stale");
            await RecalculateSheetAsync(app, worker, w, null);
        }

        Assert.Equal(right, (await NumbersOfMayAsync(w)).Second);
        var submitted = await SubmitMayAsync(worker, w, reader);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
    }

    /// <summary>
    /// May is approved, then January changes. The number of May stays, no recalculation touches it, and its sheet is marked. Mutation:
    /// <c>ReaderMonthMarks.MarkByTablesAsync</c> that does nothing - red.
    /// </summary>
    /// <param name="auto">The recalculation after an edit is on, as the product has it.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_approved_May_that_takes_January_from_a_table_read_by_name_keeps_its_number_and_is_marked(bool auto)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await AddTypedOfJanuaryAsync(w);
        var reader = await AddReaderSheetAsync(w, "T[1]");
        using var app = new EcrApiFactory(sql) { Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = auto ? "true" : "false" } };
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        using var approver = await SignInAsync(app, w.Approver);
        await PatchCommonAsync(app, worker, w, "T_M01", 1m);
        await RecalculateSheetAsync(app, worker, w, null);
        var submitted = await SubmitMayAsync(worker, w, reader);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
        var approved = await ApproveMayAsync(approver, w, reader, null);
        Assert.True(approved.Status == HttpStatusCode.NoContent, $"{(int)approved.Status} {approved.Body}");
        Assert.Equal((2m, 0), ((await NumbersOfMayAsync(w)).Second, await MarksOfMayAsync(w, reader)));

        await PatchCommonAsync(app, worker, w, "T_M01", 5m);

        Assert.Equal((2m, 1), ((await NumbersOfMayAsync(w)).Second, await MarksOfMayAsync(w, reader)));
    }

    /// <summary>
    /// May is approved and counts the rows of a table; then a row with nothing in it is added, or deleted. The number of May stays, and May is out of date
    /// without a mark: every month of a year layout has the row, in a table with month columns and in one kept once a year, and its own journal says so.
    /// </summary>
    /// <param name="place">The table with the row: with a column per month, or kept once a year.</param>
    /// <param name="deleted">The row was there when May was approved, and is deleted.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData(SharedColumn.BesideMonthColumns, false)]
    [InlineData(SharedColumn.BesideMonthColumns, true)]
    [InlineData(SharedColumn.InYearTable, false)]
    [InlineData(SharedColumn.InYearTable, true)]
    public async Task An_approved_May_that_counts_the_rows_is_out_of_date_after_a_row_with_nothing_in_it(SharedColumn place, bool deleted)
    {
        var w = await ArrangeAsync(place, rowMode: TableRowMode.Mixed);
        var ofYear = place == SharedColumn.InYearTable;
        var instance = ofYear ? w.Results[1] : w.Inputs[1];
        int table;
        await using (var db = w.Builder.CreateContext())
        {
            table = await db.TableInstances.Where(i => i.Id == instance).Select(i => i.TableDefId).SingleAsync();
            await db.TableDefs.Where(t => t.Id == table).ExecuteUpdateAsync(x => x.SetProperty(t => t.RowMode, TableRowMode.Mixed));
        }

        var reader = await AddReaderSheetAsync(w, tableDefId: table, taken: "Count(Src)");
        using var app = WithoutAutoRecalculation();
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        using var approver = await SignInAsync(app, w.Approver);
        if (deleted)
        {
            await AddEmptyRowAsync();
        }

        await RecalculateSheetAsync(app, worker, w, null);
        var submitted = await SubmitMayAsync(worker, w, reader);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
        var approved = await ApproveMayAsync(approver, w, reader, null);
        Assert.True(approved.Status == HttpStatusCode.NoContent, $"{(int)approved.Status} {approved.Body}");
        var number = deleted ? 3m : 2m;
        Assert.Equal((number, 0, false), await MayAsync());

        if (deleted)
        {
            using var gone = await worker.DeleteAsync(Uri(w, $"tables/{instance.ToString(CultureInfo.InvariantCulture)}/rows/EMPTY"));
            await AssertOkAsync(app, "delete row", gone);
            await DrainAsync(app, w);
        }
        else
        {
            await AddEmptyRowAsync();
        }

        Assert.Equal((number, 0, true), await MayAsync());

        async Task AddEmptyRowAsync()
        {
            using var added = await worker.PostAsJsonAsync(Uri(w, "rows"), new { tableInstanceId = instance, rowKey = "EMPTY" });
            await AssertOkAsync(app, "new row", added);
            await DrainAsync(app, w);
        }

        async Task<(decimal? Number, int Marks, bool OutOfDate)> MayAsync()
            => ((await NumbersOfMayAsync(w)).Second, await MarksOfMayAsync(w, reader), (await OutOfDateMonthsAsync(app, worker, w)).Contains(5));
    }

    /// <summary>
    /// A static table of a year layout: a script of May counts the rows of May's own instance. A row that January had when May was calculated is not in the
    /// number of May, so nothing is written into the journal of May when January gets or loses one; January itself is out of date. Mutation:
    /// <c>CreateRowHandler</c> or <c>DeleteRowHandler</c> tells the other months whatever the layout of the table - May gets a mark, red.
    /// ⚠ May is still shown as out of date: <c>ApprovedReadsMark</c> holds a changed row of any earlier month against an approved sheet that reads the table,
    /// and does not ask whether each month has rows of its own. That errs on the safe side and is older than this test, so it is not asserted here.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task An_approved_May_that_counts_its_own_rows_gets_no_mark_when_only_January_gets_or_loses_one()
    {
        var w = await ArrangeAsync(SharedColumn.InYearTable, rowMode: TableRowMode.Mixed);
        var january = w.Results[1];
        int table;
        await using (var db = w.Builder.CreateContext())
        {
            table = await db.TableInstances.Where(i => i.Id == january).Select(i => i.TableDefId).SingleAsync();
            await db.TableDefs.Where(t => t.Id == table).ExecuteUpdateAsync(
                x => x.SetProperty(t => t.RowMode, TableRowMode.Mixed).SetProperty(t => t.LayoutKind, TableLayoutKind.Static));
        }

        var reader = await AddReaderSheetAsync(w, tableDefId: table, taken: "Count(Src)");
        using var app = WithoutAutoRecalculation();
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        using var approver = await SignInAsync(app, w.Approver);
        await AddRowAsync("BEFORE");
        await RecalculateSheetAsync(app, worker, w, null);
        var submitted = await SubmitMayAsync(worker, w, reader);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
        var approved = await ApproveMayAsync(approver, w, reader, null);
        Assert.True(approved.Status == HttpStatusCode.NoContent, $"{(int)approved.Status} {approved.Body}");
        Assert.Equal((2m, 0, false), await MonthsAsync());

        await AddRowAsync("AFTER");

        Assert.Equal((2m, 0, true), await MonthsAsync());

        using var gone = await worker.DeleteAsync(Uri(w, $"tables/{january.ToString(CultureInfo.InvariantCulture)}/rows/BEFORE"));
        await AssertOkAsync(app, "delete row", gone);
        await DrainAsync(app, w);

        Assert.Equal((2m, 0, true), await MonthsAsync());

        async Task AddRowAsync(string key)
        {
            using var added = await worker.PostAsJsonAsync(Uri(w, "rows"), new { tableInstanceId = january, rowKey = key });
            await AssertOkAsync(app, "new row", added);
            await DrainAsync(app, w);
        }

        async Task<(decimal? Number, int MarksOfMay, bool JanuaryOutOfDate)> MonthsAsync()
            => ((await NumbersOfMayAsync(w)).Second, await MarksOfMayAsync(w, reader), (await OutOfDateMonthsAsync(app, worker, w)).Contains(1));
    }

    /// <summary>
    /// The months whose results are out of date, one by one. The card of the document has one answer for the whole year: an open January that lost a row of its
    /// own makes it "out of date" whichever month is on the screen.
    /// </summary>
    private static async Task<int[]> OutOfDateMonthsAsync(EcrApiFactory app, HttpClient client, World w)
    {
        // The answer is kept for four seconds, and an empty row queues no job that would end that sooner.
        ((MemoryCache)app.Services.GetRequiredService<IMemoryCache>()).Clear();
        var status = await client.GetFromJsonAsync<JsonElement>(
            new Uri($"/api/v1/documents/{w.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/calc-status?periodKey={Period(5).ToString(CultureInfo.InvariantCulture)}", UriKind.Relative));
        return [.. status.GetProperty("staleMonths").EnumerateArray().Select(m => m.GetProperty("periodKey").GetInt32() % 100)];
    }

    /// <summary>
    /// May is submitted, then January changes: whoever approves May is told that the first sheet changed, in January. Mutation:
    /// <c>ChangedInputStore.IsRead</c> without the months of tables - the month is not named, red.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task Who_approves_May_is_told_that_the_January_of_the_table_changed()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await AddTypedOfJanuaryAsync(w);
        var reader = await AddReaderSheetAsync(w, "T[1]");
        using var app = WithoutAutoRecalculation();
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        using var approver = await SignInAsync(app, w.Approver);
        await PatchCommonAsync(app, worker, w, "T_M01", 1m);
        await RecalculateSheetAsync(app, worker, w, null);
        var submitted = await SubmitMayAsync(worker, w, reader);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");

        await PatchCommonAsync(app, worker, w, "T_M01", 5m);

        var change = Assert.Single((await FactsOfMayAsync(approver, w, reader)).GetProperty("changes").EnumerateArray());
        Assert.Equal((w.Doc.SheetDefId, Period(1)), (change.GetProperty("sheetDefId").GetInt32(), change.GetProperty("periodKey").GetInt32()));
    }

    private static async Task AddTypedOfJanuaryAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var typed = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("T_M01"), Name("T"), 10, CellDataType.Decimal);
        typed.SetMonth(true, 1);
        db.ColumnDefs.Add(typed);
        await db.SaveChangesAsync();
    }

    /// <summary>Entries of the journal that say: a value of another month that this sheet of May reads has changed.</summary>
    private static async Task<int> MarksOfMayAsync(World w, int sheetDefId)
    {
        await using var db = w.Builder.CreateContext();
        return await db.Database.SqlQuery<int>(
                $"""
                 SELECT COUNT(*) AS Value
                   FROM aud.RowChange AS rc
                   JOIN cfg.TableDef AS t ON t.Id = rc.TableDefId
                  WHERE rc.DocumentId = {w.Doc.DocumentId} AND rc.PeriodKey = {Period(5)} AND rc.Origin = {CellChangeOrigins.ReadByOtherMonth}
                    AND t.SheetDefId = {sheetDefId}
                 """)
            .SingleAsync();
    }
}
