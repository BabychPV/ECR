// tests/Ecr.Infrastructure.Tests/Persistence/ExpressionFeedbackOffTests.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F139: <c>06-rcsi.sql</c> switches <c>CE_FEEDBACK_FOR_EXPRESSIONS</c> off where the server knows it, and only once: each
/// change empties the plan cache of the database.
/// </summary>
/// <remarks>
/// A server before 2025 does not know the setting, so there the first test proves only that the script passes. The second one
/// runs the same script with the name of a setting that every supported test server knows and has on by default, so the
/// branch that changes the value, and the second run that does not, are proven on any server.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class ExpressionFeedbackOffTests(SqlServerFixture sql)
{
    private const string Setting = "CE_FEEDBACK_FOR_EXPRESSIONS";
    private const string StandIn = "BATCH_MODE_ON_ROWSTORE";
    private const string SwitchedOff = ": switched off.";

    [Fact]
    public async Task After_the_deployment_the_setting_is_off_or_unknown_to_the_server()
        => Assert.True(await ValueAsync(sql.ConnectionString, Setting) is null or "0");

    [Theory]
    [InlineData(Setting)]
    [InlineData(StandIn)]
    public async Task The_script_switches_the_setting_off_once_and_leaves_the_others(string setting)
    {
        var script = (await File.ReadAllTextAsync(ScriptPath())).Replace(Setting, setting, StringComparison.Ordinal);

        var name = $"EcrTest_CeFb_{Guid.NewGuid():N}"[..32];
        var master = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString;
        var target = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = name, Pooling = false }.ConnectionString;

        await RunAsync(master, $"CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)};");
        try
        {
            var before = await ValueAsync(target, setting);
            if (setting == StandIn)
            {
                Assert.Equal("1", before);
            }

            var others = await OthersAsync(target, setting);

            var first = await RunAsync(target, script);
            Assert.Equal(before is null ? 0 : 1, first.Count(m => m.EndsWith(SwitchedOff, StringComparison.Ordinal)));
            Assert.Equal(before is null ? null : "0", await ValueAsync(target, setting));

            var second = await RunAsync(target, script);
            Assert.DoesNotContain(second, m => m.EndsWith(SwitchedOff, StringComparison.Ordinal));
            Assert.Equal(before is null ? null : "0", await ValueAsync(target, setting));
            Assert.Equal(others, await OthersAsync(target, setting));
        }
        finally
        {
            await RunAsync(master, $"""
                IF DB_ID(N'{name}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{name}];
                END
                """);
        }
    }

    /// <summary>Runs the batches of a script and returns what it printed.</summary>
    private static async Task<List<string>> RunAsync(string connectionString, string script)
    {
        var printed = new List<string>();
        await using var connection = new SqlConnection(connectionString);
        connection.InfoMessage += (_, e) => printed.AddRange(e.Errors.Cast<SqlError>().Select(m => m.Message));
        await connection.OpenAsync();

        foreach (var batch in SqlBatches.Split(script))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            command.CommandTimeout = 300;
            await command.ExecuteNonQueryAsync();
        }

        return printed;
    }

    /// <summary>Value of the setting as text; <c>null</c> - the server does not know it.</summary>
    private static async Task<string?> ValueAsync(string connectionString, string setting)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CONVERT(nvarchar(60), value) FROM sys.database_scoped_configurations WHERE name = @name;";
        command.Parameters.AddWithValue("@name", setting);
        return await command.ExecuteScalarAsync() as string;
    }

    private static async Task<List<string>> OthersAsync(string connectionString, string setting)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CONCAT(name, N'=', CONVERT(nvarchar(60), value))
            FROM sys.database_scoped_configurations WHERE name <> @name ORDER BY configuration_id;
            """;
        command.Parameters.AddWithValue("@name", setting);

        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }

        Assert.NotEmpty(lines);
        return lines;
    }

    private static string ScriptPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
            {
                return Path.Combine(dir.FullName, "src", "Ecr.Infrastructure", "Persistence", "Sql", "06-rcsi.sql");
            }
        }

        throw new DirectoryNotFoundException("Ecr.sln was not found above the build folder.");
    }
}
