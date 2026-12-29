// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.CommonColumn.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// A column of the whole year is edited in January. Two sheets of May read it, the second through the result of the first, and neither
    /// is submitted with the old number. The refusal of the second names the first; after what it says both are submitted.
    /// </summary>
    /// <param name="secondFirst">The person begins with the sheet that reads the other one.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_common_column_edited_in_January_stops_both_sheets_of_May_that_read_it(bool secondFirst)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var common = await AddCommonColumnAsync(w);
        var second = await AddReaderSheetAsync(w);
        using var app = new EcrApiFactory(sql) { Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = "false" } };
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));

        await PatchCommonAsync(app, worker, w, common, 1m);
        await RecalculateSheetAsync(app, worker, w, null);
        Assert.Equal((10m, 11m), await NumbersOfMayAsync(w));

        await PatchCommonAsync(app, worker, w, common, 5m);
        Assert.Equal((10m, 11m), await NumbersOfMayAsync(w));

        var (first, other) = (await SubmitMayAsync(worker, w, w.Doc.SheetDefId), await SubmitMayAsync(worker, w, second));
        Assert.True(first.Status == HttpStatusCode.UnprocessableEntity, $"the sheet with the column: {(int)first.Status} {first.Body}");
        Assert.True(other.Status == HttpStatusCode.UnprocessableEntity, $"the sheet that reads its result: {(int)other.Status} {other.Body}");
        Assert.Contains("err.ECR-SUB-4221.staleMethodologyResults", first.Body, StringComparison.Ordinal);
        Assert.Contains("err.ECR-SUB-4221.staleSourceSheet", other.Body, StringComparison.Ordinal);

        // Both texts ask for the same: calculate the first sheet; the one that reads it is calculated along.
        await RecalculateSheetAsync(app, worker, w, w.Doc.SheetDefId);
        Assert.Equal((50m, 51m), await NumbersOfMayAsync(w));
        foreach (var sheet in secondFirst ? new[] { second, w.Doc.SheetDefId } : [w.Doc.SheetDefId, second])
        {
            var again = await SubmitMayAsync(worker, w, sheet);
            Assert.True(again.Status == HttpStatusCode.NoContent, $"{(int)again.Status} {again.Body}");
        }
    }

    /// <summary>
    /// The same document, May submitted before the edit: whoever approves either sheet is told that the first sheet changed, in January,
    /// and nothing is approved without a confirmation.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task A_common_column_edited_in_January_after_the_submission_asks_who_approves_May()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var common = await AddCommonColumnAsync(w);
        var second = await AddReaderSheetAsync(w);
        using var app = new EcrApiFactory(sql) { Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = "false" } };
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        using var approver = await SignInAsync(app, w.Approver);
        await PatchCommonAsync(app, worker, w, common, 1m);
        await RecalculateSheetAsync(app, worker, w, null);
        foreach (var sheet in new[] { w.Doc.SheetDefId, second })
        {
            var submitted = await SubmitMayAsync(worker, w, sheet);
            Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
        }

        await PatchCommonAsync(app, worker, w, common, 5m);
        foreach (var sheet in new[] { w.Doc.SheetDefId, second })
        {
            var refused = await ApproveMayAsync(approver, w, sheet, null);
            Assert.True(refused.Status == HttpStatusCode.Conflict, $"{(int)refused.Status} {refused.Body}");
            var facts = JsonDocument.Parse(refused.Body).RootElement.GetProperty("outOfDate");
            var change = Assert.Single(facts.GetProperty("changes").EnumerateArray());
            Assert.Equal((w.Doc.SheetDefId, Period(1)), (change.GetProperty("sheetDefId").GetInt32(), change.GetProperty("periodKey").GetInt32()));
            var approved = await ApproveMayAsync(approver, w, sheet, facts.GetProperty("hash").GetString());
            Assert.True(approved.Status == HttpStatusCode.NoContent, $"{(int)approved.Status} {approved.Body}");
        }

        Assert.Equal((10m, 11m), await NumbersOfMayAsync(w));
    }

    private static Task<(HttpStatusCode Status, string Body)> ApproveMayAsync(HttpClient client, World w, int sheetDefId, string? confirmedOutOfDate)
        => ApproveAsync(client, w, sheetDefId, Period(5), confirmedOutOfDate);

    private static async Task<(HttpStatusCode Status, string Body)> ApproveAsync(
        HttpClient client, World w, int sheetDefId, int periodKey, string? confirmedOutOfDate)
    {
        using var response = await client.PostAsJsonAsync(
            Uri(w, "approve"), new { sheetDefId, periodKey, approved = true, confirmedOutOfDate });
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A typed column of the whole year in the first sheet, and a result of May that reads it.</summary>
    private static async Task<string> AddCommonColumnAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var typed = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("CF"), Name("CF"), 10, CellDataType.Decimal);
        var ofMay = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("P_M05"), Name("P"), 36, CellDataType.Calculated);
        ofMay.SetMonth(true, 5);
        db.ColumnDefs.AddRange(typed, ofMay);
        await db.SaveChangesAsync();
        var table = await db.TableDefs.Where(t => t.Id == w.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        await PublishAsync(db, $"rows from {table};\noutput P: kg = row.CF * 10;", "P", ofMay);
        return typed.Code;
    }

    /// <summary>A second sheet whose result of May reads the result of the first one, not the column itself.</summary>
    /// <param name="w">The document.</param>
    /// <param name="formula">A common column of the first sheet that it reads instead.</param>
    /// <param name="tableDefId">The table of that column, if not the first one.</param>
    /// <param name="taken">What it takes of the table <c>Src</c> instead of the sum of a column.</param>
    private static async Task<int> AddReaderSheetAsync(World w, string? formula = null, int? tableDefId = null, string? taken = null)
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

        var table = await w.Builder.AddTableAsync(
            w.Doc with { SheetDefId = sheetId }, TableLayoutKind.MonthsInColumns, monthColumns: 0, columnCount: 1, rowCount: 1);
        await w.Builder.AddPeriodInstanceAsync(table, new PeriodKey(Period(5)));
        await using var context = w.Builder.CreateContext();
        var column = new ColumnDef(table.TableDefId, EcrCode.Create("Q_M05"), Name("Q"), 30, CellDataType.Calculated);
        column.SetMonth(true, 5);
        context.ColumnDefs.Add(column);
        await context.SaveChangesAsync();
        var read = await context.TableDefs.Where(t => t.Id == (tableDefId ?? w.Doc.TableDefId)).Select(t => t.Code).SingleAsync();
        var own = await context.TableDefs.Where(t => t.Id == table.TableDefId).Select(t => t.Code).SingleAsync();
        var reader = await PublishAsync(context, $"rows from {own};\ntable Src = {read};\noutput Q: kg = {taken ?? $"Sum(Src.{formula ?? "P[5]"})"} + 1;", "Q", column);
        if (formula is not null || taken is not null)
        {
            return sheetId;
        }

        var source = await context.CalculationBindings.Where(b => b.TableDefId == w.Doc.TableDefId && b.OutputCode == "P")
            .Select(b => b.MethodologyId).SingleAsync();
        context.MethodologyDependencies.Add(new MethodologyDependency(reader, source));
        await context.SaveChangesAsync();
        return sheetId;
    }

    private static async Task<string> RecalculatorAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        return await AddUserAsync(db, w.Doc.ProjectId, GrantLevel.Submit, "Calculation.Recalculate");
    }

    private static async Task PatchCommonAsync(EcrApiFactory app, HttpClient client, World w, string column, decimal value)
    {
        await SendCommonAsync(app, client, w, column, value);
        await DrainAsync(app, w);
    }

    /// <summary>The edit alone: its formulas may not be written yet.</summary>
    private static async Task SendCommonAsync(EcrApiFactory app, HttpClient client, World w, string column, decimal value)
    {
        var row = await RowAsync(client, w, w.Inputs[1], w.RowKey);
        using var response = await client.PatchAsJsonAsync(Uri(w, "cells"), new
        {
            tableInstanceId = w.Inputs[1],
            periodKey = Period(1),
            origin = "UserEdit",
            rows = new[]
            {
                new
                {
                    rowKey = w.RowKey,
                    baseVersion = row.GetProperty("rowVersion").GetString(),
                    cells = new[]
                    {
                        new { columnCode = column, value = (object)value.ToString(CultureInfo.InvariantCulture), expected = new { value = Value(row, column) } },
                    },
                },
            },
        });
        await AssertOkAsync(app, "PATCH", response);
    }

    private static async Task RecalculateSheetAsync(EcrApiFactory app, HttpClient client, World w, int? sheetDefId)
    {
        using var response = await client.PostAsJsonAsync(Uri(w, "recalculate"), new { periodKey = Period(5), sheetDefId });
        await AssertOkAsync(app, "recalculate", response);
        var job = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("jobId").GetString();
        await DrainAsync(app, w);
        await AssertSucceededAsync(app, w, job);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SubmitMayAsync(HttpClient client, World w, int sheetDefId)
    {
        using var response = await client.PostAsJsonAsync(
            Uri(w, "submit"), new { sheetDefId, periodKey = Period(5), acknowledgeWarnings = true });
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>The current results of May of the two sheets.</summary>
    private static async Task<(decimal? First, decimal? Second)> NumbersOfMayAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == w.Doc.DocumentId && r.PeriodKey == Period(5) && r.Status == "Current").Select(r => r.Id).ToListAsync();
        var numbers = await db.CalculationResults.AsNoTracking()
            .Where(r => runs.Contains(r.CalculationRunId) && (r.OutputCode == "P" || r.OutputCode == "Q"))
            .Select(r => new { r.OutputCode, r.Value }).ToListAsync();
        return (numbers.SingleOrDefault(n => n.OutputCode == "P")?.Value, numbers.SingleOrDefault(n => n.OutputCode == "Q")?.Value);
    }
}
