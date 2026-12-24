using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// <c>01-filegroups.sql</c> makes all four data files however long their path is, and stops when one is missing.
/// </summary>
/// <remarks>
/// <c>QUOTENAME</c> gives NULL for more than 128 characters, and such a file dropped out of the list without a word: the
/// update stopped much later at "The filegroup DATA_ARCHIVE has no files assigned to it".
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class FilegroupsLongPathTests(SqlServerFixture sql)
{
    private const string NotMadeYet = "WHERE NOT EXISTS (SELECT 1 FROM sys.database_files d WHERE d.name = f.LogicalName)";

    [Fact]
    public async Task All_files_are_made_when_their_path_is_longer_than_128_characters()
        => await WithDatabaseAsync(async connection =>
        {
            // The second run is an update of the same database: it finds everything and changes nothing.
            await RunAsync(connection, Script());
            await RunAsync(connection, Script());

            var files = await FilesAsync(connection);
            Assert.Equal(["Ecr_archive", "Ecr_audit", "Ecr_hot", "Ecr_idx"], files.Select(f => f.Name));
            Assert.All(files, f => Assert.True(f.PathLength > 128, $"{f.Name}: {f.PathLength} characters prove nothing."));
        });

    [Fact]
    public async Task A_file_that_was_not_made_stops_the_script_and_is_named()
        => await WithDatabaseAsync(async connection =>
        {
            var script = Script();
            Assert.Equal(2, script.Split(NotMadeYet).Length);
            var withoutAudit = script.Replace(NotMadeYet, NotMadeYet + " AND f.LogicalName <> N'Ecr_audit'", StringComparison.Ordinal);

            var error = await Assert.ThrowsAsync<SqlException>(() => RunAsync(connection, withoutAudit));

            Assert.Equal(50033, error.Number);
            Assert.Contains("Ecr_audit", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Ecr_hot", error.Message, StringComparison.Ordinal);
            Assert.Matches(@"Folder of the data: \S.*, of the archive: \S", error.Message);
        });

    private static string Script()
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", "01-filegroups.sql"));

    private static async Task<List<(string Name, int PathLength)>> FilesAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, LEN(physical_name) FROM sys.database_files WHERE name LIKE N'Ecr[_]%' ORDER BY name;";
        await using var reader = await command.ExecuteReaderAsync();
        var files = new List<(string, int)>();
        while (await reader.ReadAsync())
        {
            files.Add((reader.GetString(0), reader.GetInt32(1)));
        }

        return files;
    }

    /// <summary>An empty database whose name alone nearly fills the 128 characters, so the folder of the server does not matter.</summary>
    private async Task WithDatabaseAsync(Func<SqlConnection, Task> test)
    {
        var name = $"EcrTest_LongPath_{Guid.NewGuid():N}".PadRight(118, 'x');
        await using var master = new SqlConnection(
            new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString);
        await master.OpenAsync();
        await RunAsync(master, string.Create(
            CultureInfo.InvariantCulture,
            $"CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)} COLLATE Latin1_General_100_CI_AS_SC;"));
        try
        {
            await using var connection = new SqlConnection(
                new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = name, Pooling = false }.ConnectionString);
            await connection.OpenAsync();
            await RunAsync(connection, "EXEC sys.sp_addextendedproperty @name = N'Ecr_SmallFiles', @value = 1;");
            if (TestDatabaseFiles.Resolve() is { Length: > 0 } folder)
            {
                await RunAsync(connection, $"EXEC sys.sp_addextendedproperty @name = N'Ecr_DataPath', @value = N'{folder}';");
            }

            await test(connection);
        }
        finally
        {
            await RunAsync(master, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];");
        }
    }

    private static async Task RunAsync(SqlConnection connection, string script)
    {
        foreach (var batch in SqlBatches.Split(script))
        {
            await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // The script of the product and names of the test.
            command.CommandText = batch;
#pragma warning restore CA2100
            command.CommandTimeout = 300;
            await command.ExecuteNonQueryAsync();
        }
    }
}
