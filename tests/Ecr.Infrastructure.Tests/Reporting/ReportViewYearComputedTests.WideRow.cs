// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.WideRow.cs
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>Diagnostics of rpt-wide-view-row-size: prints numbers and fails on purpose. Evidence only, never merged.</summary>
public sealed partial class ReportViewYearComputedTests
{
    private const string OneMonth = "_PeriodKey = 209901";

    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(40)]
    public async Task Wide_row_diagnostics(int groups)
    {
        var report = new StringBuilder().AppendLine().AppendLine(CultureInfo.InvariantCulture, $"### {groups} groups x 12 months = {groups * 12} columns");
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddWideVersionAsync(templateId, groups);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await SeedWideAsync(doc, v);
            var watch = Stopwatch.StartNew();
            await GenerateAsync(v.VersionId, routing: false);
            report.AppendLine(CultureInfo.InvariantCulture, $"generate the views: {watch.ElapsedMilliseconds} ms");
            await ExecuteAsync("UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableInstance;");
            int projectId;
            await using (var db = _sql.CreateContext())
            {
                projectId = await db.Documents.Where(d => d.Id == doc).Select(d => d.ProjectId).FirstAsync();
            }

            foreach (var (kind, view) in new[] { ("view of the version", Sanitize($"v_{tpl}_S_T_v1")), ("stable view", Sanitize($"v_{tpl}_S_T")) })
            {
                var where = $"WHERE _DocumentId = {doc} AND {OneMonth}";
                await ProbeAsync(report, $"{kind}, three columns", $"SELECT [G01_M01], [G02_M02], [G03_M03] FROM rpt.[{view}] {where}");
                await ProbeAsync(report, $"{kind}, COUNT(*)", $"SELECT COUNT(*) FROM rpt.[{view}] {where}");
                await ProbeAsync(report, $"{kind}, all columns", $"SELECT * FROM rpt.[{view}] {where}");
            }

            var months = Enumerable.Range(1, groups).SelectMany(g => Enumerable.Range(1, 12).Select(m => WideCode(g, m))).ToList();
            var (wideId, wide, published) = await PublishWideAsync(tpl, ReportDatasetSourceShape.Wide, months);
            report.AppendLine(CultureInfo.InvariantCulture, $"publish the data set of {months.Count} columns: {published} ms");
            var project = $"WHERE _ProjectId = {projectId}";
            await ProbeAsync(report, "data set, three columns", $"SELECT [G01_M01], [G02_M02], [G03_M03] FROM rpt.[{wide}] {project}");
            await ProbeAsync(report, "data set, the same query again", $"SELECT [G01_M01], [G02_M02], [G03_M03] FROM rpt.[{wide}] {project}");
            await ProbeAsync(report, "data set, three other columns", $"SELECT [G04_M01], [G05_M02], [G06_M03] FROM rpt.[{wide}] {project}");
            await ProbeAsync(report, "data set, ten columns", $"SELECT {Listed(months.Take(120).Where((_, i) => i % 12 == 0))} FROM rpt.[{wide}] {project}");
            await ProbeAsync(report, "data set, half of the columns", $"SELECT {Listed(months.Take(months.Count / 2))} FROM rpt.[{wide}] {project}");
            await ProbeAsync(report, "data set, all columns", $"SELECT * FROM rpt.[{wide}] {project}", months);
            await ProbeAsync(report, "data set, all columns again", $"SELECT * FROM rpt.[{wide}] {project}");
            await PreviewProbeAsync(report, "preview, wide", wideId, projectId);

            var families = Enumerable.Range(1, groups).Select(g => string.Create(CultureInfo.InvariantCulture, $"G{g:00}")).ToList();
            var (rowsId, rows, publishedRows) = await PublishWideAsync(tpl, ReportDatasetSourceShape.MonthRows, families);
            report.AppendLine(CultureInfo.InvariantCulture, $"publish rows by month: {publishedRows} ms");
            await ProbeAsync(report, "rows by month, all columns", $"SELECT * FROM rpt.[{rows}] {project}");
            await PreviewProbeAsync(report, "preview, rows by month", rowsId, projectId);

            // Eight people at once: the same query, then eight different sets of columns.
            foreach (var different in new[] { false, true })
            {
                await ExecuteAsync("DBCC FREEPROCCACHE WITH NO_INFOMSGS;");
                var all = Stopwatch.StartNew();
                var times = await Task.WhenAll(Enumerable.Range(1, 8).Select(async i =>
                {
                    var one = Stopwatch.StartNew();
                    var g = different ? i : 1;
                    try
                    {
                        await QueryAsync($"SELECT {Listed([WideCode(g, 1), WideCode(g, 2), WideCode(g, 3)])} FROM rpt.[{wide}] {project}");
                        return string.Create(CultureInfo.InvariantCulture, $"{one.ElapsedMilliseconds}");
                    }
                    catch (SqlException ex)
                    {
                        return string.Create(CultureInfo.InvariantCulture, $"{one.ElapsedMilliseconds} (error {ex.Number})");
                    }
                }));
                report.AppendLine(CultureInfo.InvariantCulture,
                    $"8 at once, {(different ? "different columns" : "the same query")}: {all.ElapsedMilliseconds} ms; each: {string.Join(", ", times)}");
            }

            var machine = (await QueryAsync("SELECT cpu_count, committed_target_kb / 1024, CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(40)) FROM sys.dm_os_sys_info"))[0];
            report.AppendLine(CultureInfo.InvariantCulture, $"server: {machine[0]} CPU, {machine[1]} MB, {machine[2]}");
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or DbUpdateException)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"STOPPED: {ex}");
        }
        finally
        {
            await CleanupAsync();
        }

        Assert.Fail(report.ToString());
    }

    private static string WideCode(int group, int month) => string.Create(CultureInfo.InvariantCulture, $"G{group:00}_M{month:00}");

    private static string Listed(IEnumerable<string> columns) => string.Join(", ", columns.Select(c => $"[{c}]"));

    /// <summary>Groups of twelve month columns: entered, by formula, calculated by a methodology, in turn.</summary>
    private async Task<Version> AddWideVersionAsync(int templateId, int groups)
    {
        await using var db = _sql.CreateContext();
        var version = new TemplateVersion(templateId, "1", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        _versions.Add(version.Id);
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var columns = new List<ColumnDef> { new(table.Id, EcrCode.Create("SHARED"), Name("SHARED"), 1, CellDataType.Decimal) };
        for (var g = 1; g <= groups; g++)
        {
            for (var m = 1; m <= 12; m++)
            {
                var column = new ColumnDef(
                    table.Id, EcrCode.Create(WideCode(g, m)), Name(WideCode(g, m)), columns.Count + 1,
                    (g % 3) switch { 1 => CellDataType.Decimal, 2 => CellDataType.Formula, _ => CellDataType.Calculated });
                column.SetMonth(true, (byte)m);
                columns.Add(column);
            }
        }

        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        version.Publish(1, Now);
        await db.SaveChangesAsync();
        return new Version(version.Id, table.Id, columns.ToDictionary(c => c.Code, c => c.Id, StringComparer.Ordinal));
    }

    /// <summary>A number of its own (group * 100 + month) in every month column, in the row and the month that own it.</summary>
    private async Task SeedWideAsync(long documentId, Version v)
    {
        await using var db = _sql.CreateContext();
        var projectId = await db.Documents.Where(d => d.Id == documentId).Select(d => d.ProjectId).FirstAsync();
        var unitId = await db.Units.Select(u => u.Id).FirstAsync();
        var methodology = new Methodology(EcrCode.Create("WID" + Guid.NewGuid().ToString("N")[..8]), Name("wide"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.CalculationBindings.AddRange(v.Cols
            .Where(c => c.Key.StartsWith('G') && int.Parse(c.Key[1..3], CultureInfo.InvariantCulture) % 3 == 0)
            .Select(c => new CalculationBinding(v.TableId, c.Value, methodology.Id, "O_" + c.Key, "{}")));
        await db.SaveChangesAsync();
        for (var month = 1; month <= 12; month++)
        {
            var period = 209900 + month;
            var (instance, row, _) = await InstanceAsync(documentId, period, v.TableId);
            var run = new CalculationRun(projectId, period, triggeredByUserId: 1, Now, documentId);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            run.Complete("Completed", Now, profileJson: null, errorMessage: null);
            run.MakeCurrent();
            await db.SaveChangesAsync();
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                SELECT {period}, {row}, c.Id, c.TableDefId, CAST(SUBSTRING(c.Code, 2, 2) AS int) * 100 + {month},
                       CASE WHEN c.DataType = {(int)CellDataType.Decimal} THEN 0 ELSE 1 END
                  FROM cfg.ColumnDef AS c
                 WHERE c.TableDefId = {v.TableId} AND c.MonthNumber = {month} AND c.DataType <> {(int)CellDataType.Calculated};
                INSERT INTO calc.CalculationResult
                    (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
                SELECT {period}, NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id}, {documentId}, {instance}, N'R1', N'O_' + c.Code,
                       CAST(SUBSTRING(c.Code, 2, 2) AS int) * 100 + {month}, {unitId}, 0
                  FROM cfg.ColumnDef AS c
                 WHERE c.TableDefId = {v.TableId} AND c.MonthNumber = {month} AND c.DataType = {(int)CellDataType.Calculated};
                """);
        }
    }

    private async Task<(int Revision, string View, long Milliseconds)> PublishWideAsync(
        string template, ReportDatasetSourceShape shape, List<string> columns)
    {
        var code = "Wide" + Guid.NewGuid().ToString("N")[..10];
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null,
            [.. columns.Select(c => new DatasetColumnSpec(c, ReportDatasetColumnKind.Number))],
            [
                new DatasetSourceSpec(
                    null, template, "S", "T", shape, null, null, null, null, null,
                    columns.ToDictionary(c => c, c => new DatasetMapSpec(ReportDatasetMapKind.Column, Column: c)), null),
            ]);
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(spec, Now, default))!.Value;
        var draft = await store.GetDraftAsync(id, default);
        Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, 1, "test", Now, default));
        var watch = Stopwatch.StartNew();
        var result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
        return (draft.RevisionId, result.ViewName, watch.ElapsedMilliseconds);
    }

    /// <summary>The preview as the page asks for it, with the time limit of the page.</summary>
    private async Task PreviewProbeAsync(StringBuilder report, string name, int revisionId, int projectId)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            await using var db = _sql.CreateContext();
            var preview = await new ReportDatasetViewGenerator(db).PreviewAsync(revisionId, projectId, null, null, null, 200, default);
            report.AppendLine(CultureInfo.InvariantCulture, $"{name}: {watch.ElapsedMilliseconds} ms, {preview.Rows.Count} rows of {preview.Columns.Count} columns");
        }
        catch (SqlException ex)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"{name}: ERROR {ex.Number} after {watch.ElapsedMilliseconds} ms: {ex.Message}");
        }
    }

    /// <summary>Time to the last row and, from the actual plan: compiling (ms, KB), size of the plan, pages.</summary>
    private async Task ProbeAsync(StringBuilder report, string name, string query, List<string>? expected = null)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using (var set = connection.CreateCommand())
        {
            set.CommandText = "SET STATISTICS XML ON;";
            await set.ExecuteNonQueryAsync();
        }

        var watch = Stopwatch.StartNew();
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 240;
            command.CommandText = query;
            var rows = 0;
            var wrong = 0;
            var plan = string.Empty;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows++;
                foreach (var code in expected ?? [])
                {
                    decimal? due = reader["_RowKey"] as string == "R1"
                        ? (int.Parse(code[1..3], CultureInfo.InvariantCulture) * 100) + int.Parse(code[5..], CultureInfo.InvariantCulture)
                        : null;
                    decimal? given = reader[code] is DBNull ? null : Convert.ToDecimal(reader[code], CultureInfo.InvariantCulture);
                    wrong += due == given ? 0 : 1;
                }
            }

            var last = watch.ElapsedMilliseconds;
            if (await reader.NextResultAsync() && await reader.ReadAsync())
            {
                plan = reader.GetValue(0).ToString() ?? string.Empty;
            }

            string Of(string attribute) => Regex.Match(plan, $" {attribute}=\"([^\"]+)\"").Groups[1].Value;
            var pages = Regex.Matches(plan, "ActualLogicalReads=\"([0-9]+)\"").Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            report.AppendLine(CultureInfo.InvariantCulture,
                $"{name}: {last} ms, {rows} rows, {(expected is null ? -1 : wrong)} wrong cells; compile {Of("CompileTime")} ms / {Of("CompileMemory")} KB, plan {Of("CachedPlanSize")} KB, grant {Of("GrantedMemory")} KB, {pages} pages, {Regex.Matches(plan, "<RelOp ").Count} operators, stop {Of("StatementOptmEarlyAbortReason")}");
        }
        catch (SqlException ex)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"{name}: ERROR {ex.Number} after {watch.ElapsedMilliseconds} ms: {ex.Message.Split('\n')[0]}");
        }
    }
}
