// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.LaterBinding.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What happens to a month after it is approved.</summary>
public enum AfterApproval
{
    /// <summary>The column is bound to another result; the year stays live.</summary>
    Rebound,

    /// <summary>The column is bound to another result, then the year goes to the archive.</summary>
    ReboundThenArchived,

    /// <summary>The year goes to the archive, then the column is bound to another result.</summary>
    ArchivedThenRebound,
}

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    private const string BoundAtApproval = "OUT_OLD";
    private const string BoundLater = "OUT_NEW";
    private const string ResultColumn = "K_M01";
    private const decimal LaterRow = 3333.25m;

    private static readonly bool[] BeforeAndAfter = [false, true];

    /// <summary>
    /// An approved month shows the result it was approved with. The binding of the column is changed afterwards, the results of the other
    /// output are there, and a row was added: every view of the table, the long view and the data sets give the numbers of the page.
    /// </summary>
    /// <remarks>
    /// The view of the cells by permit has columns of entered numbers only, so no binding can change it: the test holds that it does not
    /// give the column at all.
    /// </remarks>
    [Theory]
    [InlineData(0, AfterApproval.Rebound)]
    [InlineData(0, AfterApproval.ReboundThenArchived)]
    [InlineData(0, AfterApproval.ArchivedThenRebound)]
    [InlineData(1, AfterApproval.Rebound)]
    [InlineData(1, AfterApproval.ReboundThenArchived)]
    [InlineData(1, AfterApproval.ArchivedThenRebound)]
    public async Task A_report_of_an_approved_month_keeps_its_number_when_the_binding_changes(int layout, AfterApproval after)
    {
        var name = string.Empty;
        var versionId = 0;
        CalculatedColumn? calc = null;
        try
        {
            await WithApprovedJanuaryAsync(
                async (_, doc) =>
                {
                    versionId = doc.TemplateVersionId;
                    if (layout == 1)
                    {
                        await ExecuteAsync($"UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {versionId}").ConfigureAwait(true);
                    }

                    await UnderPermitAsync(doc).ConfigureAwait(true);
                    calc = await AddCalculatedAsync(doc, withMay: layout == 1).ConfigureAwait(true);
                    name = await PublishViewAsync(doc).ConfigureAwait(true);
                },
                async january =>
                {
                    var (doc, column) = (january.Doc, calc!);
                    var wide = await PublishDatasetAsync(january, ReportDatasetSourceShape.Wide, ResultColumn).ConfigureAwait(true);
                    var months = await PublishDatasetAsync(january, ReportDatasetSourceShape.MonthRows, "K").ConfigureAwait(true);
                    await january.AddLateRowAsync().ConfigureAwait(true);
                    await ResultsAsync(doc, column, January, column.JanuaryRun, doc.TableInstanceId, "LATER", LaterRow, 4444.25m).ConfigureAwait(true);

                    if (after == AfterApproval.ArchivedThenRebound)
                    {
                        await january.ArchiveAsync().ConfigureAwait(true);
                    }

                    await RebindAsync(doc, column).ConfigureAwait(true);
                    if (after == AfterApproval.ReboundThenArchived)
                    {
                        await january.ArchiveAsync().ConfigureAwait(true);
                    }

                    // The page is what a report is compared with; it must itself be right, or both could be wrong alike.
                    var page = Numbers((await ShownAsync(doc, january.UserName, January, allVersions: true).ConfigureAwait(true)).Page);
                    var expected = new Dictionary<string, decimal> { [column.FirstRow] = Approved };
                    if (layout == 1)
                    {
                        expected["LATER"] = LaterRow;
                    }

                    Assert.Equal(expected, page);

                    // The views as they were made before the change, and made anew after it, as a start of the application does.
                    foreach (var anew in BeforeAndAfter)
                    {
                        if (anew)
                        {
                            await using var db = sql.CreateContext();
                            await new ReportViewGenerator(db).GenerateAsync(versionId, CancellationToken.None).ConfigureAwait(true);
                        }

                        var shown = await InReportsAsync(doc, name, wide, months).ConfigureAwait(true);
                        var wrong = shown.Where(s => Text(s.Value) != Text(page)).Select(s => $"{s.Key}: {Text(s.Value)}").ToList();
                        Assert.True(wrong.Count == 0, $"made anew: {anew}, page: {Text(page)}\n{string.Join('\n', wrong)}");
                        Assert.True(shown.Count >= 7, string.Join(", ", shown.Keys));
                    }

                    Assert.Empty(await RowsOfAsync(
                        $"SELECT RowKey, ValueNumeric FROM rpt.v_DocumentCellsByPermit WHERE DocumentId = {doc.DocumentId} AND ColumnCode = N'{ResultColumn}'")
                        .ConfigureAwait(true));

                    if (layout == 1)
                    {
                        await OpenedInMayAsync(january, column, name).ConfigureAwait(true);
                    }

                    if (after == AfterApproval.Rebound)
                    {
                        // The other binding is a real one: without the approval the reports follow it.
                        await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId}").ConfigureAwait(true);
                        var open = await InReportsAsync(doc, name, wide, months).ConfigureAwait(true);
                        Assert.All(open.Where(s => s.Key != "v_DocumentCells"), s => Assert.Equal(80m, s.Value[column.FirstRow]));
                    }
                }).ConfigureAwait(true);
        }
        finally
        {
            await using var db = sql.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, layout == 1 ? [versionId] : []).ConfigureAwait(true);
        }
    }

    /// <summary>May has an old copy of the January column and a result of its own run: page and views take the approved January.</summary>
    private async Task OpenedInMayAsync(ApprovedJanuary january, CalculatedColumn column, string name)
    {
        var doc = january.Doc;
        var page = Numbers((await ShownAsync(doc with { TableInstanceId = column.MayInstance }, january.UserName, May, allVersions: true)
            .ConfigureAwait(false)).Page);
        Assert.Equal(Approved, page[column.FirstRow]);
        foreach (var view in (await ViewsAsync(name).ConfigureAwait(false)).Where(v => !IsMonthRows(v)))
        {
            var rows = await RowsOfAsync(
                $"SELECT _RowKey, [{ResultColumn}] FROM rpt.[{view}] WHERE _DocumentId = {doc.DocumentId} AND _PeriodKey = {May}").ConfigureAwait(false);
            Assert.Equal((view, Approved), (view, rows[column.FirstRow]));
        }

        var cells = await RowsOfAsync(
            $"SELECT RowKey, ValueNumeric FROM rpt.v_DocumentCells WHERE DocumentId = {doc.DocumentId} AND PeriodKey = {May} AND ColumnCode = N'{ResultColumn}'")
            .ConfigureAwait(false);
        Assert.Empty(cells);   // the long view has the number once, in January
    }

    /// <summary>The numbers of January by row: the views of the table and of its version, wide and by month, the long view, the data sets.</summary>
    private async Task<Dictionary<string, Dictionary<string, decimal>>> InReportsAsync(TestDocument doc, string name, string wide, string months)
    {
        var shown = new Dictionary<string, Dictionary<string, decimal>>(StringComparer.Ordinal);
        foreach (var view in await ViewsAsync(name).ConfigureAwait(false))
        {
            shown[view] = await RowsOfAsync(IsMonthRows(view)
                ? $"SELECT _RowKey, [K] FROM rpt.[{view}] WHERE _DocumentId = {doc.DocumentId} AND _PeriodKey = {January} AND _Month = 1"
                : $"SELECT _RowKey, [{ResultColumn}] FROM rpt.[{view}] WHERE _DocumentId = {doc.DocumentId} AND _PeriodKey = {January}").ConfigureAwait(false);
        }

        shown["v_DocumentCells"] = await RowsOfAsync(
            $"SELECT RowKey, ValueNumeric FROM rpt.v_DocumentCells WHERE DocumentId = {doc.DocumentId} AND PeriodKey = {January} AND ColumnCode = N'{ResultColumn}'")
            .ConfigureAwait(false);
        foreach (var view in new[] { wide, months })
        {
            shown[view] = await RowsOfAsync($"SELECT _RowKey, [Number] FROM rpt.[{view}] WHERE _DocumentId = {doc.DocumentId} AND _PeriodKey = {January}")
                .ConfigureAwait(false);
        }

        return shown;
    }

    private static bool IsMonthRows(string view)
        => view.EndsWith("_m", StringComparison.Ordinal) || view.EndsWith("_mm", StringComparison.Ordinal);

    /// <summary>The stable view of the table, the one of its version and the "a month is a row" views beside them.</summary>
    private async Task<List<string>> ViewsAsync(string name)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name FROM sys.views WHERE schema_id = SCHEMA_ID(N'rpt')
               AND (name IN (@name, @name + N'_m', @name + N'_mm') OR LEFT(name, LEN(@name) + 2) = @name + N'_v') ORDER BY name
            """;
        command.Parameters.AddWithValue("@name", name);
        var views = new List<string>();
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            views.Add(reader.GetString(0));
        }

        return views;
    }

    /// <summary>Row key and number; rows without a number are left out, a row given twice fails.</summary>
    private async Task<Dictionary<string, decimal>> RowsOfAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 300;
        var rows = new Dictionary<string, decimal>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            if (!reader.IsDBNull(1))
            {
                rows.Add(reader.GetString(0), Convert.ToDecimal(reader.GetValue(1), CultureInfo.InvariantCulture));
            }
        }

        return rows;
    }

    /// <summary>The result column on the page: lines "row key={cells}" of <c>ShownAsync</c>.</summary>
    private static Dictionary<string, decimal> Numbers(string page)
    {
        var numbers = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var line in page.Split('\n'))
        {
            var at = line.IndexOf('=', StringComparison.Ordinal);
            using var cells = JsonDocument.Parse(line[(at + 1)..]);
            if (cells.RootElement.TryGetProperty(ResultColumn, out var cell) && cell.ValueKind != JsonValueKind.Null)
            {
                numbers[line[..at]] = decimal.Parse(
                    cell.ValueKind == JsonValueKind.String ? cell.GetString()! : cell.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture);
            }
        }

        return numbers;
    }

    private static string Text(Dictionary<string, decimal> rows)
        => string.Join(", ", rows.OrderBy(r => r.Key, StringComparer.Ordinal)
            .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Key}={r.Value:0.####}")));

    /// <summary>
    /// A result column of January bound to one of two outputs of a methodology, with a current run and the stored cell of the bound one:
    /// 1111.25 and 80 in the first row. With May: a run and an old copy of its own, 2222.25 and 70.
    /// </summary>
    private async Task<CalculatedColumn> AddCalculatedAsync(TestDocument doc, bool withMay)
    {
        await using var db = sql.CreateContext();
        var methodologyId = await ApprovedMonths.MethodologyIdAsync(db).ConfigureAwait(false);
        var version = new MethodologyVersion(methodologyId, "1.0", CalculationLevel.Configuration, createdByUserId: 1, ReportsAt);
        db.MethodologyVersions.Add(version);
        var column = new ColumnDef(
            doc.TableDefId, EcrCode.Create(ResultColumn), new LocalizedText(new Dictionary<string, string> { ["en"] = ResultColumn }),
            100, CellDataType.Calculated);
        column.SetMonth(true, 1);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, column.Id, methodologyId, BoundAtApproval, "{}"));
        var runs = new[] { January, May }.Select(period =>
        {
            var run = new CalculationRun(doc.ProjectId, period, triggeredByUserId: null, ReportsAt, doc.DocumentId);
            run.Complete("Succeeded", ReportsAt.AddMinutes(1), "{}", errorMessage: null);
            run.MakeCurrent();
            return run;
        }).ToList();
        db.CalculationRuns.AddRange(runs);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var firstRow = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        var may = await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == doc.DocumentId && i.TableDefId == doc.TableDefId && i.Id != doc.TableInstanceId)
            .Select(i => i.Id).SingleAsync().ConfigureAwait(false);
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        var calc = new CalculatedColumn(column.Id, methodologyId, version.Id, unit, runs[0].Id, may, firstRow);
        await ResultsAsync(doc, calc, January, runs[0].Id, doc.TableInstanceId, firstRow, Approved, 80m).ConfigureAwait(false);
        if (withMay)
        {
            await ResultsAsync(doc, calc, May, runs[1].Id, may, firstRow, 2222.25m, 70m).ConfigureAwait(false);
        }

        return calc;
    }

    /// <summary>Both outputs of a row in a run, and the stored cell with the one that was bound when the run ended.</summary>
    private Task ResultsAsync(
        TestDocument doc, CalculatedColumn calc, int period, long run, long instance, string row, decimal bound, decimal other)
        => ExecuteAsync(string.Create(CultureInfo.InvariantCulture, $"""
            INSERT INTO calc.CalculationResult
                (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
            VALUES ({period}, NEXT VALUE FOR calc.CalculationResultSeq, {run}, {calc.MethodologyVersionId}, {doc.DocumentId}, {instance}, N'{row}', N'{BoundAtApproval}', {bound}, {calc.UnitId}, 0),
                   ({period}, NEXT VALUE FOR calc.CalculationResultSeq, {run}, {calc.MethodologyVersionId}, {doc.DocumentId}, {instance}, N'{row}', N'{BoundLater}', {other}, {calc.UnitId}, 0);
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, {calc.ColumnId}, {doc.TableDefId}, {bound}, 1, 0
              FROM doc.TableRow AS r WHERE r.PeriodKey = {period} AND r.TableInstanceId = {instance} AND r.RowKey = N'{row}';
            """));

    /// <summary>As an administrator does it: the binding is switched off and the column gets another one.</summary>
    private async Task RebindAsync(TestDocument doc, CalculatedColumn calc)
    {
        await ApprovedMonths.SwitchOffBindingsAsync(sql, doc.TableDefId).ConfigureAwait(false);
        await using var db = sql.CreateContext();
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, calc.ColumnId, calc.MethodologyId, BoundLater, "{}"));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>A published data set over the table with one number; gives the name of its view.</summary>
    private async Task<string> PublishDatasetAsync(ApprovedJanuary january, ReportDatasetSourceShape shape, string column)
    {
        var doc = january.Doc;
        await using var db = sql.CreateContext();
        var template = await db.Templates.Where(t => t.Id == doc.TemplateId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var table = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var userId = await db.Users.Where(u => u.UserName == january.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var code = $"Kept{Guid.NewGuid():N}"[..14];
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null,
            [new DatasetColumnSpec("Number", ReportDatasetColumnKind.Number)],
            [
                new DatasetSourceSpec(
                    null, template, doc.SheetCode, table, shape, null, null, null, null, null,
                    new Dictionary<string, DatasetMapSpec> { ["Number"] = new(ReportDatasetMapKind.Column, Column: column) }),
            ]);
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(spec, ReportsAt, CancellationToken.None).ConfigureAwait(false))!.Value;
        var draft = await store.GetDraftAsync(id, CancellationToken.None).ConfigureAwait(false);
        Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, userId, "test", ReportsAt, CancellationToken.None).ConfigureAwait(false));
        var result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, CancellationToken.None).ConfigureAwait(false));
        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
        return result.ViewName;
    }

    private sealed record CalculatedColumn(
        int ColumnId, int MethodologyId, int MethodologyVersionId, int UnitId, long JanuaryRun, long MayInstance, string FirstRow);
}
