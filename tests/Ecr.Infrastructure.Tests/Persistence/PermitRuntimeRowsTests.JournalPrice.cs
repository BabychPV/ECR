// tests/Ecr.Infrastructure.Tests/Persistence/PermitRuntimeRowsTests.JournalPrice.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>I07: a refresh asks the journal who changed its own cells last. What others changed must not make that dearer.</summary>
public sealed partial class PermitRuntimeRowsTests
{
    private const int ForeignRecords = 50_000;

    /// <summary>
    /// Counted in pages of the connection, whole refresh. First with the own records alone, then beside 50,000 of the same document and month in other
    /// tables and of other documents.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I07")]
    public async Task A_refresh_reads_no_more_of_the_journal_when_others_have_changed_much()
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        await using (var db = scene.NewContext())
        {
            await NewStore(db, permits: true).EnsureTableInstancesAsync(scene.DocumentId, January, default);
        }

        var alone = await RefreshPagesAsync(scene);

        // Records nobody owns: ids of rows and documents that do not exist.
        await scene.ExecuteAsync(
            $"""
             INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
             SELECT DATEADD(second, n.N % 80000, '2026-02-18'), {January.Value},
                    CASE WHEN n.N % 5 = 0 THEN 9000000000 + n.N % 50 ELSE {scene.DocumentId} END,
                    9000000000 + n.N, N'other', {scene.Sheet.Doc.ColumnDefIds[1]}, N'1', N'2', 1, N'UserEdit'
               FROM (SELECT TOP ({ForeignRecords}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N
                       FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
             UPDATE STATISTICS aud.CellChange;
             ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;
             """);
        var crowded = await RefreshPagesAsync(scene);

        Assert.True(crowded - alone <= 500, $"{alone} pages alone, {crowded} pages beside {ForeignRecords} records of others");
    }

    private async Task<long> RefreshPagesAsync(Scene scene)
    {
        await using var db = scene.NewContext();
        await db.Database.OpenConnectionAsync();
        var service = NewService(db);
        var view = (await new PermitBindingStore(db).GetAsync(scene.Sheet.Doc.TemplateVersionId, $"B{_tag}", default))!;
        var plan = await service.PlanAsync(view, scene.DocumentId, new DateOnly(2026, 1, 31), default);
        var instanceId = await scene.InstanceIdAsync();
        _ = await service.RefreshAsync(scene.DocumentId, January, instanceId, view, plan, default); // what is read once only

        var before = await PagesAsync();
        _ = await service.RefreshAsync(scene.DocumentId, January, instanceId, view, plan, default);
        return await PagesAsync() - before;

        Task<long> PagesAsync()
            => db.Database.SqlQuery<long>($"SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }
}
