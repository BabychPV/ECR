// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewWideTableTests.cs
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Errors;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>One database for the class: wide templates do not slow down the tests that build the views of every template.</summary>
public sealed class WideTableDatabase : IAsyncLifetime
{
    public SqlServerFixture Sql { get; } = SqlServerFixture.WithOwnDatabase("_widerow");

    public Task InitializeAsync() => Sql.InitializeAsync();

    public Task DisposeAsync() => Sql.DisposeAsync();
}

/// <summary>
/// rpt-wide-view-row-size: SQL Server groups and sorts rows of at most 8,060 bytes (error 8618). A report that takes every column of a wide
/// table gets its numbers all the same: from the view, the data set, the rows by month and the preview. Without the blocks each is 8618.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed partial class ReportViewWideTableTests(WideTableDatabase database) : IClassFixture<WideTableDatabase>
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqlServerFixture _sql = database.Sql;

    private sealed record Version(int VersionId, int TableId, Dictionary<string, int> Cols);

    private sealed record WideColumn(string Code, CellDataType Type, byte? Month = null);

    private static string YearCode(int group, int month) => string.Create(CultureInfo.InvariantCulture, $"G{group:00}_M{month:00}");

    private static CellDataType GroupType(int group)
        => (group % 3) switch { 1 => CellDataType.Decimal, 2 => CellDataType.Formula, _ => CellDataType.Calculated };

    /// <summary>Zero, negative, the longest fraction and an empty cell are all among them.</summary>
    private static decimal? YearNumber(string code)
    {
        var group = int.Parse(code[1..3], CultureInfo.InvariantCulture);
        var month = int.Parse(code[5..], CultureInfo.InvariantCulture);
        return group % 7 == 4 ? null : Number(group * 100 + month, group % 5);
    }

    private static decimal Number(int own, int kind)
        => kind switch { 0 => 0m, 1 => -own - 0.1234567890123456m, 2 => 123456789012.1234567890123456m, _ => own };

    private static List<WideColumn> Codes(string prefix, int count, CellDataType type)
        => [.. Enumerable.Range(1, count).Select(i => new WideColumn(string.Create(CultureInfo.InvariantCulture, $"{prefix}{i:000}"), type))];

    private static object? MixedValue(WideColumn column)
    {
        var i = int.Parse(column.Code[1..], CultureInfo.InvariantCulture);
        return i % 7 == 4 ? null : column.Type switch
        {
            CellDataType.String => $"text {i}",
            CellDataType.Date => new DateTime(2099, 1, 1).AddDays(i),
            CellDataType.Bool => i % 2 == 0,
            _ => Number(i, i % 5),
        };
    }

    private static void Same(Dictionary<string, object?> expected, Dictionary<string, object?> row)
    {
        var wrong = expected.Where(e => !Equals(e.Value, row[e.Key])).Select(e => $"{e.Key}: {e.Value ?? "-"} <> {row[e.Key] ?? "-"}").ToList();
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {expected.Count}: {string.Join("; ", wrong.Take(10))}");
    }

    private async Task<Version> AddColumnsVersionAsync(int templateId, TableLayoutKind kind, List<WideColumn> wanted)
    {
        await using var db = _sql.CreateContext();
        var version = new TemplateVersion(templateId, "1", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, kind, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var columns = wanted.Select((c, i) =>
        {
            var column = new ColumnDef(table.Id, EcrCode.Create(c.Code), Name(c.Code), i + 1, c.Type);
            if (c.Month is { } month)
            {
                column.SetMonth(true, month);
            }

            return column;
        }).ToList();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        version.Publish(1, Now);
        await db.SaveChangesAsync();
        return new Version(version.Id, table.Id, columns.ToDictionary(c => c.Code, c => c.Id, StringComparer.Ordinal));
    }

    /// <summary>A methodology with an output <c>O_code</c> for every calculated column.</summary>
    private async Task<int> BindAsync(Version v, List<WideColumn> columns)
    {
        await using var db = _sql.CreateContext();
        var methodology = new Methodology(EcrCode.Create("WID" + Guid.NewGuid().ToString("N")[..8]), Name("wide"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.CalculationBindings.AddRange(columns.Where(c => c.Type == CellDataType.Calculated)
            .Select(c => new CalculationBinding(v.TableId, v.Cols[c.Code], methodology.Id, "O_" + c.Code, "{}")));
        await db.SaveChangesAsync();
        return version.Id;
    }

    /// <summary>The instance of the period and its cells in R1; a calculated number goes into a current run, a calculated text into the cell.</summary>
    private async Task SeedPeriodAsync(
        long documentId, Version v, int? methodologyVersion, int period, List<WideColumn> columns, Dictionary<string, object?> values)
    {
        var (instance, row, _) = await InstanceAsync(documentId, period, v.TableId);
        var cells = JsonSerializer.Serialize(columns.Where(c => values[c.Code] is not null).Select(c => new
        {
            id = v.Cols[c.Code],
            code = c.Code,
            calc = c.Type is CellDataType.Calculated or CellDataType.Formula ? 1 : 0,
            result = c.Type == CellDataType.Calculated && values[c.Code] is decimal ? 1 : 0,
            n = values[c.Code] is decimal n ? n.ToString(CultureInfo.InvariantCulture) : null,
            s = values[c.Code] as string,
            d = values[c.Code] is DateTime d ? d.ToString("s", CultureInfo.InvariantCulture) : null,
            b = values[c.Code] is bool b ? (b ? "1" : "0") : null,
        }));
        const string Shape = "WITH (id int, code nvarchar(64), calc bit, result bit, n decimal(34, 16), s nvarchar(100), d datetime2(3), b bit)";
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, ValueDate, ValueBool, IsCalculated)
            SELECT {period}, {row}, j.id, {v.TableId}, j.n, j.s, j.d, j.b, j.calc FROM OPENJSON(N'{cells}') {Shape} AS j WHERE j.result = 0;
            """);
        if (methodologyVersion is null)
        {
            return;
        }

        await using var db = _sql.CreateContext();
        var run = new CalculationRun(await ProjectOfAsync(documentId), period, triggeredByUserId: 1, Now, documentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        run.Complete("Completed", Now, profileJson: null, errorMessage: null);
        run.MakeCurrent();
        await db.SaveChangesAsync();
        var unitId = await db.Units.Select(u => u.Id).FirstAsync();
        await ExecuteAsync($"""
            INSERT INTO calc.CalculationResult
                (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
            SELECT {period}, NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {methodologyVersion}, {documentId}, {instance}, N'R1', N'O_' + j.code, j.n, {unitId}, 0
              FROM OPENJSON(N'{cells}') {Shape} AS j WHERE j.result = 1;
            """);
    }

    private async Task<(int Revision, string View)> PublishColumnsAsync(string template, ReportDatasetSourceShape shape, List<WideColumn> columns)
    {
        var code = "Wide" + Guid.NewGuid().ToString("N")[..10];
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null,
            [.. columns.Select(c => new DatasetColumnSpec(c.Code, c.Type == CellDataType.Date ? ReportDatasetColumnKind.Date : ReportDatasetColumnKind.Number))],
            [
                new DatasetSourceSpec(
                    null, template, "S", "T", shape, null, null, null, null, null,
                    columns.ToDictionary(c => c.Code, c => new DatasetMapSpec(ReportDatasetMapKind.Column, Column: c.Code)), null),
            ]);
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(spec, Now, default))!.Value;
        var draft = await store.GetDraftAsync(id, default);
        Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, 1, "test", Now, default));
        var result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
        return (draft.RevisionId, result.ViewName);
    }

    private async Task<List<Dictionary<string, object?>>> PreviewRowsAsync(int revision, long document)
    {
        await using var db = _sql.CreateContext();
        var preview = await new ReportDatasetViewGenerator(db).PreviewAsync(revision, await ProjectOfAsync(document), null, null, null, 100, default);
        return [.. preview.Rows.Select(r => preview.Columns.Select((name, i) => (name, r[i])).ToDictionary(x => x.name, x => x.Item2, StringComparer.Ordinal))];
    }

    private async Task<int> ProjectOfAsync(long document)
    {
        await using var db = _sql.CreateContext();
        return await db.Documents.Where(d => d.Id == document).Select(d => d.ProjectId).FirstAsync();
    }

    private async Task<bool> ExistsAsync(string view)
        => (await QueryAsync($"SELECT 1 WHERE OBJECT_ID(N'rpt.[{view}]', N'V') IS NOT NULL")).Count == 1;

    private async Task<DateTime> ModifiedAsync(string view)
        => (DateTime)(await QueryAsync($"SELECT modify_date FROM sys.objects WHERE object_id = OBJECT_ID(N'rpt.[{view}]')"))[0][0]!;

    private async Task<int> SlotsAsync(string view)
        => (int)(await QueryAsync($"SELECT COUNT(*) FROM rpt.ViewSlot WHERE ViewName = N'{view}'"))[0][0]!;

    private async Task<List<Dictionary<string, object?>>> NamedAsync(string query)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = query;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(Enumerable.Range(0, reader.FieldCount)
                .ToDictionary(reader.GetName, i => reader.IsDBNull(i) ? null : reader.GetValue(i), StringComparer.Ordinal));
        }

        return rows;
    }

    /// <summary>Statements executed (each returns its plan) and rows of the widest answer among them.</summary>
    private async Task<(int Statements, int Rows)> StatementsAsync(string text)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = "SET STATISTICS XML ON; " + text + "; SET STATISTICS XML OFF;";
        var statements = 0;
        var answer = 0;
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            var plan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.OrdinalIgnoreCase);
            statements += plan ? 1 : 0;
            var rows = 0;
            while (await reader.ReadAsync())
            {
                rows++;
            }

            answer = plan ? answer : Math.Max(answer, rows);
        }
        while (await reader.NextResultAsync());

        return (statements, answer);
    }

    private static string Sanitize(string name) => Regex.Replace(name, "[^A-Za-z0-9_]", "_");

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private async Task<(int TemplateId, string Code)> NewTemplateAsync()
    {
        await using var db = _sql.CreateContext();
        var code = "LFY" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var t = new Template(EcrCode.Create(code), Name(code), 1, Now);
        db.Templates.Add(t);
        await db.SaveChangesAsync();
        return (t.Id, code);
    }

    private async Task<long> NewDocumentAsync(int versionId, PeriodKind kind)
    {
        await using var db = _sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        var project = new Project(
            EcrCode.Create("PRJ" + tag), Name(tag), new DateOnly(2099, 1, 1), new DateOnly(2099, 12, 31),
            versionId, kind, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        var count = kind == PeriodKind.Monthly ? 12 : 4;
        for (var s = 1; s <= count; s++)
        {
            var key = new PeriodKey(209900 + s);
            var firstMonth = kind == PeriodKind.Monthly ? s : 1 + ((s - 1) * 3);
            var lastMonth = kind == PeriodKind.Monthly ? s : firstMonth + 2;
            db.Periods.Add(new Period(project.Id, key, (byte)s, new DateOnly(2099, firstMonth, 1),
                new DateOnly(2099, lastMonth, DateTime.DaysInMonth(2099, lastMonth))));
        }

        var document = new Document(project.Id, "DOC" + tag, 1, Now);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    private async Task<(long Instance, long R1, long R2)> InstanceAsync(long documentId, int periodKey, int tableId, long? sheetCopyId = null)
    {
        var loader = new BulkCellLoader(_sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 2, CancellationToken.None);
        var key = new PeriodKey(periodKey);
        await using var db = _sql.CreateContext();
        db.TableInstances.Add(new TableInstance(key, instanceId, documentId, tableId, Now, sheetCopyId));
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create("R1"), 1, Now));
        db.TableRows.Add(new TableRow(key, rowId + 1, instanceId, RowKey.Create("R2"), 2, Now));
        await db.SaveChangesAsync();
        return (instanceId, rowId, rowId + 1);
    }

    private Task SetLayoutAsync(int versionId, int layout)
        => ExecuteAsync($"UPDATE cfg.TemplateVersion SET Layout = {layout} WHERE Id = {versionId}");

    private async Task<string> DefinitionAsync(string view)
        => (string?)(await QueryAsync($"SELECT OBJECT_DEFINITION(OBJECT_ID(N'rpt.[{view}]', N'V'))"))[0][0] ?? string.Empty;

    private async Task<List<object?[]>> QueryAsync(string text)
    {
        var list = new List<object?[]>();
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = text;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var values = new object?[reader.FieldCount];
            reader.GetValues(values!);
            list.Add([.. values.Select(v => v is DBNull ? null : v)]);
        }

        return list;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private async Task GenerateAsync(int versionId, bool routing)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        foreach (var proc in new[] { "rpt.usp_GenerateTemplateViews", "rpt.usp_GenerateStableViews" })
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = $"EXEC {proc} @TemplateVersionId = @v, @MonthRouting = @m";
            command.Parameters.AddWithValue("@v", versionId);
            command.Parameters.AddWithValue("@m", routing);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                // результат процедури не потрібен
            }
        }
    }
}
