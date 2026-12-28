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
/// goes through the parts once, by the narrow index, and does nothing else for them.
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

    [Fact]
    public async Task A_start_goes_through_the_parts_once_when_none_is_on_another_version()
    {
        var parts = int.TryParse(Environment.GetEnvironmentVariable("ECR_REPAIR_PARTS"), CultureInfo.InvariantCulture, out var asked) ? asked : 100_000;
        var document = await new TestDocumentBuilder(_database.ConnectionString).BuildAsync(202601);
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        var said = new List<string>();
        connection.InfoMessage += (_, e) => said.Add(e.Message);
        await RunAsync(connection, $"""
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'REPAIRCOST', N'{EmptyJson}');
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'A', N'{EmptyJson}', '20260110', 1);
            DECLARE @permit int = SCOPE_IDENTITY();
            INSERT INTO doc.CellPermitPart WITH (TABLOCK) (PeriodKey, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric)
            SELECT {document.PeriodKey.Value}, {document.DocumentId}, {document.TableDefId}, CONCAT(N'X', n.No), {document.ColumnDefIds[1]}, x.PartNo, @permit, x.DayFrom, x.DayTo, 1
              FROM (SELECT TOP ({parts / 2}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS No FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
             CROSS JOIN (VALUES (1, '20260101', '20260109'), (2, '20260110', '20260131')) AS x (PartNo, DayFrom, DayTo);
            UPDATE STATISTICS doc.CellPermitPart WITH FULLSCAN;
            """);
        var index = await NumberAsync(connection, """
            SELECT SUM(s.used_page_count) FROM sys.dm_db_partition_stats AS s JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id
             WHERE i.object_id = OBJECT_ID(N'doc.CellPermitPart') AND i.name = N'UQ_CellPermitPart_Cell';
            """);
        var repair = Assert.Single(SqlBatches.Split(SeedScript.ReadEmbedded()), b => b.Contains("PRINT CONCAT(N'permit-history-repair: '", StringComparison.Ordinal));
        await RunAsync(connection, repair); // the plan is made, the pages are in memory

        said.Clear();
        var before = await NumberAsync(connection, "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID;");
        var watch = Stopwatch.StartNew();
        await RunAsync(connection, repair);
        watch.Stop();
        var pages = await NumberAsync(connection, "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID;") - before;

        output.WriteLine($"{parts} parts: {pages} pages, the index has {index}, {watch.ElapsedMilliseconds} ms");
        Assert.Contains("permit-history-repair: 0 rows; left unmatched: 0", said);
        Assert.InRange(pages, 1, (index * 5 / 4) + 3000);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"{watch.Elapsed} for {parts} parts");
    }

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
