// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.OneMonthResult.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>rpt-wide-view-wrong-month: a result of one month was shown in the columns of all twelve.</summary>
public sealed partial class ReportViewYearComputedTests
{
    private const int Months = 12;

    /// <summary>
    /// Two tables of a year sheet that had a sheet per month in an older version, twelve columns for one output each, and one calculated
    /// month each: the first table May, the second November. Every row of the year gives the number in the column of that month alone, and
    /// the rows by month add up to the number once. The view of the version and the one without a version number say the same.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-wide-view-wrong-month")]
    public async Task A_result_of_one_month_stands_in_the_column_of_that_month_alone()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            (string Table, string Output, int Month, decimal Value)[] cases = [("FIRST", "DUST", 5, 12.5m), ("SECOND", "SMOKE", 11, 0.75m)];
            var older = await AddResultTablesAsync(templateId, "1", TableLayoutKind.PerPeriodInstance, cases);
            var year = await AddResultTablesAsync(templateId, "2", TableLayoutKind.MonthsInColumns, cases);
            await SetLayoutAsync(year.VersionId, 1);
            var document = await NewDocumentAsync(year.VersionId, PeriodKind.Monthly);
            foreach (var c in cases)
            {
                await CalculatedMonthAsync(document, year.Tables[c.Table], c.Output, c.Month, c.Value);
            }

            await GenerateAsync(older.VersionId, routing: false);
            await GenerateAsync(year.VersionId, routing: false);

            foreach (var c in cases)
            {
                var expected = Enumerable.Range(1, Months).Select(m => m == c.Month ? c.Value : (decimal?)null).ToList();
                var columns = string.Join(", ", Enumerable.Range(1, Months).Select(m => $"[{c.Output}_M{m:00}]"));
                var stable = Sanitize($"v_{tpl}_S_{c.Table}");
                foreach (var view in new[] { stable, stable + "_v2" })
                {
                    var rows = await QueryAsync(
                        $"SELECT {columns} FROM rpt.[{view}] WHERE _DocumentId = {document} AND _RowKey = N'R1' ORDER BY _PeriodKey");
                    Assert.Equal(Months, rows.Count);
                    Assert.All(rows, row => Assert.Equal(expected, row.Select(x => (decimal?)x)));
                }

                var sum = Assert.Single(await QueryAsync($"SELECT SUM([{c.Output}]) FROM rpt.[{stable}_m] WHERE _DocumentId = {document}"));
                Assert.Equal(c.Value, (decimal?)sum[0]);
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>A published version with one sheet and, for each case, a table with twelve calculated month columns.</summary>
    private async Task<(int VersionId, Dictionary<string, int> Tables)> AddResultTablesAsync(
        int templateId, string number, TableLayoutKind layoutKind, IEnumerable<(string Table, string Output, int Month, decimal Value)> cases)
    {
        await using var db = _sql.CreateContext();
        var version = new TemplateVersion(templateId, number, 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        _versions.Add(version.Id);
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var tables = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in cases)
        {
            var table = new TableDef(sheet.Id, EcrCode.Create(c.Table), Name(c.Table), tables.Count + 1, layoutKind, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            tables.Add(c.Table, table.Id);
            for (var m = 1; m <= Months; m++)
            {
                var code = $"{c.Output}_M{m:00}";
                var column = new ColumnDef(table.Id, EcrCode.Create(code), Name(code), m, CellDataType.Calculated);
                column.SetMonth(true, (byte)m);
                db.ColumnDefs.Add(column);
            }
        }

        await db.SaveChangesAsync();
        version.Publish(1, Now);
        await db.SaveChangesAsync();
        return (version.Id, tables);
    }

    /// <summary>All twelve months opened, every month column bound to one output, and a current run with a number for one month only.</summary>
    private async Task CalculatedMonthAsync(long documentId, int tableId, string output, int month, decimal value)
    {
        long instanceId = 0;
        for (var m = 1; m <= Months; m++)
        {
            var opened = await InstanceAsync(documentId, 209900 + m, tableId);
            instanceId = m == month ? opened.Instance : instanceId;
        }

        await using var db = _sql.CreateContext();
        var projectId = await db.Documents.Where(d => d.Id == documentId).Select(d => d.ProjectId).FirstAsync();
        var methodology = new Methodology(EcrCode.Create("OM" + Guid.NewGuid().ToString("N")[..8]), Name("one month"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        db.CalculationBindings.AddRange((await db.ColumnDefs.Where(c => c.TableDefId == tableId).Select(c => c.Id).ToListAsync())
            .Select(id => new CalculationBinding(tableId, id, methodology.Id, output, "{}")));
        var run = new CalculationRun(projectId, 209900 + month, triggeredByUserId: 1, Now, documentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        run.Complete("Completed", Now, profileJson: null, errorMessage: null);
        run.MakeCurrent();
        await db.SaveChangesAsync();
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationResult
                (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
            VALUES ({209900 + month}, NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id}, {documentId}, {instanceId}, N'R1', {output}, {value}, {unitId}, 0);
            """);
    }
}
