// TEMPORARY measurement, not committed.
using System.Diagnostics;
using System.Net;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class YearLayoutOpenAndEditSqlTests
{
    [Theory]
    [InlineData(1, 100, 20)]
    [InlineData(10, 100, 2)]
    public async Task Cost_of_a_large_import(int sheets, int rows, int changedColumns)
    {
        var s = await ArrangeImportAsync(Shape.Year).ConfigureAwait(true);
        try
        {
            var tables = await MultiTableDocument.AddTablesAsync(s.Builder, s.Doc, [.. Enumerable.Repeat(1, sheets)], 62, rows).ConfigureAwait(true);
            foreach (var t in tables)
            {
                await s.Builder.AddPeriodInstanceAsync(
                    s.Doc with { TableDefId = t.TableDefId, TableInstanceId = t.TableInstanceId }, new PeriodKey(Nov)).ConfigureAwait(true);
            }

            await using (var db = s.Builder.CreateContext())
            {
                foreach (var t in tables)
                {
                    db.DocumentSheets.Add(new DocumentSheet(s.Doc.DocumentId, t.SheetDefId));
                }

                await db.SaveChangesAsync().ConfigureAwait(true);
                await FillAsync(db, tables.Select(t => t.TableDefId)).ConfigureAwait(true);
            }

            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            for (var round = 1; round <= 3; round++)
            {
                var clock = Stopwatch.StartNew();
                using var book = await ExportAsync(app, s, Nov).ConfigureAwait(true);
                var export = clock.ElapsedMilliseconds;
                var map = System.Text.Json.JsonSerializer.Deserialize<Ecr.Adapters.Excel.ExcelWorkbookMap>(
                    MapJson(book), System.Text.Json.JsonSerializerOptions.Web)!;
                foreach (var t in tables)
                {
                    var block = map.Tables.Single(b => b.TableDefId == t.TableDefId);
                    foreach (var row in block.Rows)
                    {
                        foreach (var column in block.Columns.Take(changedColumns))
                        {
                            book.Worksheet(block.SheetName).Cell(row.Number, column.Number).Value = 1000 * round + row.Number;
                        }
                    }
                }

                System.Text.Json.JsonElement shown = default;
                clock.Restart();
                var preview = await RecordAsync(async () => shown = await PreviewAsync(client, app, s, book).ConfigureAwait(false)).ConfigureAwait(true);
                var previewMs = clock.ElapsedMilliseconds;
                var changes = shown.GetProperty("changes").GetArrayLength();
                var (reads0, touch0) = await ReadsAsync(s).ConfigureAwait(true);
                clock.Restart();
                var apply = await RecordAsync(async () =>
                {
                    var applied = await ApplyAsync(client, s, shown).ConfigureAwait(false);
                    Assert.True(applied.Status == HttpStatusCode.OK, applied.Body);
                }).ConfigureAwait(true);
                var applyMs = clock.ElapsedMilliseconds;
                var (reads1, touch1) = await ReadsAsync(s).ConfigureAwait(true);
                output.WriteLine($"COST sheets {sheets} round {round}: changes {changes}; export {export} ms; preview {preview.Count} commands {previewMs} ms; "
                                 + $"apply {apply.Count} commands {applyMs} ms, reads {reads1 - reads0}, of the lock command {touch1 - touch0}");
            }
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    [Theory]
    [InlineData(Jan)]
    [InlineData(Nov)]
    public async Task Size_of_a_large_workbook(int view)
    {
        var s = await ArrangeImportAsync(Shape.Year).ConfigureAwait(true);
        try
        {
            var table = Assert.Single(await MultiTableDocument.AddTablesAsync(s.Builder, s.Doc, [1], 62, 6500).ConfigureAwait(true));
            await s.Builder.AddPeriodInstanceAsync(
                s.Doc with { TableDefId = table.TableDefId, TableInstanceId = table.TableInstanceId }, new PeriodKey(Nov)).ConfigureAwait(true);
            await using (var db = s.Builder.CreateContext())
            {
                db.DocumentSheets.Add(new DocumentSheet(s.Doc.DocumentId, table.SheetDefId));
                await db.SaveChangesAsync().ConfigureAwait(true);
                await FillAsync(db, [table.TableDefId]).ConfigureAwait(true);
            }

            using var app = Boot(Shape.Year);
            var clock = Stopwatch.StartNew();
            using var book = await ExportAsync(app, s, view).ConfigureAwait(true);
            var ms = clock.ElapsedMilliseconds;
            var (with, withMap) = (Saved(book), MapJson(book).Length);
            WithoutStoredValues(book);
            var (without, withoutMap) = (Saved(book), MapJson(book).Length);
            output.WriteLine($"SIZE view {view}: export {ms} ms; file {with} bytes, map {withMap} chars; without the new field file {without}, map {withoutMap}");
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }

        static long Saved(ClosedXML.Excel.XLWorkbook book)
        {
            var stream = new MemoryStream(); // the workbook reads it when it is saved again
            book.SaveAs(stream);
            return stream.Length;
        }
    }

    /// <summary>Every cell of the January rows gets a different value.</summary>
    private static async Task FillAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, IEnumerable<int> tableDefIds)
    {
        db.Database.SetCommandTimeout(300);
        foreach (var id in tableDefIds)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, CAST(r.Ordinal AS decimal(34,16)) + CAST(c.Ordinal AS decimal(34,16)) / 1000, 0
                  FROM doc.TableInstance AS i
                  JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
                  JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId
                 WHERE i.PeriodKey = {Jan} AND i.TableDefId = {id}
                """).ConfigureAwait(false);
        }
    }

    private static async Task<(long All, long Lock)> ReadsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var row = await db.Database.SqlQuery<Reads>($"""
            SELECT ISNULL(SUM(q.total_logical_reads), 0) AS [All],
                   ISNULL(SUM(CASE WHEN t.text LIKE '%INTO @touched%' THEN q.total_logical_reads ELSE 0 END), 0) AS [Lock]
              FROM sys.dm_exec_query_stats AS q
             CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) AS t
             CROSS APPLY (SELECT CONVERT(int, a.value) AS dbid FROM sys.dm_exec_plan_attributes(q.plan_handle) AS a WHERE a.attribute = 'dbid') AS d
             WHERE d.dbid = DB_ID() AND t.text NOT LIKE '%dm_exec_query_stats%'
            """).SingleAsync().ConfigureAwait(false);
        return (row.All, row.Lock);
    }

    private sealed record Reads(long All, long Lock);
}
