using System.Diagnostics;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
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
/// F405: the numbers of <see cref="RG01RegistryRowVersion"/> come to a table with data and a history, go and come again; nothing else is lost, run again
/// nothing changes, and the version of a record is read by seeks.
/// </summary>
/// <remarks>Mutation: leave <c>RowVer</c> out of <c>UQ_RegistryValue</c> - the pages of the version are red; add the column without the check - the second run is red.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class RG01RegistryRowVersionMigrationTests(ITestOutputHelper output)
{
    private const int Entries = 5_000;
    private const int Fields = 20;

    [Fact]
    public async Task The_numbers_come_go_and_come_again_and_the_history_stays()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_RG01");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            db.Database.SetCommandTimeout(300);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_RG01RegistryRowVersion", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();
            Assert.Equal(4, await ColumnsAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            Assert.Equal(0, await ColumnsAsync(db));
            var ids = await SeedAsync(db);
            var data = await DataAsync(db);

            // The way there, with data and a history.
            var (time, log) = (Stopwatch.StartNew(), await LogAsync(db));
            await migrator.MigrateAsync(names[index]);
            output.WriteLine($"{Entries * Fields} values, {Entries} entries: {time.ElapsedMilliseconds} ms, {(await LogAsync(db) - log) / 1024 / 1024} MB of log");
            await AssertThereAsync(db, data);
            Assert.Equal(0, await CountAsync(db, "SELECT COUNT(*) AS Value FROM dic.RegistryValueHistory WHERE RowVer IS NOT NULL"));

            // Run again: no row gets another number and the index is not built again.
            var stamp = await StampAsync(db);
            await db.Database.ExecuteSqlRawAsync(RG01RegistryRowVersion.AddColumnsSql);
            await db.Database.ExecuteSqlRawAsync(RG01RegistryRowVersion.IndexSql(D450DocumentOwnerIndex.EngineEditionExpression, withVersion: true));
            Assert.Equal(stamp, await StampAsync(db));

            // A change of a value moves the version of its record only, and the history keeps the number it had.
            var rows = new RegistryRowsQuery(db);
            var before = await rows.ReadVersionsAsync([ids[0], ids[1]], CancellationToken.None);
            await db.Database.ExecuteSqlAsync($"UPDATE TOP (1) dic.RegistryValue SET ValueNumeric = -1 WHERE RegistryEntryId = {(int)ids[0]}");
            var after = await rows.ReadVersionsAsync([ids[0], ids[1]], CancellationToken.None);
            Assert.True(after[ids[0]].Number > before[ids[0]].Number);
            Assert.Equal(before[ids[1]], after[ids[1]]);
            Assert.Equal(1, await CountAsync(db, "SELECT COUNT(*) AS Value FROM dic.RegistryValueHistory WHERE RowVer IS NOT NULL"));
            data = await DataAsync(db);

            // One statement by seeks, whatever the number of records.
            var (one, _) = await PagesOf.SmallestAsync(db, () => rows.ReadVersionsAsync([ids[7]], CancellationToken.None));
            var (many, _) = await PagesOf.SmallestAsync(db, () => rows.ReadVersionsAsync([.. ids.Take(500)], CancellationToken.None));
            output.WriteLine($"version of 1 record: {one} pages, of 500: {many}");
            Assert.True(one <= 12 && many <= 500 * 8, $"{one} / {many} pages");

            // The way back takes only the numbers, whatever statistics stand on them; an edition without ONLINE builds the same index.
            await db.Database.ExecuteSqlRawAsync("""
                CREATE STATISTICS ST_RG01 ON dic.RegistryEntry (RowVer);
                CREATE STATISTICS ST_RG01 ON dic.RegistryEntryHistory (RowVer);
                CREATE STATISTICS ST_RG01 ON dic.RegistryValue (RowVer);
                CREATE STATISTICS ST_RG01 ON dic.RegistryValueHistory (RowVer);
                """);
            // As an administrator runs it: a script, where the statements share a batch. Run again it changes nothing.
            var back = migrator.GenerateScript(names[index], names[index - 1], MigrationsSqlGenerationOptions.Idempotent);
            for (var run = 0; run < 2; run++)
            {
                await RunAsync(db, back);
                Assert.Equal(0, await ColumnsAsync(db));
                Assert.Equal(data, await DataAsync(db));
                Assert.Equal(names[index - 1], (await db.Database.GetAppliedMigrationsAsync()).Last());
            }

            await db.Database.ExecuteSqlRawAsync(RG01RegistryRowVersion.AddColumnsSql);
            await db.Database.ExecuteSqlRawAsync(RG01RegistryRowVersion.IndexSql("2", withVersion: true));
            await migrator.MigrateAsync(names[index]);
            await AssertThereAsync(db, data);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task RunAsync(EcrDbContext db, string script)
    {
        // One connection for all the parts: the script opens a transaction in one of them and commits it in another.
        await db.Database.OpenConnectionAsync();
        try
        {
            foreach (var part in script.ReplaceLineEndings("\n").Split("\nGO\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = part;
                command.CommandTimeout = 300;
                await command.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task AssertThereAsync(EcrDbContext db, string data)
    {
        Assert.Equal(4, await ColumnsAsync(db));
        Assert.Equal(data, await DataAsync(db));
        Assert.Equal(1, await CountAsync(db, """
            SELECT COUNT(*) AS Value FROM sys.indexes AS i
              JOIN sys.index_columns AS k ON k.object_id = i.object_id AND k.index_id = i.index_id AND k.is_included_column = 1
             WHERE i.object_id = OBJECT_ID(N'dic.RegistryValue') AND i.name = N'UQ_RegistryValue' AND i.is_unique = 1
               AND COL_NAME(k.object_id, k.column_id) = N'RowVer'
            """));
    }

    /// <summary>The column in both tables and in both histories; the tables still keep a history.</summary>
    private static async Task<int> ColumnsAsync(EcrDbContext db)
    {
        Assert.Equal(2, await CountAsync(db, "SELECT COUNT(*) AS Value FROM sys.tables WHERE schema_id = SCHEMA_ID(N'dic') AND name IN (N'RegistryEntry', N'RegistryValue') AND temporal_type = 2"));
        return await CountAsync(db, "SELECT COUNT(*) AS Value FROM sys.columns WHERE name = N'RowVer' AND OBJECT_SCHEMA_NAME(object_id) = N'dic'");
    }

    /// <summary>Everything but the numbers: rows, values and periods of the tables and of their histories.</summary>
    private static async Task<string> DataAsync(EcrDbContext db)
        => (await db.Database.SqlQueryRaw<string>("""
            SELECT CONCAT(
                (SELECT CONCAT(COUNT(*), '/', CHECKSUM_AGG(BINARY_CHECKSUM(Id, Code, PeriodStart, PeriodEnd))) FROM dic.RegistryEntry FOR SYSTEM_TIME ALL), ' ',
                (SELECT CONCAT(COUNT(*), '/', CHECKSUM_AGG(BINARY_CHECKSUM(Id, RegistryEntryId, ValueNumeric, PeriodStart, PeriodEnd)))
                   FROM dic.RegistryValue FOR SYSTEM_TIME ALL)) AS Value
            """).ToListAsync()).Single();

    private static async Task<string> StampAsync(EcrDbContext db)
        => (await db.Database.SqlQueryRaw<string>("""
            SELECT CONCAT(CONVERT(bigint, (SELECT MAX(RowVer) FROM dic.RegistryEntry)), ' ', CONVERT(bigint, (SELECT MAX(RowVer) FROM dic.RegistryValue)), ' ',
                (SELECT MAX(p.partition_id) FROM sys.indexes AS i JOIN sys.partitions AS p ON p.object_id = i.object_id AND p.index_id = i.index_id
                  WHERE i.object_id = OBJECT_ID(N'dic.RegistryValue') AND i.name = N'UQ_RegistryValue')) AS Value
            """).ToListAsync()).Single();

    private static async Task<long> LogAsync(EcrDbContext db)
        => (await db.Database.SqlQueryRaw<long>("""
            SELECT SUM(num_of_bytes_written) AS Value FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL) AS s
              JOIN sys.database_files AS f ON f.file_id = s.file_id WHERE f.type = 1
            """).ToListAsync()).Single();

    private static async Task<int> CountAsync(EcrDbContext db, string text)
        => (await db.Database.SqlQueryRaw<int>(text).ToListAsync()).Single();

    private static async Task<List<long>> SeedAsync(EcrDbContext db)
    {
        var def = new RegistryDef(EcrCode.Create("RG01"), Name("RG01"), isTemporal: false);
        db.RegistryDefs.Add(def);
        await db.SaveChangesAsync();
        db.RegistryFieldDefs.AddRange(Enumerable.Range(1, Fields).Select(i => new RegistryFieldDef(def.Id, EcrCode.Create($"F{i}"), Name($"F{i}"), CellDataType.Decimal, i)));
        db.RegistryEntries.AddRange(Enumerable.Range(1, Entries).Select(i => new RegistryEntry(def.Id, EcrCode.Create($"E{i}"), Name($"E{i}"))));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueNumeric)
            SELECT e.Id, f.Id, e.Id + f.Id FROM dic.RegistryEntry AS e CROSS JOIN cfg.RegistryFieldDef AS f
             WHERE e.RegistryDefId = {def.Id} AND f.RegistryDefId = {def.Id};
            """);

        // A history from before the numbers.
        await Task.Delay(20);
        await db.Database.ExecuteSqlAsync($"UPDATE dic.RegistryValue SET ValueNumeric = ValueNumeric + 1 WHERE RegistryEntryId % 10 = 0;");
        await db.Database.ExecuteSqlAsync($"UPDATE dic.RegistryEntry SET Ordinal = 5 WHERE Id % 10 = 0;");
        return await db.RegistryEntries.Where(e => e.RegistryDefId == def.Id).OrderBy(e => e.Id).Select(e => e.Id).ToListAsync();
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
