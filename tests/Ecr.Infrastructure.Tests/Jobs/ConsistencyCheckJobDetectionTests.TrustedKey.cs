using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Rows without a table instance (<c>BROKEN_FK</c>): the read is skipped only while a trusted foreign key rules such rows out.
/// </summary>
/// <remarks>The database is shared by the collection: every test sets the state of the key it needs and leaves the key trusted.</remarks>
public sealed partial class ConsistencyCheckJobDetectionTests
{
    private const string InstanceKey = "FK_TableRow_Instance";

    [Theory]
    [InlineData(InstanceKey)]
    [InlineData("FK_Renamed_By_Dba")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    public async Task Trusted_key_rows_without_instance_are_not_read_and_the_rest_is_still_checked(string keyName)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1, ct: CancellationToken.None);
        await InsertOrphanCellAsync(doc, -900_301);
        var staleRowId = -(long)doc.RowIds[0];
        await RunSqlAsync($"""
            INSERT aud.ConsistencyIssue (DetectedAt, Severity, RuleCode, EntityType, EntityId, Message)
            VALUES ('2026-01-05', 3, N'BROKEN_FK', N'doc.TableRow', {staleRowId}, N'old finding');
            """);
        await TrustInstanceKeyAsync();
        if (keyName != InstanceKey)
        {
            await RunSqlAsync($"EXEC sp_rename N'doc.{InstanceKey}', N'{keyName}', N'OBJECT';");
        }

        try
        {
            var recorder = await RunRecordedAsync();

            Assert.Empty(InstanceReads(recorder));

            // The other rules look at the data as before, and a finding of this rule that is no longer true goes away.
            Assert.NotEmpty(recorder.Matching("[doc].[CellValue]"));
            Assert.NotNull(await FindIssueAsync("ORPHANED_CELL", "doc.CellValue", doc.RowIds[0]));
            Assert.Null(await FindIssueAsync("BROKEN_FK", "doc.TableRow", staleRowId));

            // Not read, yet complete: the screen says "guaranteed by the database key", not "not run".
            Assert.Equal((0, true, true), await LastTallyAsync("BROKEN_FK"));
            Assert.Null(await FindIssueAsync("BROKEN_FK", "sys.foreign_keys", 0));
            Assert.Equal((true, false), await CompleteAndSkippedAsync("ORPHANED_CELL"));
        }
        finally
        {
            if (keyName != InstanceKey)
            {
                await RunSqlAsync($"EXEC sp_rename N'doc.{keyName}', N'{InstanceKey}', N'OBJECT';");
            }
        }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("untrusted")]
    [InlineData("missing")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    public async Task Key_that_guarantees_nothing_rows_are_read_and_the_orphan_is_found(string state)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1, ct: CancellationToken.None);
        var orphanRowId = await new BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);

        try
        {
            await RunSqlAsync($"""
                ALTER TABLE doc.TableRow NOCHECK CONSTRAINT {InstanceKey};
                INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
                VALUES ({doc.PeriodKey.Value}, {orphanRowId}, -900302, N'ORPHAN-ROW', 1, SYSUTCDATETIME());
                """);
            if (state == "untrusted")
            {
                await RunSqlAsync($"ALTER TABLE doc.TableRow WITH NOCHECK CHECK CONSTRAINT {InstanceKey};");
            }
            else if (state == "missing")
            {
                await RunSqlAsync($"ALTER TABLE doc.TableRow DROP CONSTRAINT {InstanceKey};");
            }

            var recorder = await RunRecordedAsync();

            Assert.NotEmpty(InstanceReads(recorder));
            Assert.Equal((byte)3, (await FindIssueAsync("BROKEN_FK", "doc.TableRow", orphanRowId))?.Severity);
            Assert.Equal((true, false), await CompleteAndSkippedAsync("BROKEN_FK"));

            // The key itself is a finding too: a person learns why the check reads everything and what repairs it.
            var key = await FindIssueAsync("BROKEN_FK", "sys.foreign_keys", 0);
            Assert.Contains($"consistency.finding.BROKEN_FK_KEY_{state.ToUpperInvariant()}\"", key?.Message ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(state != "missing", key!.Value.Message.Contains(InstanceKey, StringComparison.Ordinal));
        }
        finally
        {
            await RunSqlAsync($"DELETE doc.TableRow WHERE PeriodKey = {doc.PeriodKey.Value} AND Id = {orphanRowId};");
            await TrustInstanceKeyAsync();
        }
    }

    /// <summary>
    /// With a trusted key 5,000 rows more cost no command and no read of the rows against their instances; without the key they do, so the
    /// count below would see it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    [Trait("AC", "AC-P")]
    public async Task Trusted_key_more_rows_cost_no_more_commands_and_no_pages_of_rows()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1, ct: CancellationToken.None);
        await TrustInstanceKeyAsync();
        try
        {
            await RowPagesAsync(); // the first run may write findings of other tests
            var few = await RowPagesAsync();
            await RunSqlAsync($"""
                INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
                SELECT {doc.PeriodKey.Value}, NEXT VALUE FOR doc.TableRowSeq, {doc.TableInstanceId}, CONCAT(N'MANY', n.N), 100 + n.N, SYSUTCDATETIME()
                  FROM (SELECT TOP (5000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS N
                          FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n;
                """);
            await RowPagesAsync();
            var many = await RowPagesAsync();

            Assert.True(few.Commands == many.Commands, $"few rows {few}, 5,000 more {many}");
            Assert.Equal(0, few.InstanceReads);
            Assert.Equal(0, many.InstanceReads);
            Assert.True(many.RowPages <= few.RowPages + 10, $"pages of doc.TableRow: few rows {few}, 5,000 more {many}");

            await RunSqlAsync($"ALTER TABLE doc.TableRow NOCHECK CONSTRAINT {InstanceKey};");
            var read = await RowPagesAsync();
            Assert.True(read.InstanceReads > 0 && read.RowPages > many.RowPages + 10, $"with the key {many}, without it {read}");
        }
        finally
        {
            await RunSqlAsync($"DELETE doc.TableRow WHERE PeriodKey = {doc.PeriodKey.Value} AND TableInstanceId = {doc.TableInstanceId} AND RowKey LIKE N'MANY%';");
            await TrustInstanceKeyAsync();
        }
    }

    /// <summary>One run of the check: its commands, those that read rows against instances, and the pages of <c>doc.TableRow</c>.</summary>
    private async Task<(int Commands, int InstanceReads, long RowPages)> RowPagesAsync()
    {
        var pages = 0L;
        var recorder = new CommandRecorder();
        await using var connection = new SqlConnection(sql.ConnectionString);
        connection.InfoMessage += (_, message) =>
        {
            foreach (System.Text.RegularExpressions.Match read in System.Text.RegularExpressions.Regex.Matches(
                message.Message, "Table 'TableRow'[^\\n]*?logical reads ([0-9]+)"))
            {
                pages += long.Parse(read.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
        };
        await connection.OpenAsync(CancellationToken.None);
        await ExecuteAsync(connection, "SET STATISTICS IO ON;");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connection).AddInterceptors(recorder).Options);
        await new ConsistencyCheckJob(
                db, Substitute.For<IOrphanScanner>(), new TestClock(new DateTime(2026, 2, 1, 13, 0, 0, DateTimeKind.Utc)),
                Substitute.For<IConsistencyMetrics>())
            .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

        return (recorder.Matching(string.Empty).Count, InstanceReads(recorder).Count, pages);
    }

    /// <summary>Only a key on the very columns that the read compares counts; a nullable column is not checked by the server.</summary>
    [Theory]
    [InlineData("doc.TableRow", "doc.TableInstance", "PeriodKey>PeriodKey,TableInstanceId>Id", true)]
    [InlineData("doc.TableRow", "doc.TableInstance", "PeriodKey>PeriodKey,Id>Id", false)]
    [InlineData("doc.TableRow", "doc.TableInstance", "PeriodKey>Id,TableInstanceId>PeriodKey", false)]
    [InlineData("doc.TableInstance", "doc.TableRow", "PeriodKey>PeriodKey,Id>TableInstanceId", false)]
    [InlineData("doc.CellValue", "dic.RegistryEntry", "ValueRegistryEntryId>Id", false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    public async Task Key_counts_only_when_it_covers_the_compared_columns(string child, string parent, string pairs, bool expected)
    {
        await TrustInstanceKeyAsync();
        await using var db = sql.CreateContext();

        var columns = pairs.Split(',').Select(p => p.Split('>')).Select(p => (p[0], p[1])).ToList();
        var (guarantee, name) = await TrustedForeignKey.StateAsync(db, child, parent, columns, CancellationToken.None);
        Assert.Equal(expected ? ForeignKeyGuarantee.Trusted : ForeignKeyGuarantee.Missing, guarantee);
        Assert.Equal(expected ? InstanceKey : null, name);
    }

    /// <summary>Commands of the rule: rows read against their instances.</summary>
    private static List<SeenCommand> InstanceReads(CommandRecorder recorder)
        => [.. recorder.Matching("FROM [doc].[TableRow] AS").Where(c => c.Text.Contains("[doc].[TableInstance]", StringComparison.Ordinal))];

    private async Task<CommandRecorder> RunRecordedAsync()
    {
        var recorder = new CommandRecorder();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .AddInterceptors(recorder)
            .Options);

        // Daytime on purpose: the job itself has no time gate, a run asked for by a person works at any hour.
        await new ConsistencyCheckJob(
                db, Substitute.For<IOrphanScanner>(), new TestClock(new DateTime(2026, 2, 1, 13, 0, 0, DateTimeKind.Utc)),
                Substitute.For<IConsistencyMetrics>())
            .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

        return recorder;
    }

    private async Task<(bool Complete, bool Skipped)> CompleteAndSkippedAsync(string ruleCode)
    {
        var (_, complete, skipped) = await LastTallyAsync(ruleCode);
        return (complete, skipped);
    }

    private async Task<(int Found, bool Complete, bool Skipped)> LastTallyAsync(string ruleCode)
    {
        await using var db = sql.CreateContext();
        var details = await db.MaintenanceRuns.AsNoTracking()
            .Where(r => r.JobCode == ConsistencyCheckJob.Code)
            .OrderByDescending(r => r.Id)
            .Select(r => r.DetailsJson)
            .FirstAsync(CancellationToken.None);
        using var json = JsonDocument.Parse(details!);
        var check = json.RootElement.GetProperty("checks").EnumerateArray()
            .Single(c => c.GetProperty("code").GetString() == ruleCode);
        return (check.GetProperty("found").GetInt32(), check.GetProperty("complete").GetBoolean(), check.GetProperty("skipped").GetBoolean());
    }

    /// <summary>The key as a deployment leaves it: present, enabled, trusted.</summary>
    private Task TrustInstanceKeyAsync() => RunSqlAsync($"""
        EXEC arc.usp_RestoreArchiveConstraints;
        ALTER TABLE doc.TableRow WITH CHECK CHECK CONSTRAINT {InstanceKey};
        """);

    private async Task RunSqlAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        await ExecuteAsync(connection, text);
    }
}
