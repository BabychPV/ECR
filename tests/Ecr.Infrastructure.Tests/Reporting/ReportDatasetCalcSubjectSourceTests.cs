// tests/Ecr.Infrastructure.Tests/Reporting/ReportDatasetCalcSubjectSourceTests.cs
using System.Text.RegularExpressions;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// Джерело «Зовнішній розрахунок» (<see cref="ReportDatasetSourceShape.CalcSubject"/>, integ-calc-pi-3): гілка
/// <c>rpt.ds_&lt;Код&gt;</c> читає вʼюху потоку <c>rpt.cs_&lt;Код&gt;</c> РЯДОК ЗА РЯДКОМ — без жодного агрегування
/// ([ПОСТІЙНЕ] рішення людини: агрегує SSRS), з явним приведенням типів, межами періоду за <c>_PeriodKey</c>, відбором рядків
/// і шапкою дозволу за <c>_PermitId</c> рядка. Власна база.
/// </summary>
/// <remarks>
/// Вʼюха потоку тут ПІДСТАВНА, але з колонками й типами справжнього генератора PR-2b (<c>rpt.usp_GenerateCalcSubjectViews</c>,
/// 350b0f50a): <c>_RowKey nvarchar(100)</c>, <c>_PeriodKey int</c>, <c>_PeriodStatus</c> ТЕКСТОМ (<c>N'Approved'</c> /
/// <c>N'Open'</c>), <c>_PermitId int</c>, <c>ProjectId int</c>, <c>ProjectCode nvarchar(64)</c>, далі колонки конфігурації:
/// текст <c>nvarchar(4000)</c>, число <c>decimal(38,12)</c>.
/// Мутації <c>rpt.usp_BuildDatasetSelect</c>: без приведення типу — червоний «типи й рядки» (Emission стає decimal(38,12));
/// межа періоду лише для <c>@shape = 0</c> — червоний «типи й рядки» (зайві місяці); текстовий <c>_PeriodStatus</c> лише
/// для цілого типу — червоний «типи й рядки» (<c>_Status</c> порожній).
/// </remarks>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "RDS")]
public sealed class ReportDatasetCalcSubjectSourceTests : IAsyncLifetime
{
    private const int UserId = 1;

    private static readonly DateTime Now = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlyList<DatasetColumnSpec> Columns =
    [
        new("Flare", ReportDatasetColumnKind.Text),
        new("Emission", ReportDatasetColumnKind.Number),
        new("EmissionWide", ReportDatasetColumnKind.WideNumber),
        new("Period", ReportDatasetColumnKind.Number),
        new("PermitNo", ReportDatasetColumnKind.Text),
        new("Form300", ReportDatasetColumnKind.Bool),
    ];

    private static readonly DatasetJoinSpec Permit = new(
        "permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: "AIR"), [new("_PermitId", "_EntryId")]);

    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_rdscalc");

    public async Task InitializeAsync()
    {
        await _sql.InitializeAsync();
        await ExecuteAsync(FakeViews);
    }

    public Task DisposeAsync() => _sql.DisposeAsync();

    [Fact]
    public async Task Потік_читається_рядок_за_рядком_з_типами_межами_відбором_і_дозволом_рядка()
    {
        var id = await CreateAsync("Flares300", Stream(from: 202601, to: 202602));

        // Опис переживає збереження: вид, код потоку, порожні коди таблиці шаблону.
        await using (var db = _sql.CreateContext())
        {
            var draft = await new ReportDatasetStore(db).GetDraftAsync(id, default);
            var source = Assert.Single(draft!.Spec.Sources);
            Assert.Equal(
                (ReportDatasetSourceShape.CalcSubject, "FLARE", string.Empty, string.Empty, string.Empty),
                (source.Shape, source.CalcSubjectCode, source.TemplateCode, source.SheetCode, source.TableCode));
        }

        await PublishAsync(id);
        var result = await GenerateAsync(id);
        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");

        // Без агрегування: кожен рядок потоку в межах — рядок набору (два рядки F1 за січень лишаються двома).
        // _Status — код стану як у гілках таблиць: N'Approved' → 2, N'Open' → 0.
        var rows = await QueryAsync(
            "SELECT Flare, Emission, EmissionWide, Period, PermitNo, Form300, _PeriodKey, _Status, _ProjectId, _ProjectCode, _SourceTable FROM rpt.ds_Flares300 ORDER BY _PeriodKey, EmissionWide");
        Assert.Equal(
            ["F1|1.5|1.5|202601|A-1|True|202601|2|||FLARE",
             "F1|2.5|2.5|202601|A-1|True|202601|2|||FLARE",
             // 21 цілий знак: у «число» (decimal(34,16)) не влазить — порожньо; «широке число» бере значення потоку як є.
             // Дозволу в рядку немає — колонки дозволу порожні.
             "F1||123456789012345678901.5|202602|||202602|0|||FLARE"],
            rows.Select(Line).ToList());

        // Контракт вʼюхи — типи колонок набору: «число» decimal(34,16), «широке число» — тип потоку decimal(38,12).
        var types = await QueryAsync(
            "SELECT c.name, t.name, c.precision, c.scale FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE c.object_id = OBJECT_ID(N'rpt.ds_Flares300') AND c.name IN (N'Emission', N'EmissionWide', N'Form300', N'_PeriodKey', N'_Status')");
        Assert.Equal(
            ["EmissionWide|decimal|38|12", "Emission|decimal|34|16", "Form300|bit|1|0", "_PeriodKey|int|10|0", "_Status|tinyint|3|0"],
            types.Select(Line).OrderBy(x => x, StringComparer.Ordinal).ToList());

        var definition = await DefinitionAsync("ds_Flares300");
        Assert.Contains("FROM rpt.[cs_FLARE] AS s", definition, StringComparison.Ordinal);
        Assert.Contains("s.[CO2] AS [EmissionWide]", definition, StringComparison.Ordinal);   // тип той самий — без TRY_CAST
        Assert.Contains("LEFT JOIN rpt.[pt_AIR] AS j1 ON j1.[_EntryId] = s.[_PermitId]", definition, StringComparison.Ordinal);
        Assert.DoesNotContain("hdr_", definition, StringComparison.Ordinal);       // шапки документа в потоку немає
        Assert.DoesNotContain("GROUP BY", definition, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("Unchanged", (await GenerateAsync(id)).Action);
    }

    [Fact]
    public async Task Опис_потоку_дає_колонки_вʼюхи_а_відсутній_потік_не_існує()
    {
        await using var db = _sql.CreateContext();
        var generator = new ReportDatasetViewGenerator(db);

        var stream = await generator.DescribeCalcSubjectAsync("FLARE", default);
        var missing = await generator.DescribeCalcSubjectAsync("NOPE", default);

        Assert.Equal(("cs_FLARE", true), (stream.ViewName, stream.Exists));
        Assert.Contains(stream.Columns, c => c.Name == "_PermitId" && c.IsService);
        Assert.Contains(stream.Columns, c => c.Name == "CO2" && !c.IsService && c.Kind == ReportDatasetColumnKind.WideNumber);
        Assert.Contains(stream.Columns, c => c.Name == "Source" && c.Kind == ReportDatasetColumnKind.Text);
        Assert.Contains(stream.Columns, c => c.Name == "ProjectCode");
        Assert.Equal(("cs_NOPE", false), (missing.ViewName, missing.Exists));
    }

    [Fact]
    public async Task Відсутня_вʼюха_потоку_не_дає_вʼюхи_набору()
    {
        var id = await CreateAsync("NoStream", Stream(code: "NOPE"));
        await PublishAsync(id);

        var result = await GenerateAsync(id);

        Assert.False(result.IsCurrent, $"{result.Action}: {result.Warning}");
        Assert.Contains("calculation stream", result.Warning ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Перегляд_проєкту_бере_рядки_потоку_без_проєкту_і_свого_проєкту()
    {
        var id = await CreateAsync("FlarePreview", Stream());
        await using var db = _sql.CreateContext();
        var draft = await new ReportDatasetStore(db).GetDraftAsync(id, default);
        var generator = new ReportDatasetViewGenerator(db);

        var project1 = await generator.PreviewAsync(draft!.RevisionId, null, projectId: 1, null, null, null, top: 100, default);
        var project2 = await generator.PreviewAsync(draft.RevisionId, null, projectId: 2, null, null, null, top: 100, default);

        // Чотири рядки без проєкту + рядок проєкту 2: проєкт 1 бачить чотири, проєкт 2 — пʼять.
        Assert.Equal((4, 5), (project1.Rows.Count, project2.Rows.Count));
    }

    /// <summary>AC-6: обліковий запис SSRS (роль <c>rpt_reader</c>, право на СХЕМУ) читає вʼюху набору над потоком.</summary>
    [Fact]
    public async Task Роль_rpt_reader_читає_вʼюху_набору_над_потоком()
    {
        var id = await CreateAsync("FlareSsrs", Stream(from: 202601, to: 202601));
        await PublishAsync(id);
        Assert.True((await GenerateAsync(id)).IsCurrent);

        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, """
            IF USER_ID(N'rpt_probe') IS NULL CREATE USER rpt_probe WITHOUT LOGIN;
            ALTER ROLE rpt_reader ADD MEMBER rpt_probe;
            """);
        await ExecuteAsync(connection, "EXECUTE AS USER = N'rpt_probe';");
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM rpt.ds_FlareSsrs";
            Assert.Equal(2, (int)(await command.ExecuteScalarAsync())!);
        }
        finally
        {
            await ExecuteAsync(connection, "REVERT;");
        }
    }

    /// <summary>
    /// Вʼюха потоку з колонками й типами генератора PR-2b (службові в його порядку; текст — <c>nvarchar(4000)</c>, число —
    /// <c>TRY_CONVERT(decimal(38, 12), …)</c>) і шапка дозволу (як у <c>rpt.pt_AIR</c>: <c>_EntryId int</c>, позначки форм —
    /// <c>bit</c>). Рядок 202512 і 202603 — поза межами першого тесту; рядок проєкту 2 — лише для перегляду.
    /// </summary>
    private const string FakeViews = """
        CREATE VIEW rpt.cs_FLARE AS
        SELECT CAST(v.rk AS nvarchar(100)) AS [_RowKey], CAST(v.period AS int) AS [_PeriodKey], v.status AS [_PeriodStatus],
               CAST(v.permit AS int) AS [_PermitId], CAST(v.project AS int) AS ProjectId, CAST(v.pcode AS nvarchar(64)) AS ProjectCode,
               CAST(v.src AS nvarchar(4000)) AS Source, TRY_CONVERT(decimal(38, 12), v.co2) AS CO2
          FROM (VALUES (N'r0', 202512, N'Open', 1, NULL, NULL, N'F1', N'9'),
                       (N'r1', 202601, N'Approved', 1, NULL, NULL, N'F1', N'1.5'),
                       (N'r2', 202601, N'Approved', 1, NULL, NULL, N'F1', N'2.5'),
                       (N'r3', 202601, N'Approved', 2, NULL, NULL, N'F2', N'7'),
                       (N'r4', 202602, N'Open', NULL, NULL, NULL, N'F1', N'123456789012345678901.5'),
                       (N'r5', 202603, N'Open', 1, 2, N'P2', N'F1', N'4')) AS v(rk, period, status, permit, project, pcode, src, co2)
         WHERE v.src = N'F1' OR v.period = 202601;
        GO
        CREATE VIEW rpt.pt_AIR AS
        SELECT CAST(v.id AS int) AS _EntryId, CAST(v.code AS nvarchar(100)) AS _EntryCode,
               CAST(v.number AS nvarchar(1000)) AS Permit_Number, CAST(v.f300 AS bit) AS Form_300
          FROM (VALUES (1, N'PA', N'A-1', 1), (2, N'PB', N'B-2', 0)) AS v(id, code, number, f300);
        """;

    private static DatasetSourceSpec Stream(string code = "FLARE", int? from = null, int? to = null) => new(
        "flares", string.Empty, string.Empty, string.Empty, ReportDatasetSourceShape.CalcSubject, from, to, null, null,
        [new DatasetRowFilterSpec("Source", "eq", ["F1"])],
        new Dictionary<string, DatasetMapSpec>
        {
            ["Flare"] = new(ReportDatasetMapKind.Column, Column: "Source"),
            ["Emission"] = new(ReportDatasetMapKind.Column, Column: "CO2"),
            ["EmissionWide"] = new(ReportDatasetMapKind.Column, Column: "CO2"),
            ["Period"] = new(ReportDatasetMapKind.Service, Service: "periodKey"),
            ["PermitNo"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "permit"),
            ["Form300"] = new(ReportDatasetMapKind.Column, Column: "Form_300", Join: "permit"),
        },
        [Permit],
        code);

    private async Task<int> CreateAsync(string code, DatasetSourceSpec source)
    {
        await using var db = _sql.CreateContext();
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, "SSRS", Columns, [source]);
        var id = await new ReportDatasetStore(db).CreateAsync(spec, Now, default);
        Assert.NotNull(id);
        return id.Value;
    }

    private async Task PublishAsync(int datasetId)
    {
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var draft = await store.GetDraftAsync(datasetId, default);
        Assert.NotNull(draft);
        Assert.NotNull(await store.PublishDraftAsync(datasetId, draft.RowVersion, UserId, "test", Now, default));
    }

    private async Task<Ecr.Application.Ports.DatasetViewResult> GenerateAsync(int datasetId)
    {
        await using var db = _sql.CreateContext();
        return Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(datasetId, default));
    }

    private async Task<string?> DefinitionAsync(string view)
        => (await QueryAsync($"SELECT OBJECT_DEFINITION(OBJECT_ID(N'rpt.{view}', N'V'))"))[0][0] as string;

    private static string Line(object?[] row) => string.Join("|", row.Select(v => v switch
    {
        null => string.Empty,
        decimal d => (d / 1.0000000000000000000000000000m).ToString(System.Globalization.CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString(),
    }));

    private async Task ExecuteAsync(string script)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, script);
    }

    private static async Task ExecuteAsync(SqlConnection connection, string script)
    {
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline).Where(b => !string.IsNullOrWhiteSpace(b)))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task<List<object?[]>> QueryAsync(string sql)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = await reader.IsDBNullAsync(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }
}
