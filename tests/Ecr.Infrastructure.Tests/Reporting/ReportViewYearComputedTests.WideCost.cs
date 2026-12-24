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
