using System.Data;
using System.Text.RegularExpressions;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F399: datasets that start from a table of a template or from a calculation stream are built into the same text as before a dataset could start from a permit.
/// The texts were taken from the procedure of 17dc72989, before that change. Its own database.
/// </summary>
/// <remarks>A wanted change of the text: take the new one from the message of the failure.</remarks>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F399")]
public sealed class ReportDatasetUnchangedTextTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_rdstext");

    public async Task InitializeAsync()
    {
        await _sql.InitializeAsync();
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        foreach (var view in Regex.Split(Views, @"^GO\s*$", RegexOptions.Multiline))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = view;
            await command.ExecuteNonQueryAsync();
        }
    }

    public Task DisposeAsync() => _sql.DisposeAsync();

    /// <summary>An old table until a month with a filter, versions and a joined permit, then a table where a month is a row.</summary>
    [Fact]
    public Task A_table_and_a_table_of_months() => SameAsync(
        "Tables",
        ReportDatasetUnchangedTexts.Tables,
        Source("old", "Old", ReportDatasetSourceShape.Wide, new()
        {
            ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
            ["Note"] = new(ReportDatasetMapKind.FirstNonEmpty, Columns: ["Blank", "Vol", "Note"]),
            ["Permit"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "permit"),
            ["Mon"] = new(ReportDatasetMapKind.Service, Service: "month"),
        }) with
        {
            ToYearMonth = 202606,
            TemplateVersions = ["1", "7"],
            RowFilter = [new DatasetRowFilterSpec("Unit_Id", "in", ["5", "6"]), new DatasetRowFilterSpec("Note", "notEmpty")],
            Joins = [Permit("Unit_Id")],
        },
        Source("new", "New", ReportDatasetSourceShape.MonthRows, new()
        {
            ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Volume"),
            ["Note"] = new(ReportDatasetMapKind.Constant, Value: "o'ne"),
            ["Mon"] = new(ReportDatasetMapKind.Service, Service: "month"),
        }) with
        {
            FromYearMonth = 202607,
        });

    /// <summary>A number of a table with the permit it is counted for.</summary>
    [Fact]
    public Task A_fact_of_a_permit() => SameAsync(
        "Fact",
        ReportDatasetUnchangedTexts.Fact,
        Source("fact", "Fact", ReportDatasetSourceShape.PermitFact, new()
        {
            ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Value"),
            ["Note"] = new(ReportDatasetMapKind.Column, Column: "PermitCode"),
            ["Permit"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "permit"),
            ["Mon"] = new(ReportDatasetMapKind.Service, Service: "month"),
        }) with
        {
            FromYearMonth = 202601,
            ToYearMonth = 202612,
            Joins = [Permit("Permit_Id")],
        });

    /// <summary>A calculation stream beside a table: the dataset has the column that says a result is outdated.</summary>
    [Fact]
    public Task A_calculation_stream_beside_a_table() => SameAsync(
        "Stream",
        ReportDatasetUnchangedTexts.Stream,
        Source("flares", string.Empty, ReportDatasetSourceShape.CalcSubject, new()
        {
            ["Volume"] = new(ReportDatasetMapKind.Column, Column: "CO2"),
            ["Note"] = new(ReportDatasetMapKind.Column, Column: "Source"),
            ["Permit"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "permit"),
            ["Mon"] = new(ReportDatasetMapKind.Service, Service: "periodKey"),
        }) with
        {
            TemplateCode = string.Empty,
            SheetCode = string.Empty,
            CalcSubjectCode = "FLARE",
            FromYearMonth = 202601,
            RowFilter = [new DatasetRowFilterSpec("Source", "eq", ["F1"])],
            Joins = [Permit("_PermitId")],
        },
        Source("old", "Old", ReportDatasetSourceShape.Wide, new() { ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Vol") }));

    private async Task SameAsync(string code, string expected, params DatasetSourceSpec[] sources)
    {
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, "SSRS",
            [
                new("Volume", ReportDatasetColumnKind.Number), new("Note", ReportDatasetColumnKind.Text), new("Permit", ReportDatasetColumnKind.Text),
                new("Mon", ReportDatasetColumnKind.Number),
            ],
            sources);
        var id = (await store.CreateAsync(spec, Now, default))!.Value;
        var revision = (await store.GetDraftAsync(id, default))!.RevisionId;

        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DECLARE @b nvarchar(max), @e nvarchar(2000); EXEC rpt.usp_BuildDatasetSelect @RevisionId = @id, @Body = @b OUTPUT, @Error = @e OUTPUT; SELECT COALESCE(@e, @b);";
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.Int) { Value = revision });

        // The line ends are those of the script as it was checked out.
        var text = ((string)(await command.ExecuteScalarAsync())!).ReplaceLineEndings("\n");
        Assert.True(text == expected.ReplaceLineEndings("\n"), $"{code} is built into another text:\n<<<\n{text}\n>>>");
    }

    private static DatasetSourceSpec Source(string alias, string table, ReportDatasetSourceShape shape, Dictionary<string, DatasetMapSpec> map)
        => new(alias, "T", "S", table, shape, null, null, null, null, null, map);

    private static DatasetJoinSpec Permit(string column)
        => new("permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: "AIR"), [new(column, "_EntryId")]);

    private const string Service = """
        SELECT 1 AS _ProjectId, CAST(N'P1' AS nvarchar(64)) AS _ProjectCode, CAST(10 AS bigint) AS _DocumentId, CAST(N'D' AS nvarchar(200)) AS _DocumentKey,
               202601 AS _PeriodKey, CAST(2 AS tinyint) AS _Status, CAST(1 AS bigint) AS _RowId, CAST(N'r' AS nvarchar(100)) AS _RowKey, 1 AS _RowOrdinal,
               CAST(N'1' AS nvarchar(20)) AS _TemplateVersion, CAST(0 AS smallint) AS _SheetCopyOrdinal, CAST(N's' AS nvarchar(4000)) AS _SheetDisplayName,
               CAST(0 AS bit) AS _IsArchived, CAST(0 AS tinyint) AS _WorkflowMode, CAST(0 AS tinyint) AS _RecalculatedAfterSubmission,
        """;

    private const string Views = $"""
        CREATE VIEW rpt.v_T_S_Old AS
        {Service}
               CAST(1 AS decimal(34,16)) AS Vol, CAST(N'x' AS nvarchar(1000)) AS Note, CAST(NULL AS nvarchar(1000)) AS Blank, CAST(5 AS int) AS Unit_Id;
        GO
        CREATE VIEW rpt.v_T_S_New_m AS
        {Service}
               CAST(7 AS tinyint) AS _Month, CAST(N'7.5' AS nvarchar(1000)) AS Volume;
        GO
        CREATE VIEW rpt.v_T_S_Fact_p AS
        {Service}
               CAST(7 AS tinyint) AS _Month, 1 AS Permit_Id, CAST(N'A' AS nvarchar(100)) AS PermitCode, CAST(1 AS decimal(34,16)) AS Value;
        GO
        CREATE VIEW rpt.cs_FLARE AS
        SELECT CAST(N'r1' AS nvarchar(100)) AS _RowKey, 202601 AS _PeriodKey, N'Approved' AS _PeriodStatus, 1 AS _PermitId, CAST(NULL AS int) AS ProjectId,
               CAST(NULL AS nvarchar(64)) AS ProjectCode, CAST(N'F1' AS nvarchar(4000)) AS Source, CAST(1.5 AS decimal(38,12)) AS CO2,
               CAST(NULL AS nvarchar(32)) AS _OutdatedReason;
        GO
        CREATE VIEW rpt.pt_AIR AS
        SELECT 1 AS _EntryId, CAST(N'PA' AS nvarchar(100)) AS _EntryCode, CAST(N'A-1' AS nvarchar(1000)) AS Permit_Number;
        """;
}
