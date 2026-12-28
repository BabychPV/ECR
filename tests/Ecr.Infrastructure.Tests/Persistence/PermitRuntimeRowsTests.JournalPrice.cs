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

    /// <summary>
    /// The statement gives what the plain one without named indexes gives, in both directions, with the archive and without it: entries of the same moment, a
    /// newer one in the archive, of another month, another document, another table and a column of an older version with the same code.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I07")]
    public async Task The_origins_are_those_of_the_plain_statement(bool withArchive)
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        await using var db = scene.NewContext();
        await NewStore(db, permits: true).EnsureTableInstancesAsync(scene.DocumentId, January, default);
        var instanceId = await scene.InstanceIdAsync();
        var (key, limit, fact) = (scene.Sheet.Doc.ColumnDefIds[0], scene.Sheet.Doc.ColumnDefIds[1], scene.Sheet.Doc.ColumnDefIds[2]);
        foreach (var journal in new[] { "aud.CellChange", "arc.AuditCellChange" })
        {
            await scene.ExecuteAsync(
                $"""
                 INSERT INTO {journal} (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                 SELECT DATEADD(minute, (r.Id + n.N) % 3, '2026-02-18T00:0{(journal == "aud.CellChange" ? "0:00" : "1:30")}'),
                        CASE WHEN n.N = 5 THEN {January.Value + 1} ELSE {January.Value} END,
                        CASE WHEN n.N = 6 THEN {scene.DocumentId} + 1000000 ELSE {scene.DocumentId} END,
                        r.Id, r.RowKey, CASE n.N % 3 WHEN 0 THEN {key} WHEN 1 THEN {limit} ELSE {fact} END, N'1', N'2', 1,
                        CONCAT(N'{(journal == "aud.CellChange" ? "Hot" : "Old")}', n.N)
                   FROM doc.TableRow AS r CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8)) AS n (N)
                  WHERE r.PeriodKey = {January.Value}
                    AND r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i
                                               WHERE i.PeriodKey = {January.Value} AND i.DocumentId = {scene.DocumentId});
                 """);
        }

        var asked = await db.Database
            .SqlQueryRaw<string>(Compared(withArchive), Of("@document", scene.DocumentId), Of("@period", January.Value), Of("@instance", instanceId))
            .ToListAsync();
        Assert.True(asked.Count(a => a.StartsWith("same", StringComparison.Ordinal)) >= 6, string.Join("; ", asked));
        Assert.DoesNotContain(asked, a => !a.StartsWith("same", StringComparison.Ordinal));

        static Microsoft.Data.SqlClient.SqlParameter Of(string name, object value) => new(name, value);
    }

    /// <summary>The rows both statements give, and those only one of them gives.</summary>
    private static string Compared(bool withArchive)
    {
        static string From(string journal) => $"SELECT Id, ChangedAt, TableRowId, ColumnDefId, Origin, DocumentId, PeriodKey FROM {journal}";
        var all = withArchive ? $"{From("aud.CellChange")} UNION ALL {From("arc.AuditCellChange")}" : From("aud.CellChange");
        return $"""
            DECLARE @now TABLE (RowId bigint, Code nvarchar(128), Origin nvarchar(32));
            DECLARE @plain TABLE (RowId bigint, Code nvarchar(128), Origin nvarchar(32));
            INSERT INTO @now (RowId, Code, Origin) {PermitBindingService.LastOriginsSql(withArchive)};
            INSERT INTO @plain (RowId, Code, Origin)
            SELECT x.TableRowId, x.Code, x.Origin
              FROM (SELECT c.TableRowId, d.Code, c.Origin,
                           ROW_NUMBER() OVER (PARTITION BY c.TableRowId, d.Code ORDER BY c.ChangedAt DESC, c.Id DESC) AS Rn
                      FROM ({all}) AS c
                      JOIN cfg.ColumnDef AS d ON d.Id = c.ColumnDefId
                     WHERE c.DocumentId = @document AND c.PeriodKey = @period
                       AND c.TableRowId IN (SELECT r.Id FROM doc.TableRow AS r WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance)) AS x
             WHERE x.Rn = 1;
            SELECT CONCAT(N'same ', RowId, N' ', Code, N' ', Origin) AS Value FROM (SELECT * FROM @now INTERSECT SELECT * FROM @plain) AS a
            UNION ALL SELECT CONCAT(N'only now ', RowId, N' ', Code, N' ', Origin) FROM (SELECT * FROM @now EXCEPT SELECT * FROM @plain) AS b
            UNION ALL SELECT CONCAT(N'only plain ', RowId, N' ', Code, N' ', Origin) FROM (SELECT * FROM @plain EXCEPT SELECT * FROM @now) AS c;
            """;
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
