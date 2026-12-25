// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.Conditional.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>What the binding of the calculated column asks of the row.</summary>
public enum BindingCondition
{
    /// <summary>Nothing: every row.</summary>
    None,

    /// <summary>A value of the year that is stored in every month.</summary>
    InEveryMonth,

    /// <summary>A value of the year that is stored in January only, the month that owns it.</summary>
    InJanuaryOnly,
}

/// <summary>
/// A calculated column of September, looked at from January, March and September: every report view shows the number the grid shows, whether
/// the binding has a condition or not, for an open and for an approved September.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    [Theory]
    [InlineData(BindingCondition.None, false)]
    [InlineData(BindingCondition.None, true)]
    [InlineData(BindingCondition.InEveryMonth, false)]
    [InlineData(BindingCondition.InEveryMonth, true)]
    [InlineData(BindingCondition.InJanuaryOnly, false)]
    [InlineData(BindingCondition.InJanuaryOnly, true)]
    public async Task A_calculated_column_of_another_month_is_the_same_number_in_the_views_and_in_the_grid(BindingCondition condition, bool approved)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var rows = await SeedYearAsync(doc, v);
            var calc = await SeedCalcAsync(doc, v, rows);
            var (a, k9) = (v.Cols["A"], v.Cols["K_M09"]);

            // The stored copies are those of the runs: 90 in September, 30 in March. A = 7 is entered in January.
            await ExecuteAsync($"""
                DELETE FROM doc.CellValue WHERE ColumnDefId = {k9};
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, IsCalculated)
                VALUES {Cell(209909, rows[209909].R1, k9, v.TableId, 90m, null)}, {Cell(209903, rows[209903].R1, k9, v.TableId, 30m, null)};
                """);
            if (condition == BindingCondition.InEveryMonth)
            {
                await ExecuteAsync($"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                    VALUES (209903, {rows[209903].R1}, {a}, {v.TableId}, 7, 0), (209909, {rows[209909].R1}, {a}, {v.TableId}, 7, 0);
                    """);
            }

            if (condition != BindingCondition.None)
            {
                // The text of the number as the matching rule writes it.
                var stored = MatchText(await SliceAsync(doc, v, rows[209901].Instance, 209901), rows[209901].R1, a);
                await ExecuteAsync($"UPDATE cfg.CalculationBinding SET MatchJson = N'{{\"{a}\":\"{stored}\"}}' WHERE TableDefId = {v.TableId}");
            }

            if (approved)
            {
                int sheet;
                await using (var db = _sql.CreateContext())
                {
                    sheet = await db.TableDefs.Where(t => t.Id == v.TableId).Select(t => t.SheetDefId).SingleAsync();
                }

                await ApprovedMonths.ApproveAsync(_sql, doc, sheet, new PeriodKey(209909));

                // Later the column is bound to another output: the approved September keeps its number, 90.
                await ApprovedMonths.SwitchOffBindingsAsync(_sql, v.TableId);
                await using var later = _sql.CreateContext();
                var methodology = await later.MethodologyVersions.Where(m => m.Id == calc.MethodologyVersionId).Select(m => m.MethodologyId).SingleAsync();
                later.CalculationBindings.Add(new CalculationBinding(v.TableId, k9, methodology, "LATER", "{}"));
                await later.SaveChangesAsync();
                await ExecuteAsync($"""
                    INSERT INTO calc.CalculationResult
                        (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
                    VALUES (209909, NEXT VALUE FOR calc.CalculationResultSeq, {calc.Run909}, {calc.MethodologyVersionId}, {doc}, {rows[209909].Instance}, N'R1', N'LATER', 80, {calc.UnitId}, 0),
                           (209903, NEXT VALUE FOR calc.CalculationResultSeq, {calc.Run903}, {calc.MethodologyVersionId}, {doc}, {rows[209903].Instance}, N'R1', N'LATER', 20, {calc.UnitId}, 0);
                    """);
            }

            await GenerateAsync(v.VersionId, routing: false);

            var grid = new Dictionary<int, decimal?>();
            foreach (var period in new[] { 209901, 209903, 209909 })
            {
                var cells = await SliceAsync(doc, v, rows[period].Instance, period);
                grid[period] = cells.SingleOrDefault(c => c.Address.TableRowId == rows[period].R1 && c.Address.ColumnDefId == k9)?.Value.ValueNumeric;
            }

            var shown = new List<(string Reader, int Period, decimal? Value)>();
            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") })
            {
                shown.AddRange((await RowsAsync(view, doc)).Where(r => r.RowKey == "R1").Select(r => (view, r.Period, r.KM09)));
                shown.AddRange((await QueryAsync($"SELECT _PeriodKey, [K] FROM rpt.[{view}_m] WHERE _DocumentId = {doc} AND _RowKey = N'R1' AND _Month = 9"))
                    .Select(r => (view + "_m", (int)r[0]!, (decimal?)r[1])));
            }

            shown.AddRange((await QueryAsync(
                    $"SELECT PeriodKey, ValueNumeric FROM rpt.v_DocumentCells WHERE DocumentId = {doc} AND RowKey = N'R1' AND ColumnCode = N'K_M09'"))
                .Select(r => ("v_DocumentCells", (int)r[0]!, (decimal?)r[1])));

            // Three months in each wide view, September in each month view, the two stored cells in the long view.
            Assert.Equal(10, shown.Count);
            Assert.Equal([90m, 90m, 90m], grid.Values);
            var wrong = shown.Where(s => s.Value != grid[s.Period]).ToList();
            Assert.True(wrong.Count == 0, $"grid 90; {string.Join("; ", shown.Select(s =>
                string.Create(CultureInfo.InvariantCulture, $"{s.Reader.Replace(tpl, "T", StringComparison.Ordinal)} {s.Period}={s.Value:0.##}")))}");
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId IN ({string.Join(",", _documents.DefaultIfEmpty(0))})");
            await CleanupAsync();
        }
    }

    private static string? MatchText(IReadOnlyList<Ecr.Application.Ports.CellRecord> cells, long row, int column)
        => Ecr.Domain.Entities.Calculations.MethodologyRuleMatcher.Text(
            cells.Single(c => c.Address.TableRowId == row && c.Address.ColumnDefId == column).Value);

    /// <summary>The table as its page shows it: the routed cells and the results of the methodologies on them.</summary>
    private async Task<IReadOnlyList<Ecr.Application.Ports.CellRecord>> SliceAsync(long documentId, Version table, long instanceId, int period)
    {
        await using var db = _sql.CreateContext();
        var services = new ServiceCollection();
        services.AddScoped(_ => _sql.CreateContext());
        await using var provider = services.BuildServiceProvider();
        var registry = new TemplateLayoutRegistry(provider.GetRequiredService<IServiceScopeFactory>());
        await registry.RefreshAsync(CancellationToken.None);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var metadata = new MetadataCache(memory, db);
        var router = new MonthColumnRouter(db, new ConfigurationBuilder().Build(), registry);
        var store = new MonthRoutedCellStore(new NormalizedCellStore(db), router, metadata, db);
        var definition = (await metadata.GetAsync(table.VersionId, CancellationToken.None)).Sheets.SelectMany(s => s.Tables).Single(t => t.Id == table.TableId);
        var calculated = definition.Columns.Where(c => c.DataType == CellDataType.Calculated).Select(c => c.Id).ToHashSet();
        var instance = await new RowStore(db, new BulkCellLoader(_sql.ConnectionString, 1000), new TestClock(Now)).ResolveTableInstanceAsync(instanceId, CancellationToken.None);
        var owners = await CalculatedOwnerRouting.OwnerPeriodsAsync(router, documentId, instance, definition, calculated, CancellationToken.None);
        var ids = await db.TableRows.AsNoTracking().Where(r => r.TableInstanceId == instanceId)
            .ToDictionaryAsync(r => r.RowKeyValue, r => r.Id, StringComparer.Ordinal);
        var cells = await store.ReadSliceAsync(instanceId, new PeriodKey(period), CancellationToken.None);
        var shown = await new CalculatedCellOverlay(new MethodologyStore(db), new CalculationResultStore(db, new TestClock(Now)))
            .ApplyAsync(documentId, period, [new OverlayTable(instanceId, table.TableId, ids, cells, calculated, owners)], CancellationToken.None);
        return shown[instanceId];
    }
}
