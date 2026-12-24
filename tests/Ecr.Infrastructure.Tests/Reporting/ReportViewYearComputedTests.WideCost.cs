using System.Diagnostics;
using System.Globalization;
using System.Text;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>Diagnostics: cost before and after. Prints numbers and fails on purpose. Evidence only, never merged.</summary>
public sealed partial class ReportViewWideTableTests
{
    /// <summary>Views whose row fits: text and slot map byte for byte those of the batch base (3ddbd49c6). And the time to generate, narrow and wide.</summary>
    [Fact]
    public async Task Narrow_views_are_unchanged()
    {
        var report = new StringBuilder().AppendLine();
        var made = new List<(string Name, string Tpl, Version V, bool Narrow)>();
        foreach (var groups in new[] { 1, 4, 8, 10, 20, 40, 58 })
        {
            var columns = Enumerable.Range(1, groups).SelectMany(g => Enumerable.Range(1, 12)
                .Select(m => new WideColumn(YearCode(g, m), GroupType(g), (byte)m))).ToList();
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
            await SetLayoutAsync(v.VersionId, 1);
            await BindAsync(v, columns);
            made.Add((string.Create(CultureInfo.InvariantCulture, $"year {columns.Count}"), tpl, v, groups <= 8));
        }

        foreach (var (calculated, entered) in new[] { (3, 5), (40, 20) })
        {
            var columns = Codes("K", calculated, CellDataType.Calculated).Concat(Codes("E", entered, CellDataType.Decimal)).Concat(Codes("D", 4, CellDataType.Date))
                .Concat(Codes("S", 4, CellDataType.String)).Concat(Codes("B", 3, CellDataType.Bool)).ToList();
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.PerPeriodInstance, columns);
            await BindAsync(v, columns);
            made.Add((string.Create(CultureInfo.InvariantCulture, $"month {columns.Count}"), tpl, v, true));
        }

        var texts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var side in new[] { "base", "now", "base", "now" })
        {
            foreach (var name in new[] { "05-rpt-views.sql", "17-rpt-datasets.sql" })
            {
                var text = await File.ReadAllTextAsync(side == "base"
                    ? Path.Combine(AppContext.BaseDirectory, "Reporting", "Golden", "base-" + name)
                    : Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", name));
                foreach (var batch in Ecr.Infrastructure.Persistence.SqlBatches.Split(text))
                {
                    await ExecuteAsync(batch);
                }
            }

            foreach (var (name, tpl, v, narrow) in made)
            {
                var like = Sanitize($"v_{tpl}_S_T");
                foreach (var routing in new[] { false, true })
                {
                    await ExecuteAsync($"DECLARE @d nvarchar(max) = (SELECT CONCAT(N'DROP VIEW rpt.', QUOTENAME(name), N';') FROM sys.views WHERE schema_id = SCHEMA_ID(N'rpt') AND LEFT(name, {like.Length}) = N'{like}' FOR XML PATH('')); EXEC (@d); DELETE rpt.ViewSlot WHERE LEFT(ViewName, {like.Length}) = N'{like}';");
                    var clock = Stopwatch.StartNew();
                    await GenerateAsync(v.VersionId, routing);
                    clock.Stop();
                    var views = await QueryAsync($"SELECT name, OBJECT_DEFINITION(object_id) FROM sys.views WHERE schema_id = SCHEMA_ID(N'rpt') AND LEFT(name, {like.Length}) = N'{like}' ORDER BY name");
                    var slots = await QueryAsync($"SELECT ViewName, ColumnDefId, Slot FROM rpt.ViewSlot WHERE LEFT(ViewName, {like.Length}) = N'{like}' ORDER BY ViewName, ColumnDefId, Slot");
                    var text = string.Join('\n', views.Concat(slots).Select(r => string.Join('|', r)));
                    report.AppendLine(CultureInfo.InvariantCulture, $"{side} {name} routing {routing}: {clock.ElapsedMilliseconds} ms, {views.Count} views, {slots.Count} slots, {text.Length} chars");
                    if (narrow)
                    {
                        var key = $"{name} routing {routing}";
                        if (!texts.TryGetValue(key, out var all))
                        {
                            texts[key] = all = [];
                        }

                        all.Add(text);
                    }
                }
            }
        }

        foreach (var (key, all) in texts)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"SAME {key}: {all.TrueForAll(x => string.Equals(x, all[0], StringComparison.Ordinal))} ({all.Count} builds)");
        }

        Assert.Fail(report.ToString());
    }
}
