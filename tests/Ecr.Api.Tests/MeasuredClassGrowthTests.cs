using System.Reflection;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A class that is measured alone in its assembly answers for its own growth of the shared database only.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class MeasuredClassGrowthTests(SqlServerFixture sql)
{
    /// <summary>Growing and shrinking a file waits for the disk, which other test runs use too; the time is not what is checked here.</summary>
    private const int FileWorkSeconds = 300;

    /// <summary>The database grows by more than a test may take while no test is measured; the measured test after it, which writes nothing, stays green.</summary>
    [Fact]
    public async Task What_the_classes_before_it_wrote_is_not_held_against_the_first_test_of_the_class()
    {
        MethodInfo test = typeof(DocumentVersionMigrationTests).GetMethod(nameof(DocumentVersionMigrationTests.Permit_history_and_month_parts_follow_columns_to_target_version))!;
        var attribute = new TrackDatabaseGrowthAttribute();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();

        // A small file is made larger and small again: no space is left behind, and the ceiling of a file stays far.
        const string Resize = """
            DECLARE @file sysname, @mb int, @sql nvarchar(max);
            SELECT TOP (1) @file = name, @mb = size / 128 FROM sys.database_files WHERE type = 0 AND file_id > 1 ORDER BY size, file_id;
            SET @sql = N'ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' MODIFY FILE (NAME = N''' + REPLACE(@file, N'''', N'''''')
                     + N''', SIZE = ' + CAST(@mb + 40 AS nvarchar(10)) + N'MB)';
            EXEC (@sql);
            SELECT @file;
            """;
        await using var grow = new SqlCommand(Resize, connection) { CommandTimeout = FileWorkSeconds };
        attribute.Before(test);
        attribute.After(test);
        var file = (string)(await grow.ExecuteScalarAsync())!;
        try
        {
            attribute.Before(test);
            Assert.Null(Record.Exception(() => attribute.After(test)));
        }
        finally
        {
            const string Shrink = "DECLARE @sql nvarchar(max) = N'DBCC SHRINKFILE (' + QUOTENAME(@file) + N', 8) WITH NO_INFOMSGS'; EXEC (@sql);";
            await using var shrink = new SqlCommand(Shrink, connection) { CommandTimeout = FileWorkSeconds };
            shrink.Parameters.AddWithValue("@file", file);
            await shrink.ExecuteNonQueryAsync();
        }
    }
}
