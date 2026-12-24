using System.Collections.Concurrent;
using Ecr.Application.Documents.TableQuery;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging PR 4: a year-layout table («months in columns», Q-17 routing) keeps the cells of a column in the
/// instance of the column's OWNER period. A server query must see exactly what the page shows - for own, anchor-owned,
/// other-month and computed columns - and must read only the asked columns, not the whole slice (measured on
/// 10 000 x 60: 5-6 s per Apply against 0.7 s). Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryYearLayoutTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private const int Rows = 12;
    private const int Jan = 202601, Mar = 202603, Nov = 202611;
    private static readonly DateTime Now = new(2026, 3, 15, 10, 0, 0, DateTimeKind.Utc);
    private readonly SqlServerFixture sql = database.Sql;

    [Fact]
    public async Task Every_column_answers_as_the_page_shows_it_and_without_a_full_slice_read()
    {
        var doc = await ArrangeAsync(sql).ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        var reads = new ConcurrentQueue<string>();
        using var app = new EcrApiFactory(sql) { ExtraServices = services => CallRecorder.Record<Ecr.Application.Ports.ICellStore>(services, reads) };
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var (columns, rows) = await TableQueryApiTests.ClientViewAsync(client, table).ConfigureAwait(true);

        // Control: the page shows values of other periods' instances - otherwise the equality below would prove little.
        var shown = rows.SelectMany(r => r.Cells.Values).OfType<string>().ToList();
        Assert.Contains(shown, v => v.StartsWith('1') && v.Length == 4);  // anchor 1xxx
        Assert.Contains(shown, v => v.StartsWith("11", StringComparison.Ordinal) && v.Length == 5); // November 11xxx

        reads.Clear();
        var number = columns.First(c => c.DataType is "Int" or "Decimal").Code;
        foreach (var column in columns)
        {
            foreach (var query in new[]
                     {
                         new TableViewQuery([new QueryFilter(column.Code, "notEmpty")], [new QuerySort(column.Code, "desc")]),
                         new TableViewQuery([new QueryFilter(column.Code, "empty")], [new QuerySort(number, "asc")]),
                     })
            {
                var expected = TableQueryEngine.Apply(columns, rows, query, "en");
                var actual = await TableQueryApiTests.QueryAsync(client, table, query).ConfigureAwait(true);
                Assert.True(expected.Order.SequenceEqual(actual.RowKeys), $"{column.Code} ({column.DataType}): order differs");
                Assert.Equal(expected.Matched, actual.Matched);
            }

            using var distinct = await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{column.Code}/distinct").ConfigureAwait(true);
            Assert.Equal(
                TableQueryEngine.Distinct(rows, column).Select(d => (d.Value, d.Count)),
                distinct.RootElement.GetProperty("values").EnumerateArray()
                    .Select(v => (v.GetProperty("value").GetString()!, v.GetProperty("count").GetInt32())));
        }

        Assert.Empty(reads);
    }

    /// <summary>
    /// March document of a year-layout version: 3 plain columns (owner: January, the anchor), 12 month columns, a Formula and
    /// a Calculated column of November. Every column is filled in January, March and November with values that name the
    /// period (1xxx, 3xxx, 11xxx); some March cells of input columns are calculated, with and without a value.
    /// </summary>
    internal static async Task<TestDocument> ArrangeAsync(SqlServerFixture sql)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Mar, columnCount: 3, rowCount: Rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);
        await using (var db = builder.CreateContext())
        {
            foreach (var (code, type) in new[] { ("F11", CellDataType.Formula), ("C11", CellDataType.Calculated) })
            {
                var column = new ColumnDef(
                    doc.TableDefId, EcrCode.Create($"{code}_{doc.TableDefId}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = code }), type == CellDataType.Formula ? 200 : 201, type);
                column.SetMonth(true, 11);
                db.ColumnDefs.Add(column);
            }

            var template = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId).ConfigureAwait(false);
            db.Entry(template).Property(v => v.Layout).CurrentValue = TemplateLayout.YearWithMonthColumns;
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            for (var m = 1; m <= 12; m++)
            {
                var key = (2026 * 100) + m;
                var period = key == Mar
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Mar).ConfigureAwait(false)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m,
                        new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Jan)).ConfigureAwait(false);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Nov)).ConfigureAwait(false);
        await using (var db = builder.CreateContext())
        {
            // Every fifth cell is left out, every seventh March cell is calculated, every second of those carries no value.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, IsCalculated, IsEmpty)
                SELECT x.PeriodKey, x.RowId, x.ColumnId, x.TableDefId,
                       CASE WHEN x.NoValue = 1 OR x.DataType = 0 THEN NULL ELSE x.Num END,
                       CASE WHEN x.NoValue = 1 OR x.DataType <> 0 THEN NULL ELSE CONCAT(N'item ', x.Num) END,
                       x.Calculated, x.NoValue
                  FROM (SELECT r.PeriodKey, r.Id AS RowId, c.Id AS ColumnId, c.TableDefId, c.DataType,
                               (r.PeriodKey % 100) * 1000 + (r.Ordinal * 7 + c.Ordinal * 3) % 90 AS Num,
                               CASE WHEN c.DataType IN ({(int)CellDataType.Formula}, {(int)CellDataType.Calculated})
                                      OR (r.PeriodKey = {Mar} AND (r.Ordinal + c.Ordinal) % 7 = 0) THEN 1 ELSE 0 END AS Calculated,
                               CASE WHEN r.PeriodKey = {Mar} AND (r.Ordinal + c.Ordinal) % 14 = 0 THEN 1 ELSE 0 END AS NoValue,
                               r.Ordinal + c.Ordinal * 2 AS Mix
                          FROM doc.TableRow AS r
                          JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
                          JOIN cfg.ColumnDef AS c ON c.TableDefId = ti.TableDefId
                         WHERE ti.DocumentId = {doc.DocumentId}) AS x
                 WHERE x.Mix % 5 <> 0
                """).ConfigureAwait(false);
        }

        return doc;
    }
}
