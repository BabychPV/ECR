// tests/Ecr.Infrastructure.Tests/Persistence/PermitUsageAfterMoveTests.ForeignRows.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>What the questions about a permit read beside many rows of other documents.</summary>
public sealed partial class PermitUsageAfterMoveTests
{
    /// <summary>
    /// The cells of a permit are found by the permit, and their rows by their keys. While the server took <c>doc.TableRow</c> for a small table, or did not know a
    /// new month yet, it went through the live rows of all documents instead and looked for a cell of each: two pages for every row of the month, in three
    /// commands of one question.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Rows_of_others_cost_nothing_while_the_server_takes_their_table_for_small()
    {
        const int few = 1_000;
        const int many = 20_000;
        const int more = 20; // the history is read whole and its indexes may get one more level
        var world = await CostWorldAsync(1, oldVersions: 3);
        var foreign = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Months[2], columnCount: 1, rowCount: 1);
        try
        {
            var before = await PagesBesideAsync(few);
            var after = await PagesBesideAsync(many);
            var shown = string.Join(Environment.NewLine, before.Zip(after, (b, a) => $"{b.Name}: {b.Pages} pages beside {few} rows of others, {a.Pages} beside {many}"));
            output.WriteLine(shown);
            Assert.True(before.Zip(after).All(q => q.Second.Pages <= q.First.Pages + more), shown);
        }
        finally
        {
            await using (var db = sql.CreateContext())
            {
                db.Database.SetCommandTimeout(300);
                await db.Database.ExecuteSqlAsync($"""
                    DELETE FROM doc.TableRow WHERE PeriodKey = {foreign.PeriodKey.Value} AND TableInstanceId = {foreign.TableInstanceId} AND Id < 0;
                    """);
            }

            await ServerRowCounts.RestoreAsync(sql.ConnectionString, "doc.TableRow");
            await ServerRowCounts.RestoreAsync(sql.ConnectionString, "doc.CellValue");
            await RemoveArchivedAsync(world);
        }

        async Task<List<(string Name, long Pages)>> PagesBesideAsync(int rows)
        {
            await using (var db = sql.CreateContext())
            {
                db.Database.SetCommandTimeout(300);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
                    SELECT {foreign.PeriodKey.Value}, -n.i, {foreign.TableInstanceId}, CONCAT(N'F', n.i), n.i, SYSUTCDATETIME()
                      FROM (SELECT TOP ({rows}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                     WHERE NOT EXISTS (SELECT 1 FROM doc.TableRow AS r WHERE r.PeriodKey = {foreign.PeriodKey.Value} AND r.Id = -n.i);
                    """);

                await SayRowsAreFewAsync(db);
            }

            output.WriteLine($"The dearest steps beside {rows} rows of others:");
            return await PagesOfAsync(Questions(world).Select(q => (q.Name, q.Ask)));
        }
    }

    /// <summary>
    /// The cells of a type are found by the type: those of another type are not followed to their rows. The rows of few cells are sought one by one, and for many
    /// cells the server may read the month once.
    /// </summary>
    [Theory]
    [InlineData(50, false)]
    [InlineData(50, true)]
    [InlineData(12_000, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_cells_of_another_type_are_not_followed_to_their_rows(int own, bool rowsAreSaidToBeFew)
    {
        const int others = 20_000;
        var world = await CostWorldAsync(1, oldVersions: 1);
        var other = await PermitsAsync(1);
        var foreign = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Months[2], columnCount: 1, rowCount: 1);
        try
        {
            await using (var db = sql.CreateContext())
            {
                db.Database.SetCommandTimeout(300);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
                    SELECT {foreign.PeriodKey.Value}, -n.i, {foreign.TableInstanceId}, CONCAT(N'F', n.i), n.i, SYSUTCDATETIME()
                      FROM (SELECT TOP ({own + others}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                    INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, IsCalculated, IsEmpty)
                    SELECT r.PeriodKey, r.Id, {foreign.ColumnDefIds[0]}, {foreign.TableDefId}, CASE WHEN r.Id >= {-own} THEN {world.InCell} ELSE {other.Ids[0]} END, 0, 0
                      FROM doc.TableRow AS r WHERE r.PeriodKey = {foreign.PeriodKey.Value} AND r.TableInstanceId = {foreign.TableInstanceId} AND r.Id < 0;
                    UPDATE STATISTICS doc.TableRow WITH FULLSCAN;
                    UPDATE STATISTICS doc.CellValue WITH FULLSCAN;
                    """);
                if (rowsAreSaidToBeFew)
                {
                    await SayRowsAreFewAsync(db);
                }
            }

            var pages = await PagesOfAsync(Questions(world).Where(q => q.Name.EndsWith("of a type", StringComparison.Ordinal)).Select(q => (q.Name, q.Ask)));
            var shown = string.Join(Environment.NewLine, pages.Select(q => $"{q.Name}: {q.Pages} pages beside {others} cells of another type"));
            output.WriteLine(shown);
            Assert.Equal(2, pages.Count);
            await using (var db = sql.CreateContext())
            {
                var places = (await new PermitStore(db).FindTypePlacesAsync([world.RegistryId], [foreign.ProjectId], default)).Places;
                var place = Assert.Single(places);
                Assert.Equal((foreign.DocumentId, foreign.PeriodKey.Value, foreign.ColumnDefIds[0]), (place.DocumentId, place.PeriodKey, place.ColumnDefId));
            }

            // A search for each cell of another type, or for each of many own cells, is two pages a cell or more; the month read once has tens of rows a page.
            Assert.True(pages.All(q => q.Pages < others / 10), shown);
        }
        finally
        {
            await using (var db = sql.CreateContext())
            {
                db.Database.SetCommandTimeout(300);
                await db.Database.ExecuteSqlAsync($"""
                    DELETE FROM doc.CellValue WHERE PeriodKey = {foreign.PeriodKey.Value} AND TableRowId < 0 AND TableDefId = {foreign.TableDefId};
                    DELETE FROM doc.TableRow WHERE PeriodKey = {foreign.PeriodKey.Value} AND TableInstanceId = {foreign.TableInstanceId} AND Id < 0;
                    """);
            }

            await ServerRowCounts.RestoreAsync(sql.ConnectionString, "doc.TableRow");
            await ServerRowCounts.RestoreAsync(sql.ConnectionString, "doc.CellValue");
            await RemoveArchivedAsync(world);
        }
    }

    /// <summary>Few rows and many permits in cells, as it looks to the server before it counts a table that is being filled.</summary>
    private static Task<int> SayRowsAreFewAsync(EcrDbContext db)
        => db.Database.ExecuteSqlRawAsync("""
            UPDATE STATISTICS doc.TableRow WITH ROWCOUNT = 2, PAGECOUNT = 1;
            UPDATE STATISTICS doc.CellValue IX_CellValue_RegistryEntry WITH ROWCOUNT = 1000000, PAGECOUNT = 5000;
            EXEC sys.sp_recompile N'doc.TableRow';
            EXEC sys.sp_recompile N'doc.CellValue';
            """);

    /// <summary>
    /// Pages of the document tables in each question. From the plans, not from the counter of the session: that one holds the compiling and the table variables
    /// too, up to 1 000 pages either way.
    /// </summary>
    private async Task<List<(string Name, long Pages)>> PagesOfAsync(IEnumerable<(string Name, Func<EcrDbContext, Task> Ask)> questions)
    {
        var pages = new List<(string Name, long Pages)>();
        foreach (var (name, ask) in questions)
        {
            var recorder = new PlanRecorder { IsOn = true };
            await using var db = sql.CreateContext(recorder);
            await ask(db);
            recorder.IsOn = false;
            await db.Database.OpenConnectionAsync();
            var steps = await PlanStep.ReplayAsync((SqlConnection)db.Database.GetDbConnection(), transaction: null, recorder);
            var ofDocuments = steps.Where(s => s.Table is "TableRow" or "TableInstance" or "CellValue" or "Document").ToList();
            output.WriteLine(string.Join(Environment.NewLine, ofDocuments.OrderByDescending(s => s.Pages).Take(3).Select(s => $"{name}: {s}")));
            pages.Add((name, ofDocuments.Sum(s => s.Pages)));
        }

        return pages;
    }
}
