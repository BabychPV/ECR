using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The index of <see cref="SR01RunMonthIndex"/>: there, taken back, there again; built also by an edition without <c>ONLINE</c>; and what it costs a run,
/// which is written four times: started, finished, made current, replaced.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class SR01RunMonthIndexMigrationTests(ITestOutputHelper output)
{
    private const string Columns = """
        SELECT CONCAT(k.key_ordinal, ':', COL_NAME(k.object_id, k.column_id)) AS Value
          FROM sys.indexes AS i JOIN sys.index_columns AS k ON k.object_id = i.object_id AND k.index_id = i.index_id
         WHERE i.object_id = OBJECT_ID(N'calc.CalculationRun') AND i.name = N'IX_CalculationRun_Month'
        """;

    private static readonly string[] All = ["0:StartedAt", "0:Status", "1:ProjectId", "2:PeriodKey", "3:DocumentId"];

    [Fact]
    public async Task The_index_comes_and_goes_and_a_run_is_still_cheap_to_write()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_SR01");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_SR01RunMonthIndex", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            Assert.Empty(await FoundAsync(db));

            // Only the values matter here, not what they belong to.
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE calc.CalculationRun NOCHECK CONSTRAINT ALL;
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                SELECT n.i % 7 + 1, 202601 + n.i % 12, n.i, N'Superseded', '2026-01-01', '2026-01-01'
                  FROM (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                """);
            var before = await WriteAsync(db, 30_000);

            const string standardEdition = "2";
            await db.Database.ExecuteSqlRawAsync(SR01RunMonthIndex.CreateSql(standardEdition));
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index]); // What is there stays.
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            await migrator.MigrateAsync(names[index]);
            Assert.Equal(All, await FoundAsync(db));

            var after = await WriteAsync(db, 40_000);
            output.WriteLine($"started, finished, current, replaced: {string.Join(" / ", before)} pages without the index, {string.Join(" / ", after)} with it");
            Assert.All(before.Zip(after), x => Assert.True(x.Second - x.First <= 20, $"{x.First} -> {x.Second} pages"));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    /// <summary>Pages of each of the four statements that write a run.</summary>
    private static async Task<List<long>> WriteAsync(EcrDbContext db, int document)
    {
        var pages = new List<long>();
        foreach (var statement in new[]
        {
            "INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt) VALUES (1, 202601, @d, N'Running', '2026-02-01')",
            "UPDATE calc.CalculationRun SET Status = N'Succeeded', FinishedAt = '2026-02-02' WHERE Id = (SELECT MAX(Id) FROM calc.CalculationRun) - @n",
            "UPDATE calc.CalculationRun SET Status = N'Current' WHERE Id = (SELECT MAX(Id) FROM calc.CalculationRun) - @n",
            "UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = (SELECT MAX(Id) FROM calc.CalculationRun) - @n",
        })
        {
            // A few runs in turn: the smallest number is the one without the compilation.
            var next = -1;
            var (smallest, rows) = await PagesOf.SmallestAsync(db, () =>
            {
                next++;
                return db.Database.ExecuteSqlRawAsync(
                    statement, new Microsoft.Data.SqlClient.SqlParameter("@d", (document + next) * 1L), new Microsoft.Data.SqlClient.SqlParameter("@n", next * 1L));
            });
            Assert.Equal(1, rows);
            pages.Add(smallest);
        }

        return pages;
    }

    private static async Task<List<string>> FoundAsync(EcrDbContext db)
        => [.. (await db.Database.SqlQueryRaw<string>(Columns).ToListAsync()).Order(StringComparer.Ordinal)];
}