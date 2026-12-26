// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.KeptPrice.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>fx-approved-month-mark: what a kept answer costs in an installation with many templates.</content>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>
    /// The kept answer is asked each time a document with an approved sheet is opened. It looks at the columns of the tables of that sheet, not at
    /// those of 200 other template versions with 100 columns each.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task A_kept_mark_costs_no_more_with_the_templates_of_others()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 3);
        using var cache = new CountingCache();
        await MarkedAsync(world, cache);
        var (_, alone) = await SessionReadsAsync(world, cache);

        long among;
        await AddForeignVersionsAsync(world, versions: 200);
        try
        {
            (_, among) = await SessionReadsAsync(world, cache);
        }
        finally
        {
            await RemoveForeignVersionsAsync(world);
        }

        // The list of template versions itself is read once for the versions without approval: 200 of them are a few pages. Their 20,000 columns are
        // more than 200 pages.
        Assert.True(
            alone > 0 && among <= alone + 20,
            $"pages read for a kept answer: {alone} alone, {among} next to 200 template versions of others with 100 columns each");
    }

    /// <summary>
    /// Every document with an approved sheet asks for the newest record of each month when it is opened. The journal of the months before the first
    /// approval holds nothing the answer is made of, so it isn't opened: that would cost two pages for each month of the document in each month of the journal.
    /// </summary>
    /// <remarks>
    /// An empty month of the journal costs nothing, so there are records in 13 of them. They are rolled back: the journal takes no deletion, and the
    /// other tests that count pages share it.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task The_newest_records_are_not_looked_for_in_the_journal_before_the_first_approval()
    {
        var world = await ArrangeAsync();
        await using var db = world.Builder.CreateContext();
        await using var undone = await db.Database.BeginTransactionAsync();
        Assert.Equal(13, await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
             SELECT DATEADD(month, m.N, '2026-01-15'), {Period(1)}, {world.Doc.DocumentId}, {world.Rows[1]}, N'r', {world.InputColumns[1]}, N'7', N'8', 7, N'Import'
               FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12)) AS m (N)
             """));

        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var approved = await PagesOfNewestAsync(db, world, Now);
        var whole = await PagesOfNewestAsync(db, world, start);

        Assert.True(
            approved > 0 && whole - approved >= 13 * 12,
            $"pages read for the newest records: {approved} since the approval, {whole} with the 13 months of the journal before it");
    }

    /// <summary>Pages of the second reading: the first one also pays for the plan.</summary>
    private static async Task<long> PagesOfNewestAsync(EcrDbContext db, World world, DateTime since)
    {
        async Task<long> SoFarAsync()
            => (await db.Database
                .SqlQueryRaw<long>("SELECT s.logical_reads AS Value FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID")
                .ToListAsync()).Single();

        async Task<long> OneAsync()
        {
            var before = await SoFarAsync();
            await db.Database
                .SqlQueryRaw<string>(
                    ApprovedReadsMark.NewestSql,
                    new SqlParameter("@document", world.Doc.DocumentId),
                    new SqlParameter("@year", Year),
                    new SqlParameter("@last", 12),
                    new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = since })
                .ToListAsync();
            return await SoFarAsync() - before;
        }

        await OneAsync();
        return await OneAsync();
    }

    private static async Task AddForeignVersionsAsync(World world, int versions)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $$"""
             CREATE TABLE #n (N int PRIMARY KEY);
             INSERT #n (N) SELECT TOP ({{versions}}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_columns;
             CREATE TABLE #v (Id int PRIMARY KEY);
             CREATE TABLE #s (Id int PRIMARY KEY);
             CREATE TABLE #t (Id int PRIMARY KEY);
             INSERT cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId, Layout, WorkflowMode)
             OUTPUT inserted.Id INTO #v (Id)
             SELECT v.TemplateId, CONCAT(N'F', n.N), 0, v.CreatedAt, v.CreatedByUserId, v.Layout, v.WorkflowMode
               FROM cfg.TemplateVersion AS v CROSS JOIN #n AS n
              WHERE v.Id = {{world.Doc.TemplateVersionId}};
             INSERT cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal)
             OUTPUT inserted.Id INTO #s (Id)
             SELECT Id, N'F', N'{}', 1 FROM #v;
             INSERT cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
             OUTPUT inserted.Id INTO #t (Id)
             SELECT Id, N'F', N'{}', 1, 0, 0 FROM #s;
             INSERT cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, IsMonthColumn, MonthNumber)
             SELECT t.Id, CONCAT(N'F', c.N), N'{}', c.N, 1, 1, c.N % 12 + 1
               FROM #t AS t CROSS JOIN #n AS c
              WHERE c.N <= 100;
             """);
    }

    /// <summary>The database is shared: the other tests that count pages do not pay for these templates.</summary>
    private static async Task RemoveForeignVersionsAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             DECLARE @v TABLE (Id int PRIMARY KEY);
             INSERT @v (Id)
             SELECT f.Id
               FROM cfg.TemplateVersion AS f
               JOIN cfg.TemplateVersion AS own ON own.TemplateId = f.TemplateId AND own.Id <> f.Id
              WHERE own.Id = {world.Doc.TemplateVersionId} AND f.Version LIKE N'F[0-9]%';
             DELETE c
               FROM cfg.ColumnDef AS c JOIN cfg.TableDef AS t ON t.Id = c.TableDefId JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
              WHERE s.TemplateVersionId IN (SELECT Id FROM @v);
             DELETE t FROM cfg.TableDef AS t JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId WHERE s.TemplateVersionId IN (SELECT Id FROM @v);
             DELETE cfg.SheetDef WHERE TemplateVersionId IN (SELECT Id FROM @v);
             DELETE cfg.TemplateVersion WHERE Id IN (SELECT Id FROM @v);
             """);
    }
}
