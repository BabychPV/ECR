using System.Diagnostics;
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F308: the repair of the permit history runs at every start, within the time a command has. Where no divided number lies on another version of the template it
/// goes through the parts once, by the narrow index, and does nothing else for them. A project once moved "from a month" has two versions for good: its parts are
/// gone through twice at every start, and the period of the number is asked for a column and month, not for a document.
/// </summary>
/// <remarks>
/// The number of parts is that of the environment variable ECR_REPAIR_PARTS, 100,000 without it; 1,000,000 is for the test PC. Beside the pages the test says the
/// time.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Finding", "F308")]
public sealed class PermitHistoryRepairCostTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string EmptyJson = "{}";

    private readonly SqlServerFixture _database = SqlServerFixture.WithOwnDatabase("_repaircost");

    /// <inheritdoc />
    public Task InitializeAsync() => _database.InitializeAsync();

    /// <inheritdoc />
    public Task DisposeAsync() => _database.DisposeAsync();

    /// <summary>
    /// The application starts whatever there is to repair: on a base without a divided number, with parts on the only version, and with two versions. The section
    /// takes another way in each, and a failure in any of them is an application that does not start.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_repair_runs_on_a_base_without_parts_and_with_them(int versions)
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        var said = new List<string>();
        connection.InfoMessage += (_, e) => said.Add(e.Message);
        Assert.Equal(0, await NumberAsync(connection, "SELECT COUNT_BIG(*) FROM doc.CellPermitPart;"));
        await RunAsync(connection, Repair());

        var document = await new TestDocumentBuilder(_database.ConnectionString).BuildAsync(202601);
        await RunAsync(connection, World(document, documents: 2, versions, rows: 1));
        Assert.Equal(2 * 12 * 3 * 2, await NumberAsync(connection, "SELECT COUNT_BIG(*) FROM doc.CellPermitPart;"));
        await RunAsync(connection, Repair());

        Assert.Equal(2, said.Count(m => m == "permit-history-repair: 0 rows; left unmatched: 0"));
    }

    private static string Repair()
        => Assert.Single(SqlBatches.Split(SeedScript.ReadEmbedded()), b => b.Contains("PRINT CONCAT(N'permit-history-repair: '", StringComparison.Ordinal));

    /// <summary>One version: once through the parts.</summary>
    /// <remarks>The pages are those over a start without any part, so a second pass is seen with any number of parts.</remarks>
    [Fact]
    public async Task A_start_goes_through_the_parts_once_when_none_is_on_another_version()
    {
        var (pages, index, time) = await MeasureAsync(documents: 1, versions: 1);

        Assert.InRange(pages, 1, (index * 5 / 4) + 100);
        Assert.True(time < TimeSpan.FromSeconds(5), $"{time}");
    }

    /// <summary>Two hundred documents of a project moved from July, divided in every month: nothing to repair, and that at every start.</summary>
    [Fact]
    public async Task A_project_with_two_versions_costs_a_start_two_passes_whatever_its_documents()
    {
        var (pages, index, time) = await MeasureAsync(documents: 200, versions: 2);

        // The two passes; for each of the 36 columns and months the searches of the period; the two hundred documents with their tables. Measured: 3,106 with 732
        // in the index, so about 1,650 beside the passes.
        Assert.InRange(pages, 1, (index * 5 / 2) + 2500);
        Assert.True(time < TimeSpan.FromSeconds(5), $"{time}");
    }

    /// <summary>The second run of the repair, over the second run without a part.</summary>
    private async Task<(long Pages, long Index, TimeSpan Time)> MeasureAsync(int documents, int versions)
    {
        var parts = int.TryParse(Environment.GetEnvironmentVariable("ECR_REPAIR_PARTS"), CultureInfo.InvariantCulture, out var asked) ? asked : 100_000;
        var document = await new TestDocumentBuilder(_database.ConnectionString).BuildAsync(202601);
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        var said = new List<string>();
        connection.InfoMessage += (_, e) => said.Add(e.Message);
        var repair = Repair();
        await SecondRunAsync();
        var (without, _) = await SecondRunAsync();

        await RunAsync(connection, World(document, documents, versions, Math.Max(1, parts / (documents * 12 * 3 * 2))));
        var stored = await NumberAsync(connection, "SELECT COUNT_BIG(*) FROM doc.CellPermitPart;");
        var index = await NumberAsync(connection, """
            SELECT SUM(s.used_page_count) FROM sys.dm_db_partition_stats AS s JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id
             WHERE i.object_id = OBJECT_ID(N'doc.CellPermitPart') AND i.name = N'UQ_CellPermitPart_Cell';
            """);
        await SecondRunAsync(); // the plan is made, the pages are in memory
        said.Clear();

        var (with, time) = await SecondRunAsync();

        output.WriteLine(
            $"{stored} parts, {documents} documents, {versions} versions: {with - without} pages over the {without} without a part, the index has {index}, {time.TotalMilliseconds:0} ms");
        Assert.Contains("permit-history-repair: 0 rows; left unmatched: 0", said);
        return (with - without, index, time);

        async Task<(long Pages, TimeSpan Time)> SecondRunAsync()
        {
            var before = await NumberAsync(connection, "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID;");
            var watch = Stopwatch.StartNew();
            await RunAsync(connection, repair);
            watch.Stop();
            return (await NumberAsync(connection, "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID;") - before, watch.Elapsed);
        }
    }

    /// <summary>
    /// The project of the document with twelve months and so many documents; with two versions, the second holds from July and has the same table. Three columns of
    /// each month and document have numbers divided in two, on the version of the month.
    /// </summary>
    private static string World(TestDocument document, int documents, int versions, int rows)
        => $"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            DECLARE @project int = (SELECT ProjectId FROM doc.Document WHERE Id = {document.DocumentId});
            SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS No INTO #n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
            SELECT @project, 202600 + No, No, DATEFROMPARTS(2026, No, 1), EOMONTH(DATEFROMPARTS(2026, No, 1)), 0, '20260110', '20260110', '20260110', '20260110'
              FROM #n WHERE No BETWEEN 2 AND 12;
            INSERT INTO doc.Document (ProjectId, TemplateId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId)
            SELECT d.ProjectId, d.TemplateId, CONCAT(N'REPAIR', n.No), '20260110', 1, '20260110', 1 FROM doc.Document AS d JOIN #n AS n ON n.No < {documents} WHERE d.Id = {document.DocumentId};

            CREATE TABLE #columns (FromMonth int NOT NULL, ToMonth int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL);
            INSERT INTO #columns (FromMonth, ToMonth, TableDefId, ColumnDefId)
            SELECT TOP (3) 1, {(versions == 1 ? 12 : 6)}, TableDefId, Id FROM cfg.ColumnDef WHERE TableDefId = {document.TableDefId} ORDER BY Id;
            IF {versions} = 2
            BEGIN
                DECLARE @version int, @sheet int, @table int;
                INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId, Layout)
                SELECT TemplateId, N'2', 0, '20260110', 1, Layout FROM cfg.TemplateVersion WHERE Id = {document.TemplateVersionId};
                SET @version = SCOPE_IDENTITY();
                INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) SELECT @version, Code, NameL10n, Ordinal FROM cfg.SheetDef WHERE Id = {document.SheetDefId};
                SET @sheet = SCOPE_IDENTITY();
                INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
                SELECT @sheet, Code, NameL10n, Ordinal, LayoutKind, RowMode FROM cfg.TableDef WHERE Id = {document.TableDefId};
                SET @table = SCOPE_IDENTITY();
                INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType)
                SELECT @table, c.Code, c.HeaderL10n, c.Ordinal, c.DataType FROM cfg.ColumnDef AS c JOIN #columns AS k ON k.ColumnDefId = c.Id;
                INSERT INTO #columns (FromMonth, ToMonth, TableDefId, ColumnDefId) SELECT 7, 12, @table, Id FROM cfg.ColumnDef WHERE TableDefId = @table;
                DELETE FROM doc.ProjectTemplateVersion WHERE ProjectId = @project;
                INSERT INTO doc.ProjectTemplateVersion (ProjectId, TemplateId, FromPeriodKey, TemplateVersionId)
                SELECT @project, v.TemplateId, x.FromKey, v.Id FROM (VALUES (202601, {document.TemplateVersionId}), (202607, @version)) AS x (FromKey, VersionId)
                  JOIN cfg.TemplateVersion AS v ON v.Id = x.VersionId;
            END;

            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'REPAIRCOST', N'{EmptyJson}');
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'A', N'{EmptyJson}', '20260110', 1);
            DECLARE @permit int = SCOPE_IDENTITY();
            INSERT INTO doc.CellPermitPart WITH (TABLOCK) (PeriodKey, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric)
            SELECT 202600 + m.No, d.Id, c.TableDefId, CONCAT(N'X', n.No), c.ColumnDefId, x.PartNo, @permit,
                   DATEFROMPARTS(2026, m.No, x.DayFrom), IIF(x.PartNo = 1, DATEFROMPARTS(2026, m.No, 9), EOMONTH(DATEFROMPARTS(2026, m.No, 1))), 1
              FROM doc.Document AS d
              JOIN #n AS n ON n.No <= {rows}
              JOIN #n AS m ON m.No <= 12
              JOIN #columns AS c ON m.No BETWEEN c.FromMonth AND c.ToMonth
             CROSS JOIN (VALUES (1, 1), (2, 10)) AS x (PartNo, DayFrom)
             WHERE d.ProjectId = @project;
            UPDATE STATISTICS doc.CellPermitPart WITH FULLSCAN;
            DROP TABLE #n; DROP TABLE #columns;
            """;

    private static async Task RunAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 600;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> NumberAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
