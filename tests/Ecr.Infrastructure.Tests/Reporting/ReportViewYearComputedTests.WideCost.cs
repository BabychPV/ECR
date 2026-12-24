using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>Diagnostics: cost before and after. Prints numbers and fails on purpose. Evidence only, never merged.</summary>
public sealed partial class ReportViewWideTableTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(40)]
    [InlineData(58)]
    public async Task Wide_cost(int groups)
    {
        var report = new StringBuilder().AppendLine().AppendLine(CultureInfo.InvariantCulture, $"### {groups * 12} columns");
            var columns = Enumerable.Range(1, groups).SelectMany(g => Enumerable.Range(1, 12)
                .Select(m => new WideColumn(YearCode(g, m), GroupType(g), (byte)m))).ToList();
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var methodology = await BindAsync(v, columns);
            var expected = columns.ToDictionary(c => c.Code, c => (object?)YearNumber(c.Code), StringComparer.Ordinal);
            for (var month = 1; month <= 12; month++)
            {
                await SeedPeriodAsync(doc, v, methodology, 209900 + month, columns.Where(c => c.Month == month).ToList(), expected);
            }

            var stable = Sanitize($"v_{tpl}_S_T");
            var project = await ProjectOfAsync(doc);
            foreach (var side in new[] { "base", "new", "base", "new" })
            {
                foreach (var name in new[] { "05-rpt-views.sql", "17-rpt-datasets.sql" })
                {
                    var path = side == "base"
                        ? Path.Combine(AppContext.BaseDirectory, "Reporting", "Golden", "base-" + name)
                        : Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", name);
                    foreach (var batch in Ecr.Infrastructure.Persistence.SqlBatches.Split(await File.ReadAllTextAsync(path)))
                    {
                        await ExecuteAsync(batch);
                    }
                }

                await ExecuteAsync($"DROP VIEW IF EXISTS rpt.[{stable}_b]; DROP VIEW IF EXISTS rpt.[{stable}_m]; DROP VIEW IF EXISTS rpt.[{stable}]; DROP VIEW IF EXISTS rpt.[{stable}_v1];");
                var watch = Stopwatch.StartNew();
                await GenerateAsync(v.VersionId, routing: false);
                var first = watch.ElapsedMilliseconds;
                watch.Restart();
                await GenerateAsync(v.VersionId, routing: false);
                report.AppendLine(CultureInfo.InvariantCulture, $"{side}: generation {first} ms, again {watch.ElapsedMilliseconds} ms");
                var three = columns.Where(c => c.Code is "G01_M01" or "G02_M02" or "G03_M03").ToList();
                var (_, narrow) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, three);
                foreach (var (what, query) in new[]
                {
                    ("data set of three columns", $"SELECT * FROM rpt.[{narrow}] WHERE _ProjectId = {project}"),
                    ("three columns of the view", $"SELECT _RowKey, [G01_M01], [G02_M02], [G03_M03] FROM rpt.[{stable}] WHERE _DocumentId = {doc} AND _PeriodKey = 209901"),
                    ("all columns of the view", $"SELECT * FROM rpt.[{stable}] WHERE _DocumentId = {doc} AND _PeriodKey = 209901"),
                    ("three columns by month", $"SELECT _RowKey, _Month, [G01], [G02], [G03] FROM rpt.[{stable}_m] WHERE _DocumentId = {doc}"),
                    ("all columns by month", $"SELECT * FROM rpt.[{stable}_m] WHERE _DocumentId = {doc}"),
                })
                {
                    report.AppendLine(CultureInfo.InvariantCulture, $"  {what}: {await CostAsync(query)}");
                }
            }

        Assert.Fail(report.ToString());
    }

    /// <summary>Many rows: does reading three columns stay dearer, and would smaller blocks help. Sides: base, blocks of 50, 20 and 10 numbers.</summary>
    [Theory]
    [InlineData(40, 50)]
    [InlineData(58, 50)]
    [InlineData(58, 500)]
    public async Task Wide_rows(int groups, int rows)
    {
        var report = new StringBuilder().AppendLine().AppendLine(CultureInfo.InvariantCulture, $"### {groups * 12} columns, {rows} rows");
        var columns = Enumerable.Range(1, groups).SelectMany(g => Enumerable.Range(1, 12)
            .Select(m => new WideColumn(YearCode(g, m), GroupType(g), (byte)m))).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var methodology = await BindAsync(v, columns);
        var expected = columns.ToDictionary(c => c.Code, c => (object?)YearNumber(c.Code), StringComparer.Ordinal);
        for (var month = 1; month <= 12; month++)
        {
            await SeedPeriodAsync(doc, v, methodology, 209900 + month, columns.Where(c => c.Month == month).ToList(), expected);
        }

        await ExecuteAsync($"""
            DECLARE @n TABLE (N int PRIMARY KEY);
            INSERT @n SELECT TOP ({rows - 1}) 2 + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_columns;
            DECLARE @new TABLE (PeriodKey int, Src bigint, Id bigint, TableInstanceId bigint, N int);
            INSERT @new (PeriodKey, Src, Id, TableInstanceId, N)
            SELECT r.PeriodKey, r.Id, NEXT VALUE FOR doc.TableRowSeq, r.TableInstanceId, n.N
              FROM doc.TableRow AS r JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId CROSS JOIN @n AS n
             WHERE ti.DocumentId = {doc} AND r.RowKey = N'R1';
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT x.PeriodKey, x.Id, x.TableInstanceId, CONCAT(N'R', x.N), x.N, SYSUTCDATETIME() FROM @new AS x;
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT c.PeriodKey, x.Id, c.ColumnDefId, c.TableDefId, c.ValueNumeric, c.IsCalculated
              FROM @new AS x JOIN doc.CellValue AS c ON c.PeriodKey = x.PeriodKey AND c.TableRowId = x.Src;
            INSERT calc.CalculationResult (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
            SELECT q.PeriodKey, NEXT VALUE FOR calc.CalculationResultSeq, q.CalculationRunId, q.MethodologyVersionId, q.DocumentId, q.TableInstanceId, CONCAT(N'R', n.N), q.OutputCode, q.Value, q.UnitId, 0
              FROM calc.CalculationResult AS q CROSS JOIN @n AS n WHERE q.DocumentId = {doc} AND q.SourceRowKey = N'R1';
            UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS calc.CalculationResult;
            """);

        var stable = Sanitize($"v_{tpl}_S_T");
        var project = await ProjectOfAsync(doc);
        foreach (var size in new[] { 0, 50, 20, 10 })
        {
            foreach (var name in new[] { "05-rpt-views.sql", "17-rpt-datasets.sql" })
            {
                var text = await File.ReadAllTextAsync(size == 0
                    ? Path.Combine(AppContext.BaseDirectory, "Reporting", "Golden", "base-" + name)
                    : Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", name));
                if (size is 10 or 20)
                {
                    text = Regex.Replace(text, @"([/%*]) 50\b", $"$1 {size}")
                        .Replace("(VALUES (0), (1), (2), (3), (4)) AS d (N)", size == 10 ? "(VALUES (0)) AS d (N)" : "(VALUES (0), (1)) AS d (N)", StringComparison.Ordinal);
                }

                foreach (var batch in Ecr.Infrastructure.Persistence.SqlBatches.Split(text))
                {
                    await ExecuteAsync(batch);
                }
            }

            await ExecuteAsync($"DROP VIEW IF EXISTS rpt.[{stable}_b]; DROP VIEW IF EXISTS rpt.[{stable}_m]; DROP VIEW IF EXISTS rpt.[{stable}]; DROP VIEW IF EXISTS rpt.[{stable}_v1];");
            try
            {
                await GenerateAsync(v.VersionId, routing: false);
                var (_, narrow) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, columns.Where(c => c.Code is "G01_M01" or "G02_M02" or "G03_M03").ToList());
                var (_, spread) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, columns.Where(c => c.Code is "G01_M01" or "G20_M02" or "G39_M03").ToList());
                report.AppendLine(CultureInfo.InvariantCulture, $"block {size} (0 - before):");
                foreach (var (what, query) in new[]
                {
                    ("data set, 3 columns of one block", $"SELECT * FROM rpt.[{narrow}] WHERE _ProjectId = {project}"),
                    ("data set, 3 columns of three blocks", $"SELECT * FROM rpt.[{spread}] WHERE _ProjectId = {project}"),
                    ("view, 3 columns of one block", $"SELECT _RowKey, [G01_M01], [G02_M02], [G03_M03] FROM rpt.[{stable}] WHERE _DocumentId = {doc} AND _PeriodKey = 209901"),
                    ("view, 3 columns of three blocks", $"SELECT _RowKey, [G01_M01], [G20_M02], [G39_M03] FROM rpt.[{stable}] WHERE _DocumentId = {doc} AND _PeriodKey = 209901"),
                    ("view, all columns", $"SELECT * FROM rpt.[{stable}] WHERE _DocumentId = {doc} AND _PeriodKey = 209901"),
                })
                {
                    report.AppendLine(CultureInfo.InvariantCulture, $"  {what}: {await CostAsync(query)}");
                }
            }
            catch (Exception ex) when (ex is SqlException or Xunit.Sdk.XunitException)
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"block {size}: {ex.Message[..Math.Min(300, ex.Message.Length)]}");
            }
        }

        Assert.Fail(report.ToString());
    }

    [Theory]
    [InlineData(200)]
    [InlineData(300)]
    [InlineData(400)]
    [InlineData(500)]
    [InlineData(700)]
    public async Task Wide_dates(int count)
    {
        var report = new StringBuilder().AppendLine().AppendLine(CultureInfo.InvariantCulture, $"### {count} dates");
            var columns = Codes("D", count, CellDataType.Date).Concat(Codes("K", 20, CellDataType.Calculated)).ToList();
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var values = columns.ToDictionary(c => c.Code, MixedValue, StringComparer.Ordinal);
            await SeedPeriodAsync(doc, v, await BindAsync(v, columns), 209901, columns, values);
            await GenerateAsync(v.VersionId, routing: false);
            var (revision, dataset) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, columns);
            var project = await ProjectOfAsync(doc);
            report.AppendLine("  view: " + await CostAsync($"SELECT * FROM rpt.[{Sanitize($"v_{tpl}_S_T")}] WHERE _DocumentId = {doc}"));
            report.AppendLine("  data set: " + await CostAsync($"SELECT * FROM rpt.[{dataset}] WHERE _ProjectId = {project}"));
            try
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"  preview: {(await PreviewRowsAsync(revision, doc)).Count} rows");
            }
            catch (Exception ex) when (ex is Ecr.Application.Errors.BusinessRuleException or SqlException)
            {
                report.AppendLine("  preview: " + ex.Message);
            }

        Assert.Fail(report.ToString());
    }

    private async Task ExecuteReadAsync(string query)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 240;
        command.CommandText = query;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
        }
    }

    private async Task<string> CostAsync(string query)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 240;
        command.CommandText = "SET STATISTICS XML ON; " + query + " OPTION (RECOMPILE);";
        try
        {
            var plain = Stopwatch.StartNew();
            await ExecuteReadAsync(query);
            plain.Stop();
            var plan = string.Empty;
            await using var reader = await command.ExecuteReaderAsync();
            do
            {
                var isPlan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.OrdinalIgnoreCase);
                while (await reader.ReadAsync())
                {
                    plan = isPlan ? reader.GetString(0) : plan;
                }
            }
            while (await reader.NextResultAsync());

            string Of(string attribute) => Regex.Match(plan, $" {attribute}=\"([^\"]+)\"").Groups[1].Value;
            var pages = Regex.Matches(plan, "ActualLogicalReads=\"([0-9]+)\"").Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            return string.Create(CultureInfo.InvariantCulture, $"{plain.ElapsedMilliseconds} ms, compile {Of("CompileTime")} ms, CPU {Of("CpuTime")} ms, {pages} pages");
        }
        catch (SqlException ex)
        {
            return string.Create(CultureInfo.InvariantCulture, $"error {ex.Number}");
        }
    }
}
