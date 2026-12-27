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
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                var tableDefId = await db.ColumnDefs.Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(true);
                var calculated = await db.ColumnDefs.Where(c => c.TableDefId == tableDefId && c.MonthNumber == 10).Select(c => c.Id)
                    .SingleAsync().ConfigureAwait(true);
                var row = await db.TableRows.Where(r => r.PeriodKeyValue == YearAnchor && r.TableInstanceId == s.AnchorInstanceId).Select(r => r.Id)
                    .SingleAsync().ConfigureAwait(true);
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE cfg.TableDef SET LayoutKind = {(int)TableLayoutKind.PerPeriodInstance} WHERE Id = {tableDefId}").ConfigureAwait(true);
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE cfg.ColumnDef SET IsMonthColumn = 0, MonthNumber = NULL WHERE TableDefId = {tableDefId}").ConfigureAwait(true);
                Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                    $"UPDATE cfg.RowDef SET MonthNumber = {rowMonth} WHERE TableDefId = {tableDefId} AND RowKey = {s.RowKey}").ConfigureAwait(true));
                var formula = new FormulaDef(tableDefId, FormulaScope.Column, $"[{s.SepColumnCode}] * 2", ExpressionDialect.Template);
                formula.AssignColumn(calculated);
                db.FormulaDefs.Add(formula);
                db.CellValues.AddRange(
                    new CellValue(new CellAddress(new PeriodKey(YearAnchor), row, s.SepColumnId), tableDefId, new CellValueData { ValueNumeric = 12m }),
                    new CellValue(
                        new CellAddress(new PeriodKey(YearAnchor), row, calculated), tableDefId,
                        new CellValueData { ValueNumeric = 24m, IsCalculated = true }));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            EcrApiFactory created;
            Environment.SetEnvironmentVariable(RoutingFlag, "false");
            try
            {
                created = new EcrApiFactory(sql);
            }
            finally
            {
                Environment.SetEnvironmentVariable(RoutingFlag, null);
            }

            using var app = created;
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            var september = await SliceRowAsync(app, client, s, s.SeptemberInstanceId).ConfigureAwait(true);
            Assert.Equal(12m, Dec(september.GetProperty("cells").GetProperty(s.SepColumnCode)));

            using var add = await client.PostAsJsonAsync(
                new Uri($"{Base(s.DocumentId)}/rows", UriKind.Relative),
                new
                {
                    tableInstanceId = s.AnchorInstanceId,
                    rowKey = s.RowKey,
                    columnCode = s.PermitColumnCode,
                    registryEntryId = s.PermitBId,
                    validFrom = "2099-09-15",
                }).ConfigureAwait(true);
            Assert.True(add.StatusCode == HttpStatusCode.OK, $"add: {add.StatusCode}: {await add.Content.ReadAsStringAsync().ConfigureAwait(true)}");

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
}
