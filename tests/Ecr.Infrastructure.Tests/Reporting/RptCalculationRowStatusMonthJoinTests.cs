using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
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
/// ✎ R3 F2 (review MED-2): the documented join of a generated <c>_m</c> view to <c>rpt.v_CalculationRowStatus</c> on a YEAR
/// document — every month gets the status of ITS run, no row is multiplied. <c>_RowId</c> is not a key there.
/// </summary>
/// <remarks>Mutation (build OK): join by <c>s.PeriodKey = v._PeriodKey</c> instead of Year/Month in the view (drop <c>[Month]</c>) — red.</remarks>
[Collection("SqlServer")]
public sealed class RptCalculationRowStatusMonthJoinTests(SqlServerFixture sql)
{
    [Fact]
    [Trait("Requirement", "R3-F2-AC9")]
    public async Task Month_view_of_a_year_document_joins_the_status_of_its_own_month()
    {
        long monthInstance;
        string rowKeyText;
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
            monthInstance = instanceId;
            rowKeyText = rowKey;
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


        await using (var db = sql.CreateContext())
        {
            // The anchor copy is the only one the year view shows; the month's run stored its own instance (2 runs, 2 months).
            var methodology = new Methodology(
                EcrCode.Create($"RSM_{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Text("row status"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            foreach (var (period, instance, reason) in new[]
                     {
                         (202601, doc.TableInstanceId, RowCalculationReason.Counted),
                         (202602, monthInstance, RowCalculationReason.ExcludedInactive),
                     })
            {
                var run = new CalculationRun(doc.ProjectId, period, null, now, doc.DocumentId);
                run.Complete("Succeeded", now, "{}", null);
                run.MakeCurrent();
                db.CalculationRuns.Add(run);
                await db.SaveChangesAsync();
                await new CalculationRowStatusStore(db).WriteAsync(
                    run.Id, [new RowStatusInput(doc.DocumentId, instance, rowKeyText, methodology.Id, reason)], [instance], [], CancellationToken.None);
            }
        }

        var table2 = stable[(stable.LastIndexOf('_') + 1)..];
        Assert.NotEmpty(table2);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"""
            SELECT v._Month, s.CalculationStatus
            FROM   rpt.[{stable}_m] AS v
            LEFT JOIN rpt.v_CalculationRowStatus AS s
                   ON s.DocumentId = v._DocumentId AND s.TableCode = (SELECT Code FROM cfg.TableDef WHERE Id = {doc.TableDefId})
                  AND s.RowKey = v._RowKey AND s.SheetCopyOrdinal = v._SheetCopyOrdinal
                  AND s.[Year] = v._PeriodKey / 100
                  AND s.[Month] = CASE WHEN v._Month BETWEEN 1 AND 12 THEN v._Month ELSE v._PeriodKey % 100 END
            ORDER BY v._Month
            """, connection);
        var rows = new List<(int Month, string? Status)>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                rows.Add((Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture), reader.IsDBNull(1) ? null : reader.GetString(1)));
            }
        }

        Assert.Equal(13, rows.Count);   // 12 months + row 0, not multiplied
        Assert.Equal("Calculated", rows.Single(r => r.Month == 1).Status);
        Assert.Equal("Not calculated — inactive", rows.Single(r => r.Month == 2).Status);
        Assert.Equal("Calculated", rows.Single(r => r.Month == 0).Status);   // non-month cells: the anchor month
        Assert.All(rows.Where(r => r.Month > 2), r => Assert.Null(r.Status));   // months that were not calculated
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
