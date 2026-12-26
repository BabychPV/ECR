// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.KeptPrice.cs
using Ecr.TestKit;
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
    [Fact(Skip = "TEMP")]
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
