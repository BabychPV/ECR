using System.Text.RegularExpressions;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F205: in a database without automatic update of statistics the settings tables keep the statistics of the day they were nearly empty, and the
/// first reads after an update are planned on them. The query is the one of <c>tools/deploy-ecr.ps1</c>, taken from the script.
/// </summary>
[Collection("SqlServer")]
public sealed partial class SettingsStatisticsAfterUpdateTests
{
    private const string OldStatistics = """
        DECLARE @off nvarchar(400) = N'ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' SET AUTO_UPDATE_STATISTICS OFF;';
        EXEC sys.sp_executesql @off;
        INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'F205', N'{"en":"T"}', SYSUTCDATETIME(), 1);
        DECLARE @template int = SCOPE_IDENTITY();
        INSERT INTO cfg.TemplateVersion (TemplateId, [Version], Status, CreatedAt, CreatedByUserId) VALUES (@template, N'0', 0, SYSUTCDATETIME(), 1);
        UPDATE STATISTICS cfg.Template;
        UPDATE STATISTICS cfg.TemplateVersion;
        INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId)
        SELECT TOP (400) CONCAT(N'F205_', ROW_NUMBER() OVER (ORDER BY object_id)), N'{"en":"T"}', SYSUTCDATETIME(), 1 FROM sys.all_objects;
        INSERT INTO cfg.TemplateVersion (TemplateId, [Version], Status, CreatedAt, CreatedByUserId)
        SELECT Id, N'1', 0, SYSUTCDATETIME(), 1 FROM cfg.Template WHERE Code LIKE N'F205[_]%';
        """;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public Task The_settings_tables_are_counted_again()
        => OnOwnDatabaseAsync("_stats", async (connection, _) =>
        {
            var refresh = RefreshQuery();
            Assert.True(await NotCountedAsync(connection, "cfg.Template") >= 400, "the test did not leave old statistics behind");

            var rows = await AnswerAsync(connection, refresh);

            Assert.Contains("done|cfg.Template", rows);
            Assert.Contains("done|cfg.TemplateVersion", rows);
            Assert.All(rows, row => Assert.StartsWith("done|cfg.", row, StringComparison.Ordinal));
            Assert.Equal(0, await NotCountedAsync(connection, "cfg.Template"));
            Assert.Equal(0, await NotCountedAsync(connection, "cfg.TemplateVersion"));
        });

    /// <summary>A trigger of the database refuses one table: it is named with its error, and the others are done.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public Task A_table_that_cannot_be_counted_does_not_keep_the_others_back()
        => OnOwnDatabaseAsync("_statsno", async (connection, _) =>
        {
            var refresh = RefreshQuery();
            await ExecuteAsync(connection, """
                CREATE TRIGGER TR_F205_Refuse ON DATABASE FOR UPDATE_STATISTICS AS
                IF EVENTDATA().value('(/EVENT_INSTANCE/TargetObjectName)[1]', 'sysname') = N'Template'
                   OR EVENTDATA().value('(/EVENT_INSTANCE/ObjectName)[1]', 'sysname') = N'Template'
                    THROW 50001, N'refused by the test', 1;
                """);

            var rows = await AnswerAsync(connection, refresh);

            Assert.Contains("failed|cfg.Template|50001", rows);
            Assert.Contains("done|cfg.TemplateVersion", rows);
            Assert.Equal(0, await NotCountedAsync(connection, "cfg.TemplateVersion"));
        });

    /// <summary>Another session changes a settings table and has not committed: the list of the tables cannot be read, and the answer says why.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public Task A_list_that_cannot_be_read_is_answered_with_its_error()
        => OnOwnDatabaseAsync("_statslock", async (connection, connectionString) =>
        {
            var refresh = RefreshQuery();
            await using var other = new SqlConnection(connectionString);  // an open connection no longer tells its password
            await other.OpenAsync();
            await using var transaction = (SqlTransaction)await other.BeginTransactionAsync();
            await using (var change = other.CreateCommand())
            {
                change.Transaction = transaction;
                change.CommandText = "ALTER TABLE cfg.Template ADD F205 int NULL;";
                await change.ExecuteNonQueryAsync();
            }

            var row = Assert.Single(await AnswerAsync(connection, refresh));

            Assert.StartsWith("failed|cfg.*|1222", row, StringComparison.Ordinal);
        });

    private static async Task OnOwnDatabaseAsync(string suffix, Func<SqlConnection, string, Task> test)
    {
        var database = SqlServerFixture.WithOwnDatabase(suffix);
        await database.InitializeAsync();
        try
        {
            await using var connection = new SqlConnection(database.ConnectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, OldStatistics);
            await test(connection, database.ConnectionString);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    /// <summary>Rows the oldest statistics of the table know nothing of.</summary>
    private static async Task<long> NotCountedAsync(SqlConnection connection, string table)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT SUM(p.rows) FROM sys.partitions AS p WHERE p.object_id = OBJECT_ID(@table) AND p.index_id IN (0, 1))
                 - (SELECT MIN(ISNULL(x.rows, 0)) FROM sys.stats AS s OUTER APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) AS x
                     WHERE s.object_id = OBJECT_ID(@table) AND s.has_filter = 0);
            """;
        command.Parameters.AddWithValue("@table", table);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<List<string>> AnswerAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static string RefreshQuery()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var found = QueryOfTheScript().Match(File.ReadAllText(Path.Combine(directory.FullName, "tools", "deploy-ecr.ps1")));
        Assert.True(found.Success, "deploy-ecr.ps1 leaves the statistics of the settings tables as they were: it has no Get-SettingsStatisticsQuery");
        return found.Groups["sql"].Value;
    }

    [GeneratedRegex(@"function Get-SettingsStatisticsQuery \{\s*return @'\r?\n(?<sql>.*?)\r?\n'@", RegexOptions.Singleline)]
    private static partial Regex QueryOfTheScript();
}
