// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.YearNumber.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F05: a year sheet with a table without months in its columns. Its numbers are kept in January and shown in every month, so a permit that changes
/// in the middle of September does not ask September to divide a number of the year.
/// </summary>
public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>A typed and a calculated number; the permit of the row changes on 15 September; September is checked and its history is opened.</summary>
    /// <param name="rowMonth">The month of the row: none, April, or September itself, whose number is one of September and is divided.</param>
    /// <param name="toDivide">Typed cells September has to divide.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F05")]
    [InlineData(null, 0)]
    [InlineData(4, 0)]
    [InlineData(9, 1)]
    public async Task A_number_kept_once_a_year_is_divided_only_in_the_month_of_its_row(int? rowMonth, int toDivide)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            await KeepOnceAYearAsync(s, rowMonth).ConfigureAwait(true);
            using var app = BootWithoutSetting();
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            var september = await SliceRowAsync(app, client, s, s.SeptemberInstanceId).ConfigureAwait(true);
            Assert.Equal(12m, Dec(september.GetProperty("cells").GetProperty(s.SepColumnCode)));

            await ChangePermitInSeptemberAsync(client, s).ConfigureAwait(true);

            var id = s.DocumentId.ToString(CultureInfo.InvariantCulture);
            using var check = await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{id}/validate", UriKind.Relative), new { periodKey = YearSeptember }).ConfigureAwait(true);
            var checkText = await check.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(check.StatusCode == HttpStatusCode.OK, $"check: {check.StatusCode}: {checkText}\n{app.ErrorsText}");
            var findings = JsonDocument.Parse(checkText).RootElement.GetProperty("messages").EnumerateArray()
                .Count(m => m.GetProperty("ruleCode").GetString() == "PERMIT-SPLIT");

            using var opened = await client.GetAsync(
                new Uri($"{Base(s.DocumentId)}?periodKey={YearSeptember.ToString(CultureInfo.InvariantCulture)}", UriKind.Relative)).ConfigureAwait(true);
            var historyText = await opened.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(opened.StatusCode == HttpStatusCode.OK, $"history: {opened.StatusCode}: {historyText}\n{app.ErrorsText}");
            var history = JsonDocument.Parse(historyText).RootElement;
            var cells = history.GetProperty("rows").EnumerateArray()
                .SelectMany(r => r.GetProperty("splitMonths").EnumerateArray()).Sum(m => m.GetProperty("cells").GetArrayLength());

            Assert.True(
                findings == toDivide && history.GetProperty("cellsNeedingSplit").GetInt32() == toDivide && cells == toDivide * 2,
                $"findings {findings}; history {historyText}");
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [s.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// September divides a number: the parts of a number of the year or of April are refused and nothing is written; those of the row of September are saved.
    /// </summary>
    /// <param name="rowMonth">The month of the row.</param>
    /// <param name="saved">Whether September may divide the number.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F05")]
    [InlineData(null, false)]
    [InlineData(4, false)]
    [InlineData(9, true)]
    public async Task The_parts_of_a_number_kept_once_a_year_are_taken_only_in_the_month_of_its_row(int? rowMonth, bool saved)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            await KeepOnceAYearAsync(s, rowMonth).ConfigureAwait(true);
            using var app = BootWithoutSetting();
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await ChangePermitInSeptemberAsync(client, s).ConfigureAwait(true);

            var row = await SliceRowAsync(app, client, s, s.SeptemberInstanceId).ConfigureAwait(true);
            using var split = await client.PutAsJsonAsync(
                new Uri($"{Base(s.DocumentId)}/splits", UriKind.Relative),
                new
                {
                    periodKey = YearSeptember,
                    items = new[]
                    {
                        new
                        {
                            tableInstanceId = s.SeptemberInstanceId,
                            rowKey = s.RowKey,
                            columnCode = s.SepColumnCode,
                            baseVersion = row.GetProperty("rowVersion").GetString(),
                            parts = new decimal?[] { 5.5m, 7.25m },
                            expectedParts = new decimal?[] { null, null },
                            expected = SeenCell.Of(row, s.SepColumnCode),
                        },
                    },
                }).ConfigureAwait(true);
            var text = await split.Content.ReadAsStringAsync().ConfigureAwait(true);

            Assert.True(
                split.StatusCode == (saved ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity), $"{split.StatusCode}: {text}\n{app.ErrorsText}");
            if (!saved)
            {
                Assert.Contains("err.ECR-REQ-0422.permitSplitInvalid", text, StringComparison.Ordinal);
            }

            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            decimal?[] parts = saved ? [5.5m, 7.25m] : [];
            Assert.Equal(
                parts,
                await db.CellPermitParts.AsNoTracking().Where(p => p.DocumentId == s.DocumentId).OrderBy(p => p.PartNo).Select(p => p.ValueNumeric)
                    .ToListAsync().ConfigureAwait(true));
            Assert.Equal([(YearAnchor, saved ? 12.75m : 12m)], await StoredYearAsync(s).ConfigureAwait(true));
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [s.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>The table of the scenario has no months in its columns: M9 holds 12 and M10 the double of it, both kept in January.</summary>
    private async Task KeepOnceAYearAsync(YearScenario s, int? rowMonth)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var tableDefId = await db.ColumnDefs.Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var calculated = await db.ColumnDefs.Where(c => c.TableDefId == tableDefId && c.MonthNumber == 10).Select(c => c.Id)
            .SingleAsync().ConfigureAwait(false);
        var row = await db.TableRows.Where(r => r.PeriodKeyValue == YearAnchor && r.TableInstanceId == s.AnchorInstanceId).Select(r => r.Id)
            .SingleAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TableDef SET LayoutKind = {(int)TableLayoutKind.PerPeriodInstance} WHERE Id = {tableDefId}").ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.ColumnDef SET IsMonthColumn = 0, MonthNumber = NULL WHERE TableDefId = {tableDefId}").ConfigureAwait(false);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.RowDef SET MonthNumber = {rowMonth} WHERE TableDefId = {tableDefId} AND RowKey = {s.RowKey}").ConfigureAwait(false));
        var formula = new FormulaDef(tableDefId, FormulaScope.Column, $"[{s.SepColumnCode}] * 2", ExpressionDialect.Template);
        formula.AssignColumn(calculated);
        db.FormulaDefs.Add(formula);
        db.CellValues.AddRange(
            new CellValue(new CellAddress(new PeriodKey(YearAnchor), row, s.SepColumnId), tableDefId, new CellValueData { ValueNumeric = 12m }),
            new CellValue(
                new CellAddress(new PeriodKey(YearAnchor), row, calculated), tableDefId,
                new CellValueData { ValueNumeric = 24m, IsCalculated = true }));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The application without the setting that keeps month columns once a year in every version.</summary>
    private EcrApiFactory BootWithoutSetting()
    {
        Environment.SetEnvironmentVariable(RoutingFlag, "false");
        try
        {
            return new EcrApiFactory(sql);
        }
        finally
        {
            Environment.SetEnvironmentVariable(RoutingFlag, null);
        }
    }

    /// <summary>The row has permit B from 15 September.</summary>
    private static async Task ChangePermitInSeptemberAsync(HttpClient client, YearScenario s)
    {
        using var add = await client.PostAsJsonAsync(
            new Uri($"{Base(s.DocumentId)}/rows", UriKind.Relative),
            new
            {
                tableInstanceId = s.AnchorInstanceId,
                rowKey = s.RowKey,
                columnCode = s.PermitColumnCode,
                registryEntryId = s.PermitBId,
                validFrom = "2099-09-15",
            }).ConfigureAwait(false);
        Assert.True(add.StatusCode == HttpStatusCode.OK, $"add: {add.StatusCode}: {await add.Content.ReadAsStringAsync().ConfigureAwait(false)}");
    }
}
