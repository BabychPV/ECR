// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewMonthLinkTests.cs
using System.Globalization;
using System.Text.RegularExpressions;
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
/// months-by-data: the "month is a row" views (<c>rpt.usp_GenerateMonthView</c>) put the month columns of one value into one column.
/// Which columns these are and which month each of them holds is told by the template (month of the column, <c>cfg.MonthInputAlias</c>),
/// not by a code that ends with <c>_M01</c>.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class ReportViewMonthLinkTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>A report reads <c>Volume</c> by month with the same numbers, whatever the codes of the month columns are.</summary>
    /// <param name="codes">Codes of the columns of January, February and March.</param>
    /// <param name="link">Name the template links the columns to; <c>null</c> - no links.</param>
    [Theory]
    [Trait("Requirement", "months-by-data")]
    [InlineData("Volume_M01,Volume_M02,Volume_M03", null)]
    [InlineData("JanVolume,FebVolume,MarVolume", "Volume")]
    [InlineData("Quantity_M02,Quantity_M03,Quantity_M01", "Volume")]
    public Task The_value_of_each_month_is_in_its_row_whatever_the_codes(string codes, string? link)
        => AssertMonthsAsync(codes, link, "Volume");

    /// <summary>
    /// Views that exist keep their columns: columns with the usual codes that also have a link for a methodology stay under the name a
    /// report already reads.
    /// </summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public Task A_link_does_not_rename_the_column_a_report_already_reads()
        => AssertMonthsAsync("Quantity_M01,Quantity_M02,Quantity_M03", "Volume", "Quantity");

    /// <summary>A column linked to two names belongs to neither of them in a report: it keeps its own code.</summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public async Task A_column_with_two_links_keeps_its_own_code()
    {
        foreach (var view in await BuildAsync(["JanMix", "FebMix", "MarMix"], "Volume,Density"))
        {
            var columns = (await ReadAsync($"SELECT c.name FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(N'rpt.[{view}_m]', N'V')"))
                .Select(c => (string)c[0]).ToList();
            Assert.Contains("JanMix", columns);
            Assert.DoesNotContain("Volume", columns);
            Assert.DoesNotContain("Density", columns);
        }
    }

    private async Task AssertMonthsAsync(string codes, string? link, string column)
    {
        foreach (var view in await BuildAsync(codes.Split(','), link))
        {
            var columns = await ReadAsync(
                $"SELECT c.name FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(N'rpt.[{view}_m]', N'V') ORDER BY c.column_id");
            Assert.Contains(column, columns.Select(c => (string)c[0]));

            var rows = await ReadAsync($"SELECT _Month, [{column}] FROM rpt.[{view}_m] WHERE [{column}] IS NOT NULL ORDER BY _Month");
            Assert.Equal(
                [(1, 101m), (2, 102m), (3, 103m)],
                rows.Select(r => (Convert.ToInt32(r[0], CultureInfo.InvariantCulture), Convert.ToDecimal(r[1], CultureInfo.InvariantCulture))));
        }
    }

    /// <summary>A yearly template in a monthly project: the value of month m (100 + m) lies in the instance of the period of month m.</summary>
    private async Task<string[]> BuildAsync(string[] codes, string? link)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(
            202601, columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns);
        await using var db = sql.CreateContext();
        var months = codes.Select((code, i) =>
        {
            var column = new ColumnDef(doc.TableDefId, EcrCode.Create(code), Text(code), 100 + i, CellDataType.Decimal);
            column.SetMonth(true, (byte)(i + 1));
            return column;
        }).ToList();
        db.ColumnDefs.AddRange(months);
        await db.SaveChangesAsync();
        if (link is not null)
        {
            db.MonthInputAliases.AddRange(link.Split(',').SelectMany(
                name => months.Select(c => new MonthInputAlias(doc.TableDefId, name, c.MonthNumber!.Value, c.Id))));
        }

        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {doc.TemplateVersionId}");
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
        version.Publish(publishedByUserId: 1, Now);
        await db.SaveChangesAsync();

        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0]).Select(r => r.RowKey).SingleAsync();
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        for (var m = 1; m <= months.Count; m++)
        {
            var key = new PeriodKey(202600 + m);
            var rowId = doc.RowIds[0];
            if (m > 1)
            {
                var start = new DateOnly(2026, m, 1);
                db.Periods.Add(new Period(doc.ProjectId, key, (byte)m, start, start.AddMonths(1).AddDays(-1)));
                await db.SaveChangesAsync();
                var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
                rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
                db.TableInstances.Add(new TableInstance(key, instanceId, doc.DocumentId, doc.TableDefId, Now));
                db.TableRows.Add(new TableRow(key, rowId, instanceId, rowKey, 1, Now));
                await db.SaveChangesAsync();
            }

            db.CellValues.Add(new CellValue(
                new CellAddress(key, rowId, months[m - 1].Id), doc.TableDefId, new CellValueData { ValueNumeric = 100 + m }));
            await db.SaveChangesAsync();
        }

        db.Database.SetCommandTimeout(120);
        var generator = new ReportViewGenerator(db);
        await generator.GenerateVersionViewsAsync(doc.TemplateVersionId, CancellationToken.None);
        await generator.GenerateStableViewsAsync(doc.TemplateId, doc.TemplateVersionId, CancellationToken.None);
        var template = await db.Templates.Where(t => t.Id == doc.TemplateId).Select(t => t.Code).SingleAsync();
        var table = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var stable = $"v_{template}_{doc.SheetCode}_{table}";
        return [.. new[] { $"{stable}_v{version.Version}", stable }.Select(n => Regex.Replace(n, "[^A-Za-z0-9_]", "_"))];
    }

    private async Task<List<object[]>> ReadAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(query, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object[]>();
        while (await reader.ReadAsync())
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }

        return rows;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
