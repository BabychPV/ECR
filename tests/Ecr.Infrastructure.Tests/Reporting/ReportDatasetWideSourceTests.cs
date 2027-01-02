// tests/Ecr.Infrastructure.Tests/Reporting/ReportDatasetWideSourceTests.cs
using System.Diagnostics;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// integ-rds-max-columns, AC-0 і AC-3: набір над ШИРОКИМ джерелом (532 колонки, як T3_00 стенда) проходить перевірку, публікується,
/// вʼюха <c>rpt.ds_*</c> створюється з усіма колонками, читається і будується швидко. Власна база.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "RDS")]
public sealed class ReportDatasetWideSourceTests : IAsyncLifetime
{
    private const int UserId = 1;
    private const int WideColumns = 532;
    private static readonly DateTime Now = new(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_rdswide");

    public async Task InitializeAsync()
    {
        await _sql.InitializeAsync();
        var data = string.Join(", ", Enumerable.Range(1, WideColumns).Select(i => $"CAST({i} AS decimal(34,16)) AS C{i:000}"));
        var wide =
            "CREATE VIEW rpt.v_T_S_Wide AS SELECT 1 AS _ProjectId, CAST(N'P1' AS nvarchar(64)) AS _ProjectCode, CAST(10 AS bigint) AS _DocumentId, "
            + "CAST(N'D' AS nvarchar(200)) AS _DocumentKey, 202601 AS _PeriodKey, CAST(2 AS tinyint) AS _Status, CAST(1 AS bigint) AS _RowId, "
            + "CAST(N'r' AS nvarchar(100)) AS _RowKey, 1 AS _RowOrdinal, CAST(N'1' AS nvarchar(20)) AS _TemplateVersion, " + data
            + ", CAST(0 AS smallint) AS _SheetCopyOrdinal, CAST(N's' AS nvarchar(4000)) AS _SheetDisplayName, CAST(0 AS bit) AS _IsArchived, "
            + "CAST(0 AS tinyint) AS _WorkflowMode, CAST(0 AS tinyint) AS _RecalculatedAfterSubmission";
        await ExecuteAsync(wide);

        // Three rows equal in everything but the row itself, in no order.
        await ExecuteAsync(wide.Replace("v_T_S_Wide", "v_T_S_Equal", StringComparison.Ordinal)
            .Replace("CAST(1 AS bigint) AS _RowId", "CAST(x.n AS bigint) AS _RowId", StringComparison.Ordinal) + " FROM (VALUES (3), (1), (2)) AS x (n)");
    }

    public Task DisposeAsync() => _sql.DisposeAsync();

    private static ReportDatasetSpec WideSpec(int columns, string table = "Wide")
    {
        var cols = Enumerable.Range(1, columns).Select(i => new DatasetColumnSpec($"K{i:000}", ReportDatasetColumnKind.Number)).ToList();
        var map = Enumerable.Range(1, columns).ToDictionary(
            i => $"K{i:000}", i => new DatasetMapSpec(ReportDatasetMapKind.Column, Column: $"C{Math.Min(i, WideColumns):000}"));
        var source = new DatasetSourceSpec(
            null, "T", "S", table, ReportDatasetSourceShape.Wide, null, null, null, null, null, map);
        return new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, table, new Dictionary<string, string> { ["en"] = "Wide" }, null, null, cols, [source]);
    }

    /// <summary>AC-0 і AC-3: перевірка без помилок, публікація, вʼюха на 532 колонки + службові, SELECT TOP 1, час збірки ≤ 5 с.</summary>
    [Fact]
    public async Task Набір_на_532_колонки_перевіряється_публікується_будується_і_читається()
    {
        var spec = WideSpec(WideColumns);

        await using (var db = _sql.CreateContext())
        {
            var checker = new ReportDatasetChecker(new ReportDatasetStore(db), new ReportDatasetViewGenerator(db), new ReportDatasetLimits());
            var diagnostics = await checker.CheckAsync(spec, null, new AccessBuilder().Build(), default);
            Assert.DoesNotContain(diagnostics, d => d.Level == DatasetDiagnosticLevel.Error);
        }

        int id;
        await using (var db = _sql.CreateContext())
        {
            id = (await new ReportDatasetStore(db).CreateAsync(spec, Now, default))!.Value;
        }

        await using (var db = _sql.CreateContext())
        {
            var store = new ReportDatasetStore(db);
            var draft = await store.GetDraftAsync(id, default);
            Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, UserId, "wide", Now, default));
        }

        DatasetViewResult result;
        var clock = Stopwatch.StartNew();
        await using (var db = _sql.CreateContext())
        {
            result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
        }

        clock.Stop();

        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"генерація вʼюхи на {WideColumns} колонок зайняла {clock.Elapsed.TotalSeconds:0.0} с");

        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.ds_Wide') AND name LIKE N'K[0-9][0-9][0-9]'";
        Assert.Equal(WideColumns, (int)(await count.ExecuteScalarAsync())!);

        await using var top = connection.CreateCommand();
        top.CommandText = "SELECT TOP 1 * FROM rpt.ds_Wide";
        await using var reader = await top.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(532m, reader.GetDecimal(reader.GetOrdinal("K532")));
    }

    /// <summary>Rows with the same month, document and place come in one order, whether the data set is read once or by its keys.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(500)]
    public async Task Equal_rows_of_a_preview_have_one_order(int columns)
    {
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(WideSpec(columns, "Equal"), Now, default))!.Value;
        var draft = await store.GetDraftAsync(id, default);

        async Task<string> LookAsync(int top)
        {
            var seen = await new ReportDatasetViewGenerator(db).PreviewAsync(draft!.RevisionId, null, projectId: 1, null, null, null, top, default);
            var row = seen.Columns.ToList().IndexOf("_RowId");
            return string.Join(' ', seen.Rows.Select(r => r[row]));
        }

        Assert.Equal(("1 2 3", "1 2"), (await LookAsync(10), await LookAsync(2)));
    }

    private async Task ExecuteAsync(string script)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline).Where(b => !string.IsNullOrWhiteSpace(b)))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            await command.ExecuteNonQueryAsync();
        }
    }
}
