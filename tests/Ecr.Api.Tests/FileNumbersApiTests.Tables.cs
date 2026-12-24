// tests/Ecr.Api.Tests/FileNumbersApiTests.Tables.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>A sheet copy, a table without a methodology, and the price of a file with one and with several tables.</content>
public sealed partial class FileNumbersApiTests
{
    private const int MoreTables = 3;
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>A sheet copy has numbers of its own: its sheet of the workbook holds what the grid of the copy shows.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sheet_copy_has_its_own_numbers_in_the_workbook(bool year)
    {
        var s = await ArrangeAsync(year).ConfigureAwait(true);
        var copy = await AddCopyAsync(s).ConfigureAwait(true);
        var user = await UserAsync(s.Doc).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);

        var original = await GridAsync(app, client, s).ConfigureAwait(true);
        var ofCopy = await GridAsync(app, client, s, copy).ConfigureAwait(true);
        AssertShown(s, year, original);
        Assert.Equal("555", ofCopy[(s.RowKeys[0], s.Codes["CC11"])]);
        Assert.Equal("44", ofCopy[(s.RowKeys[CalculationRow], s.Codes["M3"])]);

        var file = await ExportAsync(app, client, s, "xlsx").ConfigureAwait(true);
        AssertSame("original", original, ReadExcel(file, s.Doc.TableInstanceId));
        AssertSame("copy", ofCopy, ReadExcel(file, copy));
        AssertNothingToImport(await PreviewAsync(app, client, s, file).ConfigureAwait(true));
    }

    /// <summary>
    /// A calculation row of a table no methodology is bound to: the files hold what the grid shows, and the row still takes no number from
    /// a file.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_calculation_row_without_a_methodology_is_the_same_in_the_files_and_takes_no_number(bool year)
    {
        var s = await ArrangeAsync(year).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM cfg.CalculationBinding WHERE TableDefId = {s.Doc.TableDefId}").ConfigureAwait(true);
        }

        var user = await UserAsync(s.Doc).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);
        var grid = await GridAsync(app, client, s).ConfigureAwait(true);
        Assert.DoesNotContain((s.RowKeys[0], s.Codes["CC11"]), grid.Keys);
        await AssertFilesAsync(app, client, s, grid).ConfigureAwait(true);

        var before = await StoredAsync(s).ConfigureAwait(true);
        var file = await ExportAsync(app, client, s, "xlsx").ConfigureAwait(true);
        AssertNothingToImport(await PreviewAsync(app, client, s, file).ConfigureAwait(true));

        var cell = (Row: s.RowKeys[CalculationRow], Column: s.Codes["M3"]);
        var typed = await PreviewAsync(app, client, s, Edit(file, (cell, 6.5m))).ConfigureAwait(true);
        Assert.Empty(typed.GetProperty("changes").EnumerateArray());
        var warning = Assert.Single(typed.GetProperty("rejected").EnumerateArray());
        Assert.Equal(cell, (warning.GetProperty("rowKey").GetString()!, warning.GetProperty("columnCode").GetString()!));
        Assert.Equal("ECR-CELL-4221", warning.GetProperty("reasonCode").GetString());
        Assert.Equal(before, await StoredAsync(s).ConfigureAwait(true));
    }

    /// <summary>The database commands of a file and of its comparison do not grow with the tables of the document.</summary>
    /// <remarks>All commands of the process that belong to the measured call are counted, on a real database, with warm caches.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Files_and_the_import_cost_no_more_commands_for_several_tables_than_for_one(bool year)
    {
        var one = await CostAsync(year, moreTables: 0).ConfigureAwait(true);
        var several = await CostAsync(year, MoreTables).ConfigureAwait(true);

        Assert.All(one, step => Assert.True(
            several[step.Key].Total <= step.Value.Total,
            $"{step.Key}: {step.Value.Total} commands for one table, {several[step.Key].Total} for {1 + MoreTables}\n"
            + $"{step.Value.Format()}\n---\n{several[step.Key].Format()}"));
    }

    private async Task<Dictionary<string, CommandTallySnapshot>> CostAsync(bool year, int moreTables)
    {
        var s = await ArrangeAsync(year).ConfigureAwait(false);
        for (var i = 0; i < moreTables; i++)
        {
            await AddTableAsync(s).ConfigureAwait(false);
        }

        var user = await UserAsync(s.Doc).ConfigureAwait(false);
        using var app = new EcrApiFactory(sql, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(5));
        app.Server.PreserveExecutionContext = true;
        using var client = await SignInAsync(app, user).ConfigureAwait(false);
        byte[] json = [], book = [];

        var cost = new Dictionary<string, CommandTallySnapshot>
        {
            ["json"] = await CommandsAsync(async () =>
            {
                using var scope = app.Services.CreateScope();
                json = await scope.ServiceProvider.GetRequiredService<DocumentDataExporter>()
                    .ExportAsync(s.Doc.DocumentId, Mar, DocumentExportFormat.Json, includeFormulas: false, CancellationToken.None)
                    .ConfigureAwait(false);
            }).ConfigureAwait(false),
            ["xlsx"] = await CommandsAsync(async () =>
            {
                using var scope = app.Services.CreateScope();
                await using var stream = await scope.ServiceProvider.GetRequiredService<IExcelExporter>().ExportAsync(
                    s.Doc.DocumentId,
                    new ExcelExportOptions(IncludeFormulas: false, IncludeStyles: false, Language: "en", PeriodKey: Mar),
                    CancellationToken.None).ConfigureAwait(false);
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy).ConfigureAwait(false);
                book = copy.ToArray();
            }).ConfigureAwait(false),
        };
        cost["import"] = await CommandsAsync(async () =>
            AssertNothingToImport(await PreviewAsync(app, client, s, book).ConfigureAwait(false))).ConfigureAwait(false);

        // The price is of files that hold the numbers of every table. A calculation row has none here, as in the grid: its month cells
        // take only results with the code of the column (MonthRowResultOverlay), and CC11 is a month column.
        var column = year ? "111" : "999";
        Assert.Equal((Rows - 1) * (1 + moreTables), ReadJson(json).Values.Count(v => v == column));
        Assert.Equal((Rows - 1) * (1 + moreTables), ReadExcel(book, instanceId: null).Values.Count(v => v == column));
        return cost;
    }

    /// <summary>The cheapest of three calls after a first one: a cache that ran out in between is not the price of the tables.</summary>
    private static async Task<CommandTallySnapshot> CommandsAsync(Func<Task> action)
    {
        await action().ConfigureAwait(false);
        CommandTallySnapshot? best = null;
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
        for (var i = 0; i < 3; i++)
        {
            counter.Tally.Reset();
            var flag = new StrongBox<bool>(true);
            Measuring.Value = flag;
            try
            {
                await action().ConfigureAwait(false);
            }
            finally
            {
                flag.Value = false;
                Measuring.Value = null;
            }

            counter.AssertObserved();
            var now = counter.Tally.Snapshot();
            best = best is null || now.Total < best.Total ? now : best;
        }

        Assert.True(best!.Total > 0, "no command was counted");
        return best;
    }

    private static void AssertNothingToImport(JsonElement preview)
    {
        foreach (var list in new[] { "changes", "rejected", "conflicts", "overwritable" })
        {
            Assert.True(preview.GetProperty(list).GetArrayLength() == 0, $"{list}: {preview.GetProperty(list).GetRawText()}");
        }
    }

    /// <summary>A copy of the sheet in March with the same entered cells and with numbers of its own: CC11 555, M3 of the calculation row 44.</summary>
    /// <returns>Table instance of the copy.</returns>
    private async Task<long> AddCopyAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        (await db.SheetDefs.SingleAsync(x => x.Id == s.Doc.SheetDefId).ConfigureAwait(false)).SetCopyable(true);
        var original = await db.DocumentSheets.SingleAsync(x => x.DocumentId == s.Doc.DocumentId).ConfigureAwait(false);
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", Rows, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(new PeriodKey(Mar), instance, s.Doc.DocumentId, s.Doc.TableDefId, Now, copy.Id));
        for (var i = 0; i < Rows; i++)
        {
            db.TableRows.Add(new TableRow(new PeriodKey(Mar), firstRow + i, instance, RowKey.Create(s.RowKeys[i]), i + 1, Now));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, IsCalculated, IsEmpty)
            SELECT v.PeriodKey, mine.Id, v.ColumnDefId, v.TableDefId, v.ValueNumeric, v.ValueString, v.IsCalculated, v.IsEmpty
              FROM doc.CellValue AS v
              JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
              JOIN doc.TableRow AS mine ON mine.PeriodKey = r.PeriodKey AND mine.TableInstanceId = {instance} AND mine.RowKey = r.RowKey
             WHERE r.PeriodKey = {Mar} AND r.TableInstanceId = {s.Doc.TableInstanceId}
            """).ConfigureAwait(false);
        await AddResultsAsync(s, Mar, instance, "OUT_CC11", 555m, s.RowKeys).ConfigureAwait(false);
        await AddResultsAsync(s, Mar, instance, s.Codes["M3"], 44m, [s.RowKeys[CalculationRow]]).ConfigureAwait(false);
        return instance;
    }

    /// <summary>One more table of the same shape: a calculated column of November, a calculation row, results in March and November.</summary>
    private async Task AddTableAsync(Scenario s)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var table = await builder.AddTableAsync(
            s.Doc, TableLayoutKind.MonthsInColumns, monthColumns: 12, columnCount: 3, rowCount: Rows).ConfigureAwait(false);
        await builder.AddPeriodInstanceAsync(table, new PeriodKey(Jan)).ConfigureAwait(false);
        var november = await builder.AddPeriodInstanceAsync(table, new PeriodKey(Nov)).ConfigureAwait(false);
        string m3, m11;
        await using (var db = builder.CreateContext())
        {
            var binding = await db.CalculationBindings.AsNoTracking()
                .FirstAsync(b => b.TableDefId == s.Doc.TableDefId && b.OutputCode == "OUT_CC11").ConfigureAwait(false);
            var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "CC11" });
            var column = new ColumnDef(table.TableDefId, EcrCode.Create($"CC11_{table.TableDefId}"), name, 211, CellDataType.Calculated);
            column.SetMonth(true, 11);
            db.ColumnDefs.Add(column);
            for (var i = 0; i < Rows; i++)
            {
                db.RowDefs.Add(new RowDef(table.TableDefId, RowKey.Create(november.RowKeys[i]), i + 1, name, RowKind.Item));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            db.CalculationBindings.Add(
                new CalculationBinding(table.TableDefId, column.Id, binding.MethodologyId, "OUT_CC11", "{}"));
            await db.SaveChangesAsync().ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE cfg.RowDef SET CalculationRole = {(byte)RowCalculationRole.Calculated}, IsReadOnly = 1
                 WHERE TableDefId = {table.TableDefId} AND RowKey = {november.RowKeys[CalculationRow]}
                """).ConfigureAwait(false);
            var months = table.MonthColumnDefIds;
            m3 = (await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == months[2]).ConfigureAwait(false)).Code;
            m11 = (await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == months[10]).ConfigureAwait(false)).Code;
        }

        await AddResultsAsync(s, Mar, table.TableInstanceId, "OUT_CC11", 999m, november.RowKeys).ConfigureAwait(false);
        await AddResultsAsync(s, Mar, table.TableInstanceId, m3, 33m, [november.RowKeys[CalculationRow]]).ConfigureAwait(false);
        await AddResultsAsync(s, Nov, november.TableInstanceId, "OUT_CC11", 111m, november.RowKeys).ConfigureAwait(false);
        await AddResultsAsync(s, Nov, november.TableInstanceId, m11, 77m, [november.RowKeys[CalculationRow]]).ConfigureAwait(false);
    }

    /// <summary>Results of another table instance in the run the document already has for the month.</summary>
    private async Task AddResultsAsync(Scenario s, int period, long instance, string code, decimal value, IReadOnlyList<string> rowKeys)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var like = await db.CalculationResults.AsNoTracking()
            .Where(r => r.DocumentId == s.Doc.DocumentId && r.PeriodKey == period)
            .Select(r => new { r.CalculationRunId, r.MethodologyVersionId, r.UnitId })
            .FirstAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, {like.CalculationRunId}, {like.MethodologyVersionId}, {period}, {s.Doc.DocumentId},
                   CAST(j.value AS nvarchar(100)), {code}, {value}, {like.UnitId}, {instance}
              FROM OPENJSON({JsonSerializer.Serialize(rowKeys)}) AS j
            """).ConfigureAwait(false);
    }
}
