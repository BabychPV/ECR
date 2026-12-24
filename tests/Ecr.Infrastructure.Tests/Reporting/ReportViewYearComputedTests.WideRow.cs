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
    [InlineData(20)]
    [InlineData(40)]
    [InlineData(58)]
    public async Task Wide_row_variants(int groups)
    {
        var report = new StringBuilder().AppendLine().AppendLine(CultureInfo.InvariantCulture, $"### {groups} groups x 12 months = {groups * 12} columns");
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddWideVersionAsync(templateId, groups);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await SeedWideAsync(doc, v);
            await GenerateAsync(v.VersionId, routing: false);
            await ExecuteAsync("UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableInstance;");
            int projectId;
            await using (var db = _sql.CreateContext())
            {
                projectId = await db.Documents.Where(d => d.Id == doc).Select(d => d.ProjectId).FirstAsync();
            }

            var stable = Sanitize($"v_{tpl}_S_T");
            var months = Enumerable.Range(1, groups).SelectMany(g => Enumerable.Range(1, 12).Select(m => WideCode(g, m))).ToList();
            var (_, wide, _) = await PublishWideAsync(tpl, ReportDatasetSourceShape.Wide, months);
            var original = await DefinitionAsync(stable);
            var types = await TypesAsync(stable);
            var oneMonth = $"_DocumentId = {doc} AND {OneMonth}";
            var project = $"_ProjectId = {projectId}";
            var viewCells = await CellsAsync(stable, $"_DocumentId = {doc}", months);
            var yearCells = await CellsAsync(wide, project, months);
            var year = await DefinitionAsync(wide);
            report.AppendLine(CultureInfo.InvariantCulture, $"cells of today's text: view {viewCells.Count} ({viewCells.Values.Count(x => x is not null)} with a value), data set {yearCells.Count} ({yearCells.Values.Count(x => x is not null)})");
            var beside = Sanitize($"v_{tpl}_S_T") + "_b";
            var yearBlocks = WideViewBlocks.Year(year, beside, out var chunks);
            var companion = WideViewBlocks.Companion(WideViewBlocks.View(original), stable, beside, chunks);
            await ExecuteAsync(companion);
            report.AppendLine(CultureInfo.InvariantCulture, $"the view beside: {companion.Length} characters, {chunks.Count} blocks, columns {string.Join(",", chunks.Select(c => c.Length))}");
            foreach (var (name, text, yearText) in new[]
            {
                ("base", original, year),
                ("blocks in the view", WideViewBlocks.View(original), year),
                ("blocks in the view and the view beside", WideViewBlocks.View(original), yearBlocks),
            })
            {
                await AlterAsync(text);
                await AlterAsync(yearText);
                report.AppendLine(CultureInfo.InvariantCulture, $"--- {name}: text {text.Length} / {yearText.Length} characters, changed {text != original} / {yearText != year}, same column types {types.SequenceEqual(await TypesAsync(stable))}");
                await ProbeAsync(report, $"{name}: stable view, all columns", $"SELECT * FROM rpt.[{stable}] WHERE {oneMonth}", months, viewCells);
                await ProbeAsync(report, $"{name}: stable view, all columns and months", $"SELECT * FROM rpt.[{stable}] WHERE _DocumentId = {doc}", months, viewCells);
                await ProbeAsync(report, $"{name}: data set, three columns", $"SELECT _RowKey, _PeriodKey, [G01_M01], [G02_M02], [G03_M03] FROM rpt.[{wide}] WHERE {project}", ["G01_M01", "G02_M02", "G03_M03"], yearCells);
                await ProbeAsync(report, $"{name}: data set, half of the columns", $"SELECT _RowKey, _PeriodKey, {Listed(months.Take(months.Count / 2))} FROM rpt.[{wide}] WHERE {project}", [.. months.Take(months.Count / 2)], yearCells);
                await ProbeAsync(report, $"{name}: data set, all columns", $"SELECT * FROM rpt.[{wide}] WHERE {project}", months, yearCells);
            }

            // The views as if the table had only the columns a data set takes: what a source of its own columns would cost.
            foreach (var taken in new[] { groups / 2 })
            {
                await ExecuteAsync($"UPDATE cfg.ColumnDef SET IsDeleted = CASE WHEN CAST(SUBSTRING(Code, 2, 2) AS int) <= {taken} THEN 0 ELSE 1 END WHERE TableDefId = {v.TableId} AND Code LIKE N'G__[_]M__';");
                await GenerateAsync(v.VersionId, routing: false);
                var own = months.Take(taken * 12).ToList();
                var (_, narrow, _) = await PublishWideAsync(tpl, ReportDatasetSourceShape.Wide, own);
                await ProbeAsync(report, $"--- only {own.Count} columns: base, all columns", $"SELECT * FROM rpt.[{narrow}] WHERE {project}", own, yearCells);
                await AlterAsync(WideViewBlocks.View(await DefinitionAsync(stable)));
                await ProbeAsync(report, $"only {own.Count} columns: blocks in the view, all columns", $"SELECT * FROM rpt.[{narrow}] WHERE {project}", own, yearCells);
            }

            await ExecuteAsync($"DROP VIEW IF EXISTS rpt.[{beside}];");
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or DbUpdateException or RegexMatchTimeoutException)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"STOPPED: {ex}");
        }
        finally
        {
            await CleanupAsync();
        }

        Assert.Fail(report.ToString());
    }

    /// <summary>Where 8618 begins, against the estimate of the row: entered 51, by formula 34, calculated 68 bytes a column.</summary>
    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    public async Task Wide_row_limit(int groups)
    {
        var bytes = Enumerable.Range(1, groups).Sum(g => 12 * ((g % 3) switch { 1 => 51, 2 => 34, _ => 68 }));
        var report = new StringBuilder().AppendLine().AppendLine(CultureInfo.InvariantCulture, $"### limit: {groups * 12} columns, estimate {bytes} bytes");
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddWideVersionAsync(templateId, groups);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await SeedWideAsync(doc, v);
            await GenerateAsync(v.VersionId, routing: false);
            var stable = Sanitize($"v_{tpl}_S_T");
            var months = Enumerable.Range(1, groups).SelectMany(g => Enumerable.Range(1, 12).Select(m => WideCode(g, m))).ToList();
            var cells = await CellsAsync(stable, $"_DocumentId = {doc}", months);
            var query = $"SELECT * FROM rpt.[{stable}] WHERE _DocumentId = {doc} AND {OneMonth}";
            await ProbeAsync(report, "base: at the limit, all columns", query, months, cells);
            await AlterAsync(WideViewBlocks.View(await DefinitionAsync(stable)));
            await ProbeAsync(report, "blocks: at the limit, all columns", query, months, cells);
        }
        finally
        {
            await CleanupAsync();
        }

        Assert.Fail(report.ToString());
    }

    private async Task<List<string>> TypesAsync(string view)
        => [.. (await QueryAsync($"SELECT CONCAT(c.name, N' ', TYPE_NAME(c.user_type_id), N'(', c.[precision], N',', c.scale, N')') FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(N'rpt.[{view}]') AND c.name LIKE N'G__[_]M__' ORDER BY c.column_id")).Select(r => (string)r[0]!)];

    private Task AlterAsync(string text)
        => ExecuteAsync(new Regex(@"\bCREATE\s+(OR\s+ALTER\s+)?VIEW\b", RegexOptions.None, TimeSpan.FromSeconds(5)).Replace(text, "ALTER VIEW", 1));

    /// <summary>Every number of today's text, sixty columns at a time.</summary>
    private async Task<Dictionary<string, decimal?>> CellsAsync(string view, string where, List<string> columns)
    {
        var cells = new Dictionary<string, decimal?>(StringComparer.Ordinal);
        foreach (var chunk in columns.Chunk(60))
        {
            foreach (var row in await QueryAsync($"SELECT _RowKey, _PeriodKey, {Listed(chunk)} FROM rpt.[{view}] WHERE {where}"))
            {
                for (var i = 0; i < chunk.Length; i++)
                {
                    cells.Add($"{row[0]}|{row[1]}|{chunk[i]}", (decimal?)row[i + 2]);
                }
            }
        }

        return cells;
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
                SELECT {period}, {row}, c.Id, c.TableDefId, CASE CAST(SUBSTRING(c.Code, 2, 2) AS int) % 5 WHEN 0 THEN 0 WHEN 1 THEN -{month}.1234567890123456 WHEN 2 THEN 123456789012.1234567890123456
                            ELSE CAST(SUBSTRING(c.Code, 2, 2) AS int) * 100 + {month} END,
                       CASE WHEN c.DataType = {(int)CellDataType.Decimal} THEN 0 ELSE 1 END
                  FROM cfg.ColumnDef AS c
                 WHERE c.TableDefId = {v.TableId} AND c.MonthNumber = {month} AND CAST(SUBSTRING(c.Code, 2, 2) AS int) % 7 <> 4 AND c.DataType <> {(int)CellDataType.Calculated};
                INSERT INTO calc.CalculationResult
                    (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
                SELECT {period}, NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id}, {documentId}, {instance}, N'R1', N'O_' + c.Code,
                       CASE CAST(SUBSTRING(c.Code, 2, 2) AS int) % 5 WHEN 0 THEN 0 WHEN 1 THEN -{month}.1234567890123456 WHEN 2 THEN 123456789012.1234567890123456
                            ELSE CAST(SUBSTRING(c.Code, 2, 2) AS int) * 100 + {month} END, {unitId}, 0
                  FROM cfg.ColumnDef AS c
                 WHERE c.TableDefId = {v.TableId} AND c.MonthNumber = {month} AND CAST(SUBSTRING(c.Code, 2, 2) AS int) % 7 <> 4 AND c.DataType = {(int)CellDataType.Calculated};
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

    /// <summary>Time to the last row and, from the actual plan: compiling (ms, KB), size of the plan, pages.</summary>
    private async Task ProbeAsync(StringBuilder report, string name, string query, List<string> columns, Dictionary<string, decimal?> expected)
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
            var full = 0;
            var plan = string.Empty;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows++;
                foreach (var code in columns)
                {
                    decimal? given = reader[code] is DBNull ? null : (decimal)reader[code];
                    wrong += expected.TryGetValue($"{reader["_RowKey"]}|{reader["_PeriodKey"]}|{code}", out var due) && due == given ? 0 : 1;
                    full += given is null ? 0 : 1;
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
                $"{name}: {last} ms, {rows} rows, {full} values, {wrong} wrong cells; compile {Of("CompileTime")} ms / {Of("CompileMemory")} KB, plan {Of("CachedPlanSize")} KB, grant {Of("GrantedMemory")} KB, {pages} pages, {Regex.Count(plan, "<RelOp ")} operators, stop {Of("StatementOptmEarlyAbortReason")}");
        }
        catch (SqlException ex)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"{name}: ERROR {ex.Number} after {watch.ElapsedMilliseconds} ms: {ex.Message.Split('\n')[0]}");
        }
    }
}
