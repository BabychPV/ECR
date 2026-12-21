// tests/Ecr.Infrastructure.Tests/Jobs/DeployLiveActiveJobsSqlTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-deploy-live-deferred-jobs (21.12): the drain of <c>tools/live/Deploy-Live.ps1</c> (Stop-Worker before WorkerStop,
/// the queue check of Migrate) waits until <c>Get-DeployActiveJobsSql</c> of <c>tools/live/DeployLive-Lib.ps1</c> is 0.
/// A deferred Queued row (AvailableAt ahead - trash purge 30 days, parked 9999-12-31) is never claimed before that moment
/// and must not count; a due Queued row, a Running row and a delayed job must. The DryRun for a062e6ee9 showed 3 deferred
/// ISourceDeletionPurgeJob rows on live: the old text counted them and the real run would have held live down for the
/// DrainSec and failed. The SQL text is read from the lib itself (not copied here) and run on the test database.
/// </summary>
/// <remarks>
/// Mutation proof: put back <c>State IN ('Queued','Running')</c> without the AvailableAt condition - the deferred case
/// goes red (+1). Drop <c>[State] = 'Running' OR</c> - the running case goes red.
/// </remarks>
[Collection("SqlServer")]
public sealed class DeployLiveActiveJobsSqlTests(SqlServerFixture sql)
{
    private const string Code = "Ecr.Test.DeployLiveDrainJob";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Deferred_queued_row_does_not_count_due_queued_and_running_rows_do()
    {
        var text = ActiveJobsSql();

        await using var conn = new SqlConnection(sql.ConnectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();

        // Writers of other test collections wait for this transaction: the counts below differ only by the rows inserted here.
        await ExecAsync(conn, tx, "SELECT TOP (0) 1 FROM itg.JobProgress WITH (TABLOCKX, HOLDLOCK); SELECT TOP (0) 1 FROM itg.PendingDelayedJob WITH (TABLOCKX, HOLDLOCK);");
        var baseline = await CountAsync(conn, tx, text);

        await InsertAsync(conn, tx, "Queued", "DATEADD(day, 27, SYSUTCDATETIME())");
        await InsertAsync(conn, tx, "Queued", "CAST(N'9999-12-31T00:00:00' AS datetime2(3))");
        Assert.Equal(baseline, await CountAsync(conn, tx, text));

        await InsertAsync(conn, tx, "Queued", "DATEADD(second, -5, SYSUTCDATETIME())");
        Assert.Equal(baseline + 1, await CountAsync(conn, tx, text));

        await InsertAsync(conn, tx, "Running", "DATEADD(day, 27, SYSUTCDATETIME())");
        Assert.Equal(baseline + 2, await CountAsync(conn, tx, text));

        await tx.RollbackAsync();
    }

    /// <summary>The one double-quoted string that <c>Get-DeployActiveJobsSql</c> returns.</summary>
    private static string ActiveJobsSql()
    {
        var lib = File.ReadAllText(Path.Combine(RepoRoot(), "tools", "live", "DeployLive-Lib.ps1"));
        var m = Regex.Match(lib, @"function Get-DeployActiveJobsSql \{\s*""(?<sql>[^""]+)""\s*\}");
        Assert.True(m.Success, "tools/live/DeployLive-Lib.ps1: no function Get-DeployActiveJobsSql returning one SQL string");
        var text = m.Groups["sql"].Value;
        Assert.Contains("itg.JobProgress", text, StringComparison.Ordinal);
        Assert.Contains("itg.PendingDelayedJob", text, StringComparison.Ordinal);
        return text;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("Ecr.sln not found above the build folder.");
    }

    private static async Task InsertAsync(SqlConnection conn, SqlTransaction tx, string state, string availableAt) =>
        await ExecAsync(conn, tx, $"""
            INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, Lane, AvailableAt)
            VALUES (N'{Code}-{Guid.NewGuid():N}', N'{Code}', '{state}', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), 'default', {availableAt});
            """);

    private static async Task ExecAsync(SqlConnection conn, SqlTransaction tx, string text)
    {
        await using var cmd = new SqlCommand(text, conn, tx);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> CountAsync(SqlConnection conn, SqlTransaction tx, string text)
    {
        await using var cmd = new SqlCommand(text, conn, tx);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
