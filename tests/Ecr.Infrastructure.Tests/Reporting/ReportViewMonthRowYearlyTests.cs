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
            view = System.Text.RegularExpressions.Regex.Replace($"v_{template.Code}_{doc.SheetCode}_{table.Code}" + (january == "QTY_M01" ? "_m" : "_mm"), "[^A-Za-z0-9_]", "_");
        }

        var months = (await ReadAsync($"SELECT _Month, _PeriodKey FROM rpt.[{view}] ORDER BY _Month")).Select(r => (int)r.Month);

        Assert.Equal([0, 1, 2], months);
    }

    /// <summary>
    /// The names a "month is a row" view gives today never change: columns with the usual code are gathered under the name in the code,
    /// every other column keeps its own. A value found by the month of its columns is in a second view, under a name that comes last.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task Names_of_today_stay_in_their_order(int layout)
    {
        var (today, names, _) = await NamesAsync(layout, "_m");

        Assert.Equal(today, names);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_value_found_by_its_months_has_the_name_of_the_table_and_comes_last(int layout)
    {
        var (today, names, table) = await NamesAsync(layout, "_mm");

        Assert.Equal([.. today, table], names);
    }

    /// <summary>QTY_M01, QTY_M02 (usual codes), January and February (any other), a text and a shared number; names without the service ones.</summary>
    private async Task<(List<string> Today, List<string> Names, string Table)> NamesAsync(int layout, string suffix)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(202601, columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(120);
        var ordinal = 100;
        foreach (var (code, month, type) in new (string, byte?, CellDataType)[]
                 {
                     ("QTY_M01", 1, CellDataType.Decimal), ("QTY_M02", 2, CellDataType.Decimal), ("January", 1, CellDataType.Decimal),
                     ("NOTE", null, CellDataType.String), ("February", 2, CellDataType.Decimal), ("ANN", null, CellDataType.Decimal),
                 })
        {
            var column = new ColumnDef(doc.TableDefId, EcrCode.Create(code), Text(code), ++ordinal, type);
            if (month is not null)
            {
                column.SetMonth(true, month);
            }

            db.ColumnDefs.Add(column);
        }

        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = {layout} WHERE Id = {doc.TemplateVersionId}");
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
        version.Publish(publishedByUserId: 1, new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc));
        await db.SaveChangesAsync();
        var generator = new ReportViewGenerator(db);
        await generator.GenerateVersionViewsAsync(doc.TemplateVersionId, CancellationToken.None);
        await generator.GenerateStableViewsAsync(doc.TemplateId, doc.TemplateVersionId, CancellationToken.None);
        var template = await db.Templates.SingleAsync(t => t.Id == doc.TemplateId);
        var table = await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId);
        var view = System.Text.RegularExpressions.Regex.Replace($"v_{template.Code}_{doc.SheetCode}_{table.Code}", "[^A-Za-z0-9_]", "_");

        // The wide view is the measure: the two columns with the usual code become one, in the place of the first.
        var today = (await ColumnNamesAsync(db, view)).Where(n => n != "QTY_M02").Select(n => n == "QTY_M01" ? "QTY" : n).ToList();
        Assert.Contains("January", today);
        return (today, await ColumnNamesAsync(db, view + suffix), table.Code);
    }

    private static async Task<List<string>> ColumnNamesAsync(EcrDbContext db, string view)
        => await db.Database.SqlQuery<string>(
                $"SELECT name AS Value FROM sys.columns WHERE object_id = OBJECT_ID({"rpt." + view}) AND name NOT LIKE '[_]%' ORDER BY column_id OFFSET 0 ROWS")
            .ToListAsync();

    /// <summary>
    /// The order of the rules (<c>rpt.fn_MonthFamilies</c>): the usual code, the link of the template, one header group with each month
    /// once, the same place in the group of its month. A column that fits none is left as it is.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task The_name_of_a_month_column_follows_the_rules_in_their_order()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(202601, columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns);
        await using var db = sql.CreateContext();
        var groups = new Dictionary<string, int>();
        foreach (var code in new[] { "YEAR", "JAN", "FEB" })
        {
            var group = new ColumnHeaderGroupDef(doc.TableDefId, EcrCode.Create(code), Text(code), groups.Count + 1);
            db.ColumnHeaderGroupDefs.Add(group);
            await db.SaveChangesAsync();
            groups[code] = group.Id;
        }

        var columns = new Dictionary<string, ColumnDef>();
        foreach (var (code, month, group) in new (string, byte, string?)[]
                 {
                     ("QTY_M01", 1, null), ("QTY_M02", 2, null),                    // the usual code
                     ("L1", 1, null), ("L2", 2, null),                              // linked, by two names
                     ("Y1", 1, "YEAR"), ("Y2", 2, "YEAR"),                          // one group, each month once
                     ("P1", 1, "JAN"), ("Q1", 1, "JAN"), ("P2", 2, "FEB"), ("Q2", 2, "FEB"), // the group of the month
                     ("LONE", 3, null), ("LONE2", 3, null),                         // no rule
                 })
        {
            var column = columns[code] = new ColumnDef(doc.TableDefId, EcrCode.Create(code), Text(code), 100 + columns.Count, CellDataType.Decimal);
            column.SetMonth(true, month);
            column.SetHeaderGroup(group is null ? null : groups[group]);
            db.ColumnDefs.Add(column);
        }

        await db.SaveChangesAsync();
        foreach (var name in new[] { "Zeta", "Alpha" })
        {
            db.MonthInputAliases.Add(new MonthInputAlias(doc.TableDefId, name, 1, columns["L1"].Id));
            db.MonthInputAliases.Add(new MonthInputAlias(doc.TableDefId, name, 2, columns["L2"].Id));
        }

        db.MonthInputAliases.Add(new MonthInputAlias(doc.TableDefId, "Other", 1, columns["QTY_M01"].Id));
        await db.SaveChangesAsync();

        var found = await db.Database.SqlQuery<string>(
                $"SELECT CONCAT(Code, '=', Family, '/', OtherName) AS Value FROM rpt.fn_MonthFamilies({doc.TableDefId})")
            .ToListAsync();

        Assert.Equal(
            [
                "L1=Alpha/Zeta", "L2=Alpha/Zeta", "LONE2=/", "LONE=/", "P1=P1/", "P2=P1/", "Q1=Q1/", "Q2=Q1/", "QTY_M01=QTY/", "QTY_M02=QTY/",
                "Y1=" + (await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId)).Code + "/",
                "Y2=" + (await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId)).Code + "/",
            ],
            found.Order(StringComparer.Ordinal));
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
