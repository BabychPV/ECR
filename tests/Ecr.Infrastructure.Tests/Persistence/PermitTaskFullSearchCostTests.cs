using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F354, a measurement: one search for the permits of all projects against the short look of one reader. A hundred projects, 20,000 documents.</summary>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F354")]
public sealed class PermitTaskFullSearchCostTests(SqlServerFixture sql) : IClassFixture<SqlServerFixture>
{
    private const int Month = 202601;
    private const int Projects = 100;
    private const int RowsOfTable = 100;

    [Theory]
    [InlineData(10, 200)]
    [InlineData(100, 200)]
    [InlineData(1_000, 100)]
    [InlineData(1_000, 1_000)]
    public async Task What_one_search_for_everybody_costs(int permits, int cellsOfPermit)
    {
        var (registry, all) = await ArrangeAsync(permits, permits * cellsOfPermit);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(600);
        await db.Database.OpenConnectionAsync();
        var report = new List<string> { $"{permits} permits, {permits * cellsOfPermit} cells" };
        var store = new PermitTaskStore(db);
        var (today, last) = (new DateOnly(2026, 1, 10), new DateOnly(2026, 2, 9));

        await MeasureAsync("full, documents grouped", () => FullAsync(each: false));
        await MeasureAsync("full, each document", () => FullAsync(each: true));
        await MeasureAsync("first look, all projects", () => store.LookAsync([registry], all, today, last, false, null, CancellationToken.None));
        await MeasureAsync("first look, a project without the permits", () => store.LookAsync([registry], [all[^1]], today, last, false, null, CancellationToken.None));

        Assert.Fail(string.Join('\n', report)); // The runner shows the output of a red test only.

        async Task<PermitTaskPlaces> FullAsync(bool each)
            => new(await store.ListAsync([registry], all, today, last, each, CancellationToken.None), [], []);

        async Task MeasureAsync(string what, Func<Task<PermitTaskPlaces>> search)
        {
            await search(); // Compiles, and fills the memory of the server.
            var before = await SpentAsync();
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            var clock = Stopwatch.StartNew();
            var found = await search();
            clock.Stop();
            allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            var after = await SpentAsync();
            var held = HeldBytes(found);
            report.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"  {what}: CPU {after.Cpu - before.Cpu} ms, {clock.ElapsedMilliseconds} ms, {after.Reads - before.Reads} pages, {found.Places.Count} places, "
                + $"{found.Unfinished.Count} unfinished, {allocated / 1024} KB allocated, {held / 1024} KB held"));
        }

        async Task<Spent> SpentAsync()
            => await db.Database.SqlQuery<Spent>(
                $"SELECT cpu_time AS Cpu, logical_reads AS Reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }

    /// <summary>What the places keep alive, found by a copy of them.</summary>
    private static long HeldBytes(PermitTaskPlaces found)
    {
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var copy = found.Places.Select(p => p with { Number = new string(p.Number.AsSpan()) }).ToList();
        var after = GC.GetTotalMemory(forceFullCollection: true);
        GC.KeepAlive(copy);
        return after - before;
    }

    /// <summary>The cells of the permits stand in documents of 99 projects; the hundredth project has 50 documents without any of them.</summary>
    private async Task<(int Registry, List<int> All)> ArrangeAsync(int permits, int cells)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Month);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(900);
        var code = $"PERMIT{document.DocumentId}";
        const string Name = "{\"en\":\"synthetic\"}";
        await db.Database.ExecuteSqlAsync(
            $"""
             SET XACT_ABORT ON;
             DECLARE @project int = {document.ProjectId}, @columns nvarchar(max), @copy nvarchar(max);
             DELETE FROM doc.CellValue WHERE TableRowId < 0;
             DELETE FROM doc.TableRow WHERE Id < 0;
             DELETE FROM doc.TableInstance WHERE Id < 0;
             DELETE FROM doc.PermitSegment;
             DELETE FROM doc.DocumentHeaderValue;
             DELETE FROM doc.Document WHERE Id < 0;
             CHECKPOINT;

             SELECT @columns = STRING_AGG(CAST(QUOTENAME(name) AS nvarchar(max)), N',') FROM sys.columns
              WHERE object_id = OBJECT_ID(N'doc.Project') AND name NOT IN (N'Id', N'Code') AND is_computed = 0;
             SET @copy = N'INSERT INTO doc.Project (Code, ' + @columns + N') SELECT CONCAT(N''OTHER'', p.Id, N''-'', n.N), ' + @columns
                       + N' FROM doc.Project AS p CROSS JOIN (SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns) AS n WHERE p.Id = @project ORDER BY n.N;';
             EXEC sys.sp_executesql @copy, N'@project int', @project;
             DECLARE @prefix nvarchar(50) = CONCAT(N'OTHER', @project, N'-%');
             SELECT @columns = STRING_AGG(CAST(QUOTENAME(name) AS nvarchar(max)), N',') FROM sys.columns
              WHERE object_id = OBJECT_ID(N'doc.Period') AND name NOT IN (N'Id', N'ProjectId') AND is_computed = 0;
             SET @copy = N'INSERT INTO doc.Period (ProjectId, ' + @columns + N') SELECT o.Other, ' + @columns
                       + N' FROM doc.Period AS p CROSS JOIN (SELECT Id AS Other FROM doc.Project WHERE Code LIKE @prefix) AS o WHERE p.ProjectId = @project;';
             EXEC sys.sp_executesql @copy, N'@project int, @prefix nvarchar(50)', @project, @prefix;

             INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES ({code}, {Name});
             DECLARE @registry int = SCOPE_IDENTITY();
             INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidTo, CreatedAt, CreatedByUserId)
             SELECT @registry, CONCAT(N'P', n.N), {Name}, CASE WHEN n.N <= {permits} THEN '2026-01-20' ELSE '2050-01-01' END, '2026-01-01', 1
               FROM (SELECT TOP ({permits + 300}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns) AS n;
             SELECT CAST(SUBSTRING(Code, 2, 10) AS int) AS N, Id INTO #permit FROM dic.RegistryEntry WHERE RegistryDefId = @registry;
             CREATE UNIQUE CLUSTERED INDEX IX ON #permit (N);
             INSERT INTO cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType) VALUES ({document.TemplateVersionId}, N'PERMIT', {Name}, 1, 0);
             DECLARE @field int = SCOPE_IDENTITY();

             SET IDENTITY_INSERT doc.Document ON;
             INSERT INTO doc.Document (Id, ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             SELECT -n.N, p.Id, CONCAT(N'OTHER', n.N), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
               FROM (SELECT TOP (20050) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
               JOIN (SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) AS K FROM doc.Project WHERE Code LIKE @prefix) AS p
                 ON p.K = CASE WHEN n.N > 20000 THEN 100 ELSE n.N % 99 + 1 END
              CROSS JOIN doc.Document AS d
              WHERE d.Id = {document.DocumentId};
             SET IDENTITY_INSERT doc.Document OFF;

             -- One document in five has a permit that ends soon in its header and in its history.
             INSERT INTO doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId)
             SELECT d.Id, @field, p.Id
               FROM doc.Document AS d
               JOIN #permit AS p ON p.N = CASE WHEN -d.Id % 5 = 0 AND d.Id >= -20000 THEN 1 + -d.Id / 5 % {permits} ELSE {permits} + 1 + -d.Id % 300 END
              WHERE d.Id < 0;
             INSERT INTO doc.PermitSegment (DocumentId, HeaderFieldDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
             SELECT DocumentId, HeaderFieldDefId, '2026-01-01', ValueRegistryEntryId, 1, '2026-01-01' FROM doc.DocumentHeaderValue WHERE DocumentId < 0;

             DECLARE @table int = {document.TableDefId}, @column int = {document.ColumnDefIds[0]};
             INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
             SELECT {Month}, d.Id, d.Id, @table, '2026-01-01', '2026-01-01' FROM doc.Document AS d WHERE d.Id < 0 AND d.Id >= -{cells / RowsOfTable};
             INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
             SELECT i.PeriodKey, (i.Id + 1) * {RowsOfTable} - r.N, i.Id, CONCAT(N'R', r.N), r.N, '2026-01-01'
               FROM doc.TableInstance AS i CROSS JOIN (SELECT TOP ({RowsOfTable}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns) AS r
              WHERE i.Id < 0;
             INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId)
             SELECT r.PeriodKey, r.Id, @column, @table, p.Id FROM doc.TableRow AS r JOIN #permit AS p ON p.N = 1 + -r.Id % {permits} WHERE r.Id < 0;

             -- One row in ten also has a history.
             INSERT INTO doc.PermitSegment (DocumentId, TableDefId, RowKey, ColumnDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
             SELECT r.TableInstanceId, @table, r.RowKey, @column, '2026-01-01', v.ValueRegistryEntryId, 1, '2026-01-01'
               FROM doc.TableRow AS r JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = @column
              WHERE r.Id < 0 AND r.Id % 10 = 0;
             CHECKPOINT;
             EXEC sys.sp_updatestats;
             """);
        var registry = await db.Database.SqlQuery<int>($"SELECT Id AS Value FROM cfg.RegistryDef WHERE Code = {code}").SingleAsync();
        var prefix = $"OTHER{document.ProjectId}-";
        var all = await db.Database.SqlQuery<int>($"SELECT Id AS Value FROM doc.Project WHERE LEFT(Code, LEN({prefix})) = {prefix}").ToListAsync();
        all.Sort();
        Assert.Equal(Projects, all.Count);
        return (registry, all);
    }

    private sealed record Spent(int Cpu, long Reads);
}
