using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The way back to the previous release (<c>migration-back.sql</c>) on a database where somebody has run <c>sp_createstats</c>: every column has statistics made
/// by hand, and a column does not go while they are there (Msg 5074).
/// </summary>
/// <remarks>
/// Mutation: take <c>ColumnStatisticsSql.Drop</c> out of the way back of JD01 or PP01 - red. The target is the file the package reads, so a new migration that
/// removes a column on its way back is covered too.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class WayBackWithStatisticsTests
{
    [Fact]
    public async Task Statistics_on_every_column_stop_neither_the_way_back_nor_the_next_update()
    {
        var target = (await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "tools", "previous-release-migration.txt"))).Trim();
        var own = SqlServerFixture.WithOwnDatabase("_wayback");
        await own.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(own.ConnectionString).Options);
            db.Database.SetCommandTimeout(300);
            var all = db.Database.GetMigrations().ToList();
            Assert.Contains(target, all);
            var migrator = db.GetService<IMigrator>();

            await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_createstats;");
            await migrator.MigrateAsync(target);
            Assert.Equal(target, (await db.Database.GetAppliedMigrationsAsync()).Last());

            await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_createstats;");
            await migrator.MigrateAsync();
            Assert.Equal(all[^1], (await db.Database.GetAppliedMigrationsAsync()).Last());
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Ecr.sln was not found above the test assembly.");
    }
}
