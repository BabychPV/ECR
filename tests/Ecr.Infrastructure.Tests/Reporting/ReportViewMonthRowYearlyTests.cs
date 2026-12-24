using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// P-1130 AC-20 (integ-document-move): річний шаблон (<c>TemplateVersion.Layout = 1</c>) у МІСЯЧНОМУ проєкті має по екземпляру
/// таблиці в кожному періоді, і широка вʼюха повторює рядок (з усіма місяцями) у кожному. <c>_m</c> дає кожен місяць лише в
/// СВОЄМУ періоді (немісячне й місяць без періоду - у першому періоді року), тож SUM по <c>_m</c> не множиться на число періодів.
/// </summary>
/// <remarks>
/// Мутація (збірка ОК): прибрати <c>WHERE w.[_PeriodKey] = CASE ...</c> у <c>rpt.usp_GenerateMonthView</c> - тест червоний
/// (рядків 2 x 13 замість 13).
/// </remarks>
[Collection("SqlServer")]
public sealed class ReportViewMonthRowYearlyTests(SqlServerFixture sql)
{
    [Fact]
    [Trait("Requirement", "ФВ-10.13")]
    public async Task Yearly_sheet_in_monthly_project_gives_each_month_once_in_its_own_period()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(202601, columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns);
        var now = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

        await using (var db = sql.CreateContext())
        {
            var added = new List<ColumnDef>();
            for (var m = 1; m <= 12; m++)
            {
                var c = new ColumnDef(doc.TableDefId, EcrCode.Create($"QTY_M{m:00}"), Text($"QTY_M{m:00}"), 100 + m, CellDataType.Decimal);
                c.SetMonth(true, (byte)m);
                added.Add(c);
            }

            added.Add(new ColumnDef(doc.TableDefId, EcrCode.Create("ANN"), Text("annual"), 400, CellDataType.Decimal));
            db.ColumnDefs.AddRange(added);
            await db.SaveChangesAsync();

            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {doc.TemplateVersionId}");
            var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
            version.Publish(publishedByUserId: 1, now);
            await db.SaveChangesAsync();

            // Другий період проєкту й екземпляр таблиці в ньому (як після перенесення річного документа в місячний проєкт).
            var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0]).Select(r => r.RowKey).SingleAsync();
            var key2 = new PeriodKey(202602);
            db.Periods.Add(new Period(doc.ProjectId, key2, 2, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28)));
            await db.SaveChangesAsync();
            var loader = new BulkCellLoader(sql.ConnectionString, 1000);
            var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(key2, instanceId, doc.DocumentId, doc.TableDefId, now));
            db.TableRows.Add(new TableRow(key2, rowId, instanceId, rowKey, 1, now));
            await db.SaveChangesAsync();
        }

        string stable;
        await using (var db = sql.CreateContext())
        {
            db.Database.SetCommandTimeout(120);
            var generator = new ReportViewGenerator(db);
            await generator.GenerateVersionViewsAsync(doc.TemplateVersionId, CancellationToken.None);
            await generator.GenerateStableViewsAsync(doc.TemplateId, doc.TemplateVersionId, CancellationToken.None);
            var template = await db.Templates.SingleAsync(t => t.Id == doc.TemplateId);
            var table = await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId);
            stable = System.Text.RegularExpressions.Regex.Replace($"v_{template.Code}_{doc.SheetCode}_{table.Code}", "[^A-Za-z0-9_]", "_");
        }

        // Широка (D-53) повторює рядок у кожному періоді - саме звідси множення сум.
        Assert.Equal(2, await CountAsync($"SELECT COUNT(*) FROM rpt.[{stable}]"));

        var rows = await ReadAsync($"SELECT _Month, _PeriodKey FROM rpt.[{stable}_m] ORDER BY _Month");
        Assert.Equal(13, rows.Count);                                   // 12 місяців + рядок 0, кожен рівно раз
        Assert.Equal(13, rows.Select(r => r.Month).Distinct().Count());
        Assert.Equal(202601, rows.Single(r => r.Month == 0).Period);   // немісячне - у першому періоді
        Assert.Equal(202601, rows.Single(r => r.Month == 1).Period);
        Assert.Equal(202602, rows.Single(r => r.Month == 2).Period);   // місяць із власним періодом - у ньому
        Assert.Equal(202601, rows.Single(r => r.Month == 7).Period);   // місяць без періоду - у першому періоді року
    }

    /// <summary>
    /// rpt-month-rows-by-field: the month of a column is its own field (<c>ColumnDef.MonthNumber</c>), whatever its code. A table whose columns
    /// are called January and February is split into the same rows as one with QTY_M01 and QTY_M02.
    /// </summary>
    [Theory]
    [InlineData("QTY_M01", "QTY_M02")]
    [InlineData("January", "February")]
    [InlineData("M01", "M02")]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task Month_rows_follow_the_month_of_the_column_not_its_code(string january, string february)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(202601, columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns);
        string view;
        await using (var db = sql.CreateContext())
        {
            db.Database.SetCommandTimeout(120);
            byte month = 0;
            foreach (var code in new[] { january, february })
            {
                var column = new ColumnDef(doc.TableDefId, EcrCode.Create(code), Text(code), 100 + ++month, CellDataType.Decimal);
                column.SetMonth(true, month);
                db.ColumnDefs.Add(column);
            }

            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {doc.TemplateVersionId}");
            var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
            version.Publish(publishedByUserId: 1, new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc));
            await db.SaveChangesAsync();

            var generator = new ReportViewGenerator(db);
            await generator.GenerateVersionViewsAsync(doc.TemplateVersionId, CancellationToken.None);
            await generator.GenerateStableViewsAsync(doc.TemplateId, doc.TemplateVersionId, CancellationToken.None);
            var template = await db.Templates.SingleAsync(t => t.Id == doc.TemplateId);
            var table = await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId);
            view = System.Text.RegularExpressions.Regex.Replace($"v_{template.Code}_{doc.SheetCode}_{table.Code}_m", "[^A-Za-z0-9_]", "_");
        }

        var months = (await ReadAsync($"SELECT _Month, _PeriodKey FROM rpt.[{view}] ORDER BY _Month")).Select(r => (int)r.Month);

        Assert.Equal([0, 1, 2], months);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private async Task<int> CountAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(query, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task<List<(int Month, int Period)>> ReadAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(query, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var list = new List<(int, int)>();
        while (await reader.ReadAsync())
        {
            list.Add((Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture)));
        }

        return list;
    }
}
