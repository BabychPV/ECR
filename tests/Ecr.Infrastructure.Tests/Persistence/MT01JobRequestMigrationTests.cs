using System.Diagnostics;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// <see cref="MT01JobRequest"/> on a base with old jobs: only what a person has certainly asked for is taken over, a second run changes
/// nothing, the way back leaves the jobs.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class MT01JobRequestMigrationTests(ITestOutputHelper output)
{
    private const int Saves = 50_000;

    // The columns every job has; the rest is null or has a default.
    private const string Insert = """
        INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedByUserId, Payload, FanOutParentJobId)
        """;

    [Fact]
    public async Task Only_what_a_person_asked_for_is_taken_over()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_MT01");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_MT01JobRequest", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();

            await migrator.MigrateAsync(names[index - 1]);
            await RunAsync(fixture.ConnectionString, $$"""
                {{Insert}}
                SELECT v.Id, CONCAT(N'Ecr.Application.Ports.', v.Code), 'Succeeded', 100, '2026-12-01', '2026-12-01', '2026-12-01', v.Author, v.Payload, v.Parent
                  FROM (VALUES
                    (N'export', N'IExcelExportJob', 7, N'not json', NULL),
                    (N'export-system', N'IExcelExportJob', NULL, NULL, NULL),
                    (N'button', N'IRecalculationJob', 7, N'{"screenPeriods":[202601],"triggeredByUserId":7}', NULL),
                    (N'button-of-other', N'IRecalculationJob', 7, N'{"screenPeriods":[202601],"triggeredByUserId":8}', NULL),
                    (N'child', N'IRecalculationJob', 7, N'{"screenPeriods":[202601],"triggeredByUserId":7}', N'button'),
                    (N'header', N'IRecalculationJob', 7, N'{"triggeredByUserId":7}', NULL),
                    (N'broken', N'IRecalculationJob', 7, N'{"screenPeriods":[', NULL),
                    (N'save', N'IFormulaRecalculationJob', 7, N'{"screenPeriods":[1],"triggeredByUserId":7}', NULL)
                  ) AS v (Id, Code, Author, Payload, Parent);
                """);
            await RunAsync(fixture.ConnectionString, $$"""
                WITH n AS (SELECT TOP ({{Saves}}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                {{Insert}}
                SELECT CONCAT(N'many-', i), CASE i % 2 WHEN 0 THEN N'Ecr.Application.Ports.IFormulaRecalculationJob' ELSE N'Ecr.Application.Ports.IRecalculationJob' END,
                       'Succeeded', 100, '2026-12-01', '2026-12-01', '2026-12-01', i % 90, CONCAT(N'{"documentId":', i, N',"periodKey":202601}'), NULL
                  FROM n;
                """);

            var clock = Stopwatch.StartNew();
            await migrator.MigrateAsync(names[index]);
            output.WriteLine($"{Saves} old jobs: the migration took {clock.ElapsedMilliseconds} ms");
            Assert.Equal(["7 button", "7 export"], await RequestsAsync(db));

            Assert.Equal(0, await RunAsync(fixture.ConnectionString, MT01JobRequest.FillSql));
            await RunAsync(fixture.ConnectionString, MT01JobRequest.CreateSql);
            Assert.Equal(["7 button", "7 export"], await RequestsAsync(db));

            await db.JobProgresses.Where(p => p.JobId == "export").ExecuteDeleteAsync();
            var jobs = await db.JobProgresses.CountAsync();
            await migrator.MigrateAsync(names[index - 1]);
            Assert.Null(await db.Database.SqlQueryRaw<int?>("SELECT OBJECT_ID(N'itg.JobRequest', N'U') AS Value").SingleAsync());
            Assert.Equal(jobs, await db.JobProgresses.CountAsync());
            Assert.Equal(0, await FailedIndexesAsync(db));
            await migrator.MigrateAsync(names[index]);
            Assert.Equal(["7 button"], await RequestsAsync(db));
            Assert.Equal(1, await FailedIndexesAsync(db));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<int> RunAsync(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 120;
        return await command.ExecuteNonQueryAsync();
    }

    private static Task<int> FailedIndexesAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sys.indexes WHERE name = N'IX_JobProgress_Own_Failed'").SingleAsync();

    private static async Task<List<string>> RequestsAsync(EcrDbContext db)
        => [.. (await db.JobRequests.AsNoTracking().ToListAsync()).Select(r => $"{r.UserId} {r.JobId}").Order(StringComparer.Ordinal)];
}
