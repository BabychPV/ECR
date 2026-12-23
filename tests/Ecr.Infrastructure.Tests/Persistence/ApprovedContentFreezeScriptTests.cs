// tests/Ecr.Infrastructure.Tests/Persistence/ApprovedContentFreezeScriptTests.cs
using System.Data;
using Ecr.Domain.Entities.Configuration;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// R4: <c>tools/approved-content/Freeze-ApprovedBindings.sql</c> gives months approved before the update the bindings of today,
/// and only after a list of them has been made.
/// </summary>
/// <remarks>
/// Mutations: commit in the dry run, no check of the token, no <c>ApprovedBindingSetId IS NULL</c>, no check of the archive -
/// each is red here.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class ApprovedContentFreezeScriptTests(SqlServerFixture sql)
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
        var token = Assert.IsType<string>(list.Tables[3].Rows[0]["Token"]);
        Assert.Equal(64, token.Length);
        Assert.Contains(list.Tables[0].AsEnumerable(), r => (int)r["Bindings"] >= 1);

        // The list no longer says what would be written.
        await ExecuteAsync($"UPDATE cfg.CalculationBinding SET OutputCode = N'LATER' WHERE Id = {binding};");
        var stale = await Assert.ThrowsAsync<SqlException>(() => RunAsync("Apply", token));
        Assert.Equal(51904, stale.Number);
        Assert.Equal(0, await FrozenAsync(doc));

        await RunAsync("Apply", (string)(await RunAsync("DryRun", "")).Tables[3].Rows[0]["Token"]);
        Assert.Equal(1, await FrozenAsync(doc));
        Assert.Equal(1, await ScalarAsync($"""
            SELECT COUNT(*) FROM wf.ApprovalState a JOIN cfg.ApprovedBindingSetItem i ON i.SetId = a.ApprovedBindingSetId
             WHERE a.DocumentId = {doc.DocumentId} AND i.BindingId = {binding} AND i.OutputCode = N'LATER'
            """));

        // Nothing is left, and what is frozen stays as it is although the binding goes on changing.
        await ExecuteAsync($"UPDATE cfg.CalculationBinding SET OutputCode = N'AGAIN' WHERE Id = {binding};");
        var rest = await RunAsync("DryRun", "");
        Assert.Equal(0, (int)rest.Tables[3].Rows[0]["Approvals"]);
        await RunAsync("Apply", (string)rest.Tables[3].Rows[0]["Token"]);
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM cfg.ApprovedBindingSetItem WHERE BindingId = {binding} AND OutputCode = N'AGAIN'"));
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
            INSERT INTO arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt)
            SELECT {ArchivedPeriod}, 0, SYSUTCDATETIME() WHERE NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {ArchivedPeriod});
            """);
        try
        {
            var list = await RunAsync("DryRun", "");
            Assert.Contains(list.Tables[1].AsEnumerable(), r => (long)r["DocumentId"] == changed.DocumentId);
            Assert.DoesNotContain(list.Tables[1].AsEnumerable(), r => (long)r["DocumentId"] == archived.DocumentId);
            Assert.Contains(list.Tables[2].AsEnumerable(), r => (string)r["NotTouched"] == "archived");

            await RunAsync("Apply", (string)list.Tables[3].Rows[0]["Token"]);
            Assert.Equal((1, 0), (await FrozenAsync(changed), await FrozenAsync(archived)));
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
        var binding = new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[0], 1, "FIRST", "{}");
        db.CalculationBindings.Add(binding);
        await db.SaveChangesAsync();
        return binding.Id;
    }

    private Task<int> FrozenAsync(TestDocument doc)
        => ScalarAsync($"SELECT COUNT(*) FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId} AND ApprovedBindingSetId IS NOT NULL");

    private async Task<DataSet> RunAsync(string mode, string token)
    {
        var script = (await File.ReadAllTextAsync(Path.Combine(Root(), "tools", "approved-content", "Freeze-ApprovedBindings.sql")))
            .Replace("$(Mode)", mode, StringComparison.Ordinal)
            .Replace("$(Token)", token, StringComparison.Ordinal)
            .Replace("$(AllowLive)", "0", StringComparison.Ordinal);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = script;
        var result = new DataSet();
        using var adapter = new SqlDataAdapter(command);
        adapter.Fill(result);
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
