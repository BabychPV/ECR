using Ecr.Api.Startup;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Api.Tests.Startup;

/// <summary>
/// F345: the server answers, but the database cannot be opened yet (error 4060, as after a restart of the server). EF repeats it a few times and then
/// throws its own error; the start has to go on waiting all the same.
/// </summary>
/// <remarks>Mutation: only a bare <c>SqlException</c> is waited for - the context of the application gives up at the first attempt.</remarks>
[Collection("SqlServer")]
public sealed class WaitForDatabaseTests(SqlServerFixture sql)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F345")]
    public async Task The_start_waits_for_a_database_that_cannot_be_opened_yet(bool retries)
    {
        var missing = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = $"EcrTest_missing_{Guid.NewGuid():N}" };
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(
            missing.ConnectionString,
            o =>
            {
                if (retries)
                {
                    o.EnableRetryOnFailure(1, TimeSpan.FromMilliseconds(1), errorNumbersToAdd: null);
                }
            }).Options);
        var pauses = 0;

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => StartupSequence.WaitForDatabaseAsync(
            db,
            NullLogger.Instance,
            _ =>
            {
                pauses++;
                return Task.CompletedTask;
            }));

        Assert.Equal(9, pauses);
        Assert.Equal(4060, Assert.IsType<SqlException>(failure as SqlException ?? failure.InnerException).Number);
    }
}
