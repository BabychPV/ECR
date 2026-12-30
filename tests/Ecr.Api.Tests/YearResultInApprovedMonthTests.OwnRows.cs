// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.OwnRows.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F377: a table of a year document in which each month has rows of its own. What happens to a row of January is no reason to call an approved May out of date,
/// unless something May reads can see it: then May is still named.
/// </summary>
public sealed partial class YearResultInApprovedMonthTests
{
    private const string OwnRows = "rows-of-one-month";

    /// <summary>What January does with its row.</summary>
    public enum OfJanuary
    {
        /// <summary>A row with nothing in it is added.</summary>
        Added,

        /// <summary>A row that was there at the approval is deleted.</summary>
        Deleted,

        /// <summary>A number is typed over another one.</summary>
        Typed,
    }

    /// <summary>How May comes by the rows of the table.</summary>
    public enum Way
    {
        /// <summary>A script counts the rows and adds the numbers up.</summary>
        Script,

        /// <summary>A formula adds the numbers up.</summary>
        Formula,

        /// <summary>A script reads a number of the whole year that January makes of its rows.</summary>
        ScriptThroughYear,

        /// <summary>A formula names January.</summary>
        FormulaOfJanuary,

        /// <summary>A script reads what a formula of another table takes from January.</summary>
        ScriptThroughFormula,
    }

    /// <summary>
    /// May doesn't see the rows of January, so its number before the approval stays when they change, and after it May isn't out of date.
    /// Mutation: <c>ApprovedReadsMark.KeepsRowsByMonth</c> is never true - all red.
    /// </summary>
    /// <param name="way">How May reads the table.</param>
    /// <param name="change">What January does.</param>
    [Theory]
    [Trait("Finding", OwnRows)]
    [InlineData(Way.Script, OfJanuary.Added)]
    [InlineData(Way.Script, OfJanuary.Deleted)]
    [InlineData(Way.Script, OfJanuary.Typed)]
    [InlineData(Way.Formula, OfJanuary.Deleted)]
    [InlineData(Way.Formula, OfJanuary.Typed)]
    public async Task An_approved_May_is_not_out_of_date_for_a_row_that_only_January_has(Way way, OfJanuary change)
    {
        var (number, before, after) = await ChangeJanuaryAsync(TableLayoutKind.Static, way, change);

        Assert.Equal((false, false), (before.Contains(5), after.Contains(5)));
        Assert.Equal(number.Before, number.After);
    }

    /// <summary>
    /// The other side: the months share the rows, or May comes by them another way. May stays named. Mutation: <c>KeepsRowsByMonth</c> doesn't ask for
    /// the layout, or <c>SeesOtherMonthsAsync</c> doesn't follow what is made of the rows - red.
    /// </summary>
    /// <param name="layout">Layout of the table.</param>
    /// <param name="way">How May reads the table.</param>
    /// <param name="change">What January does.</param>
    [Theory]
    [Trait("Finding", OwnRows)]
    [InlineData(TableLayoutKind.PerPeriodInstance, Way.Script, OfJanuary.Added)]
    [InlineData(TableLayoutKind.PerPeriodInstance, Way.Script, OfJanuary.Deleted)]
    [InlineData(TableLayoutKind.PerPeriodInstance, Way.Script, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.PerPeriodInstance, Way.Formula, OfJanuary.Deleted)]
    [InlineData(TableLayoutKind.PerPeriodInstance, Way.Formula, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughYear, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughYear, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, Way.FormulaOfJanuary, OfJanuary.Deleted)]
    [InlineData(TableLayoutKind.Static, Way.FormulaOfJanuary, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughFormula, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughFormula, OfJanuary.Typed)]
    public async Task An_approved_May_that_comes_by_the_rows_of_January_is_out_of_date(TableLayoutKind layout, Way way, OfJanuary change)
    {
        var (_, before, after) = await ChangeJanuaryAsync(layout, way, change);

        Assert.Equal((false, true), (before.Contains(5), after.Contains(5)));
    }

    /// <summary>
    /// January has a row with 1, May one with 10. May is calculated, submitted and approved; then January changes.
    /// </summary>
    /// <returns>
    /// The number of May with January as it was and with January changed once while May was open; the months out of date before the change after the approval,
    /// and after it.
    /// </returns>
    private async Task<((decimal? Before, decimal? After) Number, int[] Before, int[] After)> ChangeJanuaryAsync(
        TableLayoutKind layout, Way way, OfJanuary change)
    {
        var w = await ArrangeAsync(SharedColumn.InYearTable, rowMode: TableRowMode.Mixed);
        var (table, code, typed) = await MakeTableAsync(w, layout);
        var reader = await AddReaderOfRowsAsync(w, table, code, typed, way);
        using var app = WithoutAutoRecalculation();
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        using var approver = await SignInAsync(app, w.Approver);
        await AddRowAsync(app, worker, w, "OWN");
        await TypeAsync(app, worker, w, 1, "OWN", 1m);
        await TypeAsync(app, worker, w, layout == TableLayoutKind.Static ? 5 : 1, await FixedRowAsync(w), 10m);

        await RecalculateYearAsync(app, worker, w);
        var first = await NumberOfMayAsync(w, reader);

        // An open May shows whether it sees January at all.
        await TypeAsync(app, worker, w, 1, "OWN", 2m);
        await RecalculateYearAsync(app, worker, w);
        var second = await NumberOfMayAsync(w, reader);

        var submitted = await SubmitMayAsync(worker, w, reader);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
        var approved = await ApproveMayAsync(approver, w, reader, null);
        Assert.True(approved.Status == HttpStatusCode.NoContent, $"{(int)approved.Status} {approved.Body}");
        var before = await MonthsOutOfDateAsync(app, worker, w);

        switch (change)
        {
            case OfJanuary.Added:
                await AddRowAsync(app, worker, w, "LATER");
                break;
            case OfJanuary.Deleted:
                using (var gone = await worker.DeleteAsync(Uri(w, $"tables/{w.Results[1].ToString(CultureInfo.InvariantCulture)}/rows/OWN")))
                {
                    await AssertOkAsync(app, "delete row", gone);
                }

                break;
            default:
                await TypeAsync(app, worker, w, 1, "OWN", 3m);
                break;
        }

        await DrainAsync(app, w);
        return ((first, second), before, await MonthsOutOfDateAsync(app, worker, w));
    }

    /// <summary>The second table of the first sheet: people add rows to it, and it has a typed number.</summary>
    private static async Task<(int Id, string Code, ColumnDef Typed)> MakeTableAsync(World w, TableLayoutKind layout)
    {
        await using var db = w.Builder.CreateContext();
        var table = await db.TableInstances.Where(i => i.Id == w.Results[1])
            .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => new { t.Id, t.Code }).SingleAsync();
        await db.TableDefs.Where(t => t.Id == table.Id).ExecuteUpdateAsync(
            x => x.SetProperty(t => t.RowMode, TableRowMode.Mixed).SetProperty(t => t.LayoutKind, layout));
        var typed = new ColumnDef(table.Id, EcrCode.Create("AMOUNT"), Name("Amount"), 10, CellDataType.Decimal);
        db.ColumnDefs.Add(typed);
        await db.SaveChangesAsync();
        return (table.Id, table.Code, typed);
    }

    /// <summary>A second sheet with a number of May, made of the rows of the table.</summary>
    private static async Task<int> AddReaderOfRowsAsync(World w, int tableDefId, string code, ColumnDef typed, Way way)
    {
        int sheetId;
        await using (var db = w.Builder.CreateContext())
        {
            var sheet = new SheetDef(w.Doc.TemplateVersionId, EcrCode.Create("READER"), Name("Reader"), 20);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            sheetId = sheet.Id;
            db.DocumentSheets.Add(new DocumentSheet(w.Doc.DocumentId, sheetId));
            await db.SaveChangesAsync();
        }

        var target = await w.Builder.AddTableAsync(
            w.Doc with { SheetDefId = sheetId }, TableLayoutKind.MonthsInColumns, monthColumns: 0, columnCount: 1, rowCount: 1);
        for (var m = 2; m <= Months; m++)
        {
            await w.Builder.AddPeriodInstanceAsync(target, new PeriodKey(Period(m)));
        }

        await using var context = w.Builder.CreateContext();
        var own = await context.TableDefs.Where(t => t.Id == target.TableDefId).Select(t => t.Code).SingleAsync();
        var first = await context.TableDefs.Where(t => t.Id == w.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        var ofFormula = way is Way.Formula or Way.FormulaOfJanuary;
        var number = new ColumnDef(target.TableDefId, EcrCode.Create("Q_M05"), Name("Q"), 30, ofFormula ? CellDataType.Formula : CellDataType.Calculated);
        number.SetMonth(true, 5);
        context.ColumnDefs.Add(number);
        var ofYear = new ColumnDef(
            w.Doc.TableDefId, EcrCode.Create("OFYEAR"), Name("Of the year"), 60, way == Way.ScriptThroughFormula ? CellDataType.Formula : CellDataType.Calculated);
        if (way is Way.ScriptThroughYear or Way.ScriptThroughFormula)
        {
            context.ColumnDefs.Add(ofYear);
        }

        await context.SaveChangesAsync();
        var made = "Count(Src) + Sum(Src.AMOUNT)";
        switch (way)
        {
            case Way.Formula:
                await AddFormulaOfRowsAsync(context, w, number, $"SUM([{code}].[AMOUNT])", tableDefId, typed.Id, kind: 0, month: null);
                break;
            case Way.FormulaOfJanuary:
                await AddFormulaOfRowsAsync(context, w, number, $"SUM([Period:#1].[{code}].[AMOUNT])", tableDefId, typed.Id, kind: 5, month: 1);
                break;
            case Way.ScriptThroughYear:
                var source = await PublishAsync(context, $"rows from {first};\ntable Src = {code};\noutput C: kg = {made};", "C", ofYear);
                var taker = await PublishAsync(context, $"rows from {own};\ntable Src = {first};\noutput Q: kg = Sum(Src.OFYEAR);", "Q", number);
                context.MethodologyDependencies.Add(new MethodologyDependency(taker, source));
                await context.SaveChangesAsync();
                break;
            case Way.ScriptThroughFormula:
                await AddFormulaOfRowsAsync(context, w, ofYear, $"SUM([{code}].[AMOUNT])", tableDefId, typed.Id, kind: 0, month: null);
                await PublishAsync(
                    context, $"rows from {own};\ntable Src = {code};\ntable First = {first};\noutput Q: kg = Count(Src) + Sum(First.OFYEAR);", "Q", number);
                break;
            default:
                await PublishAsync(context, $"rows from {own};\ntable Src = {code};\noutput Q: kg = {made};", "Q", number);
                break;
        }

        return sheetId;
    }

    private static async Task AddFormulaOfRowsAsync(
        Ecr.Infrastructure.Persistence.EcrDbContext db, World w, ColumnDef target, string text, int tableDefId, int columnDefId, byte kind, short? month)
    {
        var status = await db.TemplateVersions.Where(v => v.Id == w.Doc.TemplateVersionId).Select(v => v.Status).SingleAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {w.Doc.TemplateVersionId}");
        var formula = new FormulaDef(target.TableDefId, FormulaScope.Column, text, ExpressionDialect.Template);
        formula.AssignColumn(target.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, kind, tableDefId, rowKey: null, columnDefId, filterJson: null, periodOffset: month, sortOrder: 0));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = {(int)status} WHERE Id = {w.Doc.TemplateVersionId}");
    }

    private static async Task AddRowAsync(EcrApiFactory app, HttpClient client, World w, string key)
    {
        using var added = await client.PostAsJsonAsync(Uri(w, "rows"), new { tableInstanceId = w.Results[1], rowKey = key });
        await AssertOkAsync(app, "new row", added);
        await DrainAsync(app, w);
    }

    private static async Task<string> FixedRowAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        return await db.TableRows.Where(r => r.TableInstanceId == w.Results[5]).Select(r => r.RowKeyValue).SingleAsync();
    }

    private static async Task TypeAsync(EcrApiFactory app, HttpClient client, World w, int month, string key, decimal value)
    {
        var row = await RowAsync(client, w, w.Results[month], key);
        using var response = await client.PatchAsJsonAsync(Uri(w, "cells"), new
        {
            tableInstanceId = w.Results[month],
            periodKey = Period(month),
            origin = "UserEdit",
            rows = new[]
            {
                new
                {
                    rowKey = key,
                    baseVersion = row.GetProperty("rowVersion").GetString(),
                    cells = new[] { new { columnCode = "AMOUNT", value = (object)value.ToString(CultureInfo.InvariantCulture), expected = new { value = Value(row, "AMOUNT") } } },
                },
            },
        });
        await AssertOkAsync(app, "PATCH", response);
        await DrainAsync(app, w);
    }

    /// <summary>January first: it makes the numbers that all months share.</summary>
    private static async Task RecalculateYearAsync(EcrApiFactory app, HttpClient client, World w)
    {
        foreach (var month in new[] { 1, 5 })
        {
            using var response = await client.PostAsJsonAsync(Uri(w, "recalculate"), new { periodKey = Period(month) });
            await AssertOkAsync(app, "recalculate", response);
            var job = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("jobId").GetString();
            await DrainAsync(app, w);
            await AssertSucceededAsync(app, w, job);
        }
    }

    /// <summary>The number of May on the second sheet: a cell of a formula, or a result.</summary>
    private static async Task<decimal?> NumberOfMayAsync(World w, int sheetDefId)
    {
        await using var db = w.Builder.CreateContext();
        var cell = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == Period(5) && db.ColumnDefs.Any(d => d.Id == c.ColumnDefId && d.Code == "Q_M05"
                                                                                && db.TableDefs.Any(t => t.Id == d.TableDefId && t.SheetDefId == sheetDefId)))
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync();
        return cell ?? (await NumbersOfMayAsync(w)).Second;
    }

    /// <summary>The months whose results are out of date. An answer is kept for four seconds, so it is asked for anew.</summary>
    private static async Task<int[]> MonthsOutOfDateAsync(EcrApiFactory app, HttpClient client, World w)
    {
        ((MemoryCache)app.Services.GetRequiredService<IMemoryCache>()).Clear();
        var status = await client.GetFromJsonAsync<JsonElement>(new Uri(
            $"/api/v1/documents/{w.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/calc-status?periodKey={Period(5).ToString(CultureInfo.InvariantCulture)}",
            UriKind.Relative));
        return [.. status.GetProperty("staleMonths").EnumerateArray().Select(m => m.GetProperty("periodKey").GetInt32() % 100)];
    }
}
