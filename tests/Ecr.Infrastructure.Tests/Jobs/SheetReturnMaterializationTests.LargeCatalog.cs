using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The return of a sheet in a database with many formulas of other sheets.</summary>
public sealed partial class SheetReturnMaterializationTests
{
    /// <summary>
    /// perf-reopen-year-sheets: which sheets the formulas of the returned sheet read is asked from its own formulas. 20,000 formulas with
    /// 100,000 dependencies of ANOTHER sheet leave it at one seek into <c>cfg.FormulaDependency</c>, and the whole return stays far below what one
    /// pass per sheet over that table costs (measured on a copy of the real data: 11.7 million pages, 48 s, then 8,300 pages, 0.1 s).
    /// </summary>
    /// <remarks>MUTATION: the old statement (this sheet OR a sheet in the subquery over the dependencies) - the ceiling of the return is red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "perf-reopen-year-sheets")]
    public async Task The_return_of_a_sheet_does_not_read_the_formulas_dependencies_of_other_sheets()
    {
        var database = SqlServerFixture.WithOwnDatabase("_yearsheets");
        await database.InitializeAsync();
        try
        {
            var builder = new TestDocumentBuilder(database.ConnectionString);
            var chain = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1);
            await using var db = builder.CreateContext();
            var versionId = await db.SheetDefs.Where(s => s.Id == chain.SheetDefId).Select(s => s.TemplateVersionId).SingleAsync();
            await db.TemplateVersions.Where(v => v.Id == versionId)
                .ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, Ecr.Domain.Enums.TemplateLayout.YearWithMonthColumns));
            var reader = await ReaderSheetAsync(db, versionId, chain);
            var other = await ReaderSheetAsync(db, versionId, chain);
            for (var i = 0; i < 40; i++)
            {
                await ReaderSheetAsync(db, versionId, chain); // more sheets of the version, as a real one has
            }

            var small = await DependencyPagesAsync(database.ConnectionString, reader);
            await db.Database.ExecuteSqlAsync(
                $"""
                 DECLARE @first int = (SELECT MAX(Id) FROM cfg.FormulaDef);
                 INSERT cfg.FormulaDef (TableDefId, Scope, ColumnDefId, RowDefId, Dialect, Expression, EvaluationOrder, IsCrossSheet, IsSnapshot, IsDeleted, AllowManualOverride)
                 SELECT f.TableDefId, f.Scope, f.ColumnDefId, f.RowDefId, f.Dialect, f.Expression, f.EvaluationOrder, f.IsCrossSheet, f.IsSnapshot, f.IsDeleted, f.AllowManualOverride
                   FROM cfg.FormulaDef AS f JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
                  CROSS JOIN (SELECT TOP (20000) 1 AS n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS many
                  WHERE t.SheetDefId = {other};
                 INSERT cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, ColumnDefId, SortOrder)
                 SELECT 0, f.Id, 0, {chain.TableDefId}, {chain.ColumnDefIds[1]}, n.v
                   FROM cfg.FormulaDef AS f CROSS JOIN (VALUES (0), (1), (2), (3), (4)) AS n (v)
                  WHERE f.Id > @first;
                 """);

            var large = await DependencyPagesAsync(database.ConnectionString, reader);
            Assert.Equal([chain.SheetDefId], await YearSharedTables.SheetsReadByAsync(db, reader, CancellationToken.None));
            
            // One formula is one seek: 2 pages while the index is a single page, 7 once it has three levels (the same 7 on a copy of
            // the real data, where the index has 4,000 pages). A pass over this table would be a thousand pages.
            Assert.True(large <= 10, $"Pages of the dependencies for a sheet with one formula: {small} -> {large}.");

            await db.Database.OpenConnectionAsync(); // one session for the whole return
            await ReturnAsync(); // plans and statistics
            var before = await SessionPagesAsync(db);
            await ReturnAsync();
            var pages = await SessionPagesAsync(db) - before;
            Assert.True(pages < 10_000, $"{pages} pages for the return of one sheet.");

            Task ReturnAsync() => new MaterializationScheduler(db, Substitute.For<IBackgroundJobScheduler>())
                .EnqueueAfterSheetReturnAsync(chain.DocumentId, reader, chain.PeriodKey.Value, CancellationToken.None);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    /// <summary>The list equals the plain question over the dependency table, for formulas that count and those that do not.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "perf-reopen-year-sheets")]
    public async Task The_sheets_a_sheet_reads_equal_the_plain_question_over_the_dependencies()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1);
        await using var db = builder.CreateContext();
        var versionId = await db.SheetDefs.Where(s => s.Id == chain.SheetDefId).Select(s => s.TemplateVersionId).SingleAsync();
        var reads = await ReaderSheetAsync(db, versionId, chain);
        var deleted = await ReaderSheetAsync(db, versionId, chain);
        var otherKind = await ReaderSheetAsync(db, versionId, chain);
        await db.FormulaDefs.Where(f => db.TableDefs.Any(t => t.Id == f.TableDefId && t.SheetDefId == deleted))
            .ExecuteUpdateAsync(x => x.SetProperty(f => f.IsDeleted, true));
        await db.FormulaDependencies
            .Where(d => db.FormulaDefs.Any(f => f.Id == d.FormulaDefId && db.TableDefs.Any(t => t.Id == f.TableDefId && t.SheetDefId == otherKind)))
            .ExecuteUpdateAsync(x => x.SetProperty(d => d.DependsOnKind, (byte)1));

        foreach (var (sheet, expected) in new[] { (reads, 1), (deleted, 0), (otherKind, 0), (chain.SheetDefId, 0) })
        {
            var plain = await (
                    from d in db.FormulaDependencies
                    join f in db.FormulaDefs on d.FormulaDefId equals f.Id
                    join reader in db.TableDefs on f.TableDefId equals reader.Id
                    join source in db.TableDefs on d.TableDefId equals source.Id
                    where reader.SheetDefId == sheet && !f.IsDeleted
                          && (d.DependsOnKind == 0 || d.DependsOnKind == 3 || d.DependsOnKind == 5)
                    select source.SheetDefId)
                .Distinct().ToListAsync();
            Assert.Equal(expected, plain.Count);
            Assert.Equal(plain.Order(), (await YearSharedTables.SheetsReadByAsync(db, sheet, CancellationToken.None)).Order());
        }
    }

    /// <summary>Pages of <c>cfg.FormulaDependency</c> the statement reads for one sheet (STATISTICS IO).</summary>
    private static async Task<long> DependencyPagesAsync(string connectionString, int sheet)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET LANGUAGE us_english; SET STATISTICS IO ON;";
            await on.ExecuteNonQueryAsync();
        }

        messages.Clear();
        await using var command = connection.CreateCommand();
        command.CommandText = YearSharedTables.SheetsReadSql;
        command.Parameters.AddWithValue("@sheet", sheet);
        await command.ExecuteNonQueryAsync(); // the messages come only without a reader
        var pages = Regex.Matches(string.Join('\n', messages), @"Table 'FormulaDependency'\. Scan count \d+, logical reads (?<n>\d+)");
        Assert.NotEmpty(pages);
        return pages.Sum(m => long.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture));
    }

    private static async Task<long> SessionPagesAsync(EcrDbContext db)
        => await db.Database
            .SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID")
            .SingleAsync();
}
