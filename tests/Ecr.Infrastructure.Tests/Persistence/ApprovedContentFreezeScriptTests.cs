// tests/Ecr.Infrastructure.Tests/Persistence/ApprovedContentFreezeScriptTests.cs
using System.Data;
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// R4: <c>tools/approved-content/Freeze-ApprovedBindings.sql</c> gives months approved before the update the bindings of today,
/// and only after a list of them has been made.
/// </summary>
/// <remarks>
/// Mutations: write in the dry run, lock in it, no check of the token, no <c>ApprovedBindingSetId IS NULL</c>, no check of the archive -
/// each is red here.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class ApprovedContentFreezeScriptTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Period = 204701;
    private const int ArchivedPeriod = 204702;

    [Fact]
    public async Task A_dry_run_writes_nothing_and_apply_needs_the_token_of_the_present_list()
    {
        var doc = await ArrangeAsync(Period);
        var binding = await BindAsync(doc);

        var list = await RunAsync("DryRun", "");
        Assert.Equal(0, await FrozenAsync(doc));
        var token = Assert.IsType<string>(list.Tables[^1].Rows[0]["Token"]);
        Assert.Equal(64, token.Length);
        Assert.Contains(list.Tables[0].AsEnumerable(), r => (int)r["Bindings"] >= 1);

        // The list no longer says what would be written.
        await ExecuteAsync($"UPDATE cfg.CalculationBinding SET OutputCode = N'LATER' WHERE Id = {binding};");
        var stale = await Assert.ThrowsAsync<SqlException>(() => RunAsync("Apply", token));
        Assert.Equal(51904, stale.Number);
        Assert.Equal(0, await FrozenAsync(doc));

        await RunAsync("Apply", (string)(await RunAsync("DryRun", "")).Tables[^1].Rows[0]["Token"]);
        Assert.Equal(1, await FrozenAsync(doc));
        Assert.Equal(1, await ScalarAsync($"""
            SELECT COUNT(*) FROM wf.ApprovalState a JOIN cfg.ApprovedBindingSetItem i ON i.SetId = a.ApprovedBindingSetId
             WHERE a.DocumentId = {doc.DocumentId} AND i.BindingId = {binding} AND i.OutputCode = N'LATER'
            """));

        // Nothing is left, and what is frozen stays as it is although the binding goes on changing.
        await ExecuteAsync($"UPDATE cfg.CalculationBinding SET OutputCode = N'AGAIN' WHERE Id = {binding};");
        var rest = await RunAsync("DryRun", "");
        Assert.Equal(0, (int)rest.Tables[^1].Rows[0]["Approvals"]);
        await RunAsync("Apply", (string)rest.Tables[^1].Rows[0]["Token"]);
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM cfg.ApprovedBindingSetItem WHERE BindingId = {binding} AND OutputCode = N'AGAIN'"));
        Assert.Equal(0, await MissingAsync());
    }

    /// <summary>The count of the health page and the list say the same number: it is one rule in two places.</summary>
    [Fact]
    public async Task The_count_of_the_health_page_is_the_number_of_the_list()
    {
        await ArrangeAsync(Period);

        var list = await RunAsync("DryRun", "");

        Assert.True(await MissingAsync() >= 1);
        Assert.Equal((int)list.Tables[^1].Rows[0]["Approvals"], await MissingAsync());
    }

    /// <summary>
    /// The guides deploy into a database called ECR: a name decides nothing. What the database is, is read from its content; what the
    /// person meant - from the parameter.
    /// </summary>
    [Fact]
    public async Task The_script_knows_its_database_by_content_and_the_person_names_it()
    {
        var script = await ScriptAsync("DryRun", "", "another");
        Assert.Equal(51903, (await Assert.ThrowsAsync<SqlException>(() => RunTextAsync(sql.ConnectionString, script))).Number);

        // A database without the update, whatever its name: tempdb has neither the table nor the history.
        var other = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "tempdb" }.ConnectionString;
        var refused = await Assert.ThrowsAsync<SqlException>(async () => await RunTextAsync(other, await ScriptAsync("DryRun", "", "tempdb")));
        Assert.Equal(51902, refused.Number);

        // Without -b sqlcmd runs on past a refusal, into the batch that writes.
        var text = await File.ReadAllTextAsync(ScriptPath);
        Assert.True(text.IndexOf("\n:on error exit", StringComparison.Ordinal) is var stop && stop > 0 && stop < text.IndexOf("THROW 519", StringComparison.Ordinal));
        Assert.DoesNotMatch(@"DB_NAME\(\)\s+(?:NOT\s+)?IN|DB_NAME\(\)\s*(?:=|<>)\s*N'[^$]", text);
    }

    [Fact]
    public async Task The_dry_run_locks_nobody_out()
    {
        var doc = await ArrangeAsync(Period);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;

        // The batches of the list run inside a transaction that stays open: locks it had taken would still be there.
        var script = await ScriptAsync("DryRun", "", connection.Database);
        foreach (var batch in SqlBatches.Split(script))
        {
            command.CommandText = batch;
            await command.ExecuteNonQueryAsync();
        }

        await ExecuteAsync($"SET LOCK_TIMEOUT 2000; UPDATE wf.ApprovalState SET ApprovedAt = ApprovedAt WHERE DocumentId = {doc.DocumentId};");
    }

    [Fact]
    public async Task The_list_names_approvals_with_a_binding_changed_later_and_leaves_archived_months_alone()
    {
        var changed = await ArrangeAsync(Period);
        var binding = await BindAsync(changed);
        await ExecuteAsync($"""
            INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, ChangedByUserId)
            VALUES ('2026-12-20', 0, N'cfg.CalculationBinding', {binding}, 1, N'Update', 1);
            """);
        var archived = await ArrangeAsync(ArchivedPeriod);
        await BindAsync(archived);
        await ExecuteAsync($"""
            DELETE r FROM doc.TableRow r WHERE r.PeriodKey = {ArchivedPeriod} AND r.TableInstanceId = {archived.TableInstanceId};
            DELETE FROM doc.TableInstance WHERE PeriodKey = {ArchivedPeriod} AND Id = {archived.TableInstanceId};
            """);

        // The month has an archive, but this document still lives in the working tables: the archive's copy is not for it.
        var working = await ArrangeAsync(ArchivedPeriod);
        await ExecuteAsync($"""
            INSERT INTO arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt)
            SELECT {ArchivedPeriod}, 0, SYSUTCDATETIME() WHERE NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {ArchivedPeriod});
            """);
        try
        {
            var list = await RunAsync("DryRun", "");
            Assert.Contains(list.Tables[1].AsEnumerable(), r => (long)r["DocumentId"] == changed.DocumentId);
            Assert.DoesNotContain(list.Tables[1].AsEnumerable(), r => (long)r["DocumentId"] == archived.DocumentId);
            Assert.Contains(list.Tables[2].AsEnumerable(), r => (string)r["NotTouched"] == "archived");

            await RunAsync("Apply", (string)list.Tables[^1].Rows[0]["Token"]);
            Assert.Equal((1, 0, 1), (await FrozenAsync(changed), await FrozenAsync(archived), await FrozenAsync(working)));
            Assert.Equal(0, await MissingAsync());
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {ArchivedPeriod};");
        }
    }

    private async Task<TestDocument> ArrangeAsync(int period)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: period, rowCount: 1, ct: CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            VALUES ({doc.DocumentId}, {doc.SheetDefId}, {period}, 2, '2026-12-01');
            """);
        return doc;
    }

    private async Task<int> BindAsync(TestDocument doc)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var binding = new CalculationBinding(
            doc.TableDefId, doc.ColumnDefIds[0], await ApprovedMonths.MethodologyIdAsync(db), "FIRST", "{}");
        db.CalculationBindings.Add(binding);
        await db.SaveChangesAsync();
        return binding.Id;
    }

    private Task<int> FrozenAsync(TestDocument doc)
        => ScalarAsync($"SELECT COUNT(*) FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId} AND ApprovedBindingSetId IS NOT NULL");

    private async Task<int> MissingAsync()
    {
        await using var db = sql.CreateContext();
        return await new ApprovedContentStore(db).CountMissingAsync(CancellationToken.None);
    }

    private static string ScriptPath => Path.Combine(Root(), "tools", "approved-content", "Freeze-ApprovedBindings.sql");

    private static async Task<string> ScriptAsync(string mode, string token, string database)
        => string.Join('\n', (await File.ReadAllLinesAsync(ScriptPath)).Where(l => !l.StartsWith(':')))   // sqlcmd's own lines
            .Replace("$(Mode)", mode, StringComparison.Ordinal)
            .Replace("$(Token)", token, StringComparison.Ordinal)
            .Replace("$(Database)", database, StringComparison.Ordinal);

    private async Task<DataSet> RunAsync(string mode, string token)
        => await RunTextAsync(
            sql.ConnectionString,
            await ScriptAsync(mode, token, new SqlConnectionStringBuilder(sql.ConnectionString).InitialCatalog));

    /// <summary>Batch by batch in one session, as <c>sqlcmd -b</c> does: the first refusal ends the script.</summary>
    private static async Task<DataSet> RunTextAsync(string connectionString, string script)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var result = new DataSet();
        foreach (var batch in SqlBatches.Split(script))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            using var adapter = new SqlDataAdapter(command);
            adapter.Fill(result);
        }

        return result;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<int> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln was not found.");
    }
}
