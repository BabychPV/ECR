using System.Data;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// <see cref="ColumnPathMapper.PairsOfDocument"/> and <see cref="ColumnPathMapper.AnyRename"/> ask each side by its own index: the answers are those of the
/// questions that went through all pairs, and what other projects have renamed costs nothing.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class PairsOfADocumentTests(ITestOutputHelper output)
{
    private const int Project = 7;
    private const int Other = 100;
    private const int OfNoPairs = 8;
    private const int Unknown = 0;
    private const int Foreign = 50_000;

    /// <summary>The pairs as they were asked for before.</summary>
    private const string PairsFromAll = """
        DECLARE @pair TABLE (FromId int NOT NULL, ToId int NOT NULL, IsGlobal bit NOT NULL, PRIMARY KEY (FromId, ToId));
        INSERT INTO @pair (FromId, ToId, IsGlobal)
        SELECT r.FromColumnDefId, r.ToColumnDefId,
               CASE WHEN @projectId IS NOT NULL
                     AND NOT EXISTS (SELECT 1 FROM cfg.ColumnRenameProject AS own
                                      WHERE own.FromColumnDefId = r.FromColumnDefId AND own.ToColumnDefId = r.ToColumnDefId AND own.ProjectId = @projectId)
                    THEN 1 ELSE 0 END
          FROM cfg.ColumnRename AS r
         WHERE (@projectId IS NULL OR r.IsLegacyGlobal = 1
                OR EXISTS (SELECT 1 FROM cfg.ColumnRenameProject AS rp
                            WHERE rp.FromColumnDefId = r.FromColumnDefId AND rp.ToColumnDefId = r.ToColumnDefId AND rp.ProjectId = @projectId));
        """;

    /// <summary>Whether there is any, as it was asked before.</summary>
    private const string AnyFromAll = """
        DECLARE @renamed bit = CASE WHEN EXISTS (SELECT 1 FROM cfg.ColumnRenameProject AS rp WHERE rp.ProjectId = @projectId) THEN 1
                                    WHEN EXISTS (SELECT 1 FROM cfg.ColumnRename AS r WHERE @projectId IS NULL OR r.IsLegacyGlobal = 1) THEN 1 ELSE 0 END;
        """;

    private const string ReadPairs = "\nSELECT FromId, ToId, IsGlobal FROM @pair;";
    private const string ReadAny = "\nSELECT @renamed AS [Value];";

    /// <summary>
    /// The pairs of the project; one that another project has too; an obsolete global one; a global one the project has made itself, which is then its own. Not those
    /// of other projects, nor a line of the project whose pair is not there.
    /// </summary>
    [Fact]
    public async Task The_answers_are_the_same_and_the_pairs_of_other_projects_cost_nothing()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_CR01P");
        await fixture.InitializeAsync();
        try
        {
            var sql = fixture.ConnectionString;
            Assert.False(await AnyAsync(sql, null));

            await ExecuteAsync(sql, """
                INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId) VALUES (11, 12), (13, 14);
                INSERT INTO cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId) VALUES (11, 12, 7), (13, 14, 7), (13, 14, 100), (19, 20, 7);
                """);
            var alone = await PagesAsync<Pair>(sql, ColumnPathMapper.PairsOfDocument + ReadPairs, Project);

            await ExecuteAsync(sql, $"""
                WITH n AS (SELECT TOP ({Foreign}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId) SELECT 1000000 + i, 2000000 + i FROM n;
                INSERT INTO cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId)
                SELECT FromColumnDefId, ToColumnDefId, 100 + FromColumnDefId % 50 FROM cfg.ColumnRename WHERE FromColumnDefId > 1000000;
                """);

            // No global one yet: the old question whether there is any goes to the end of the table.
            Assert.False(await AnyAsync(sql, OfNoPairs));
            var anyBefore = await PagesAsync<bool>(sql, AnyFromAll + ReadAny, OfNoPairs);
            var anyAfter = await PagesAsync<bool>(sql, ColumnPathMapper.AnyRename + ReadAny, OfNoPairs);
            Assert.True(await AnyAsync(sql, null));
            Assert.True(await AnyAsync(sql, Project));

            await ExecuteAsync(sql, """
                INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal) VALUES (15, 16, 1), (17, 18, 1);
                INSERT INTO cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId) VALUES (17, 18, 7);
                """);
            Assert.True(await AnyAsync(sql, OfNoPairs));

            Pair[] ofAll = [new(15, 16, true), new(17, 18, true)];
            Assert.Equal([new(11, 12, false), new(13, 14, false), new(15, 16, true), new(17, 18, false)], await PairsAsync(sql, Project));
            Assert.Equal(ofAll, await PairsAsync(sql, OfNoPairs));
            Assert.Equal(ofAll, await PairsAsync(sql, Unknown));
            Assert.Equal(1 + (Foreign / 50) + ofAll.Length, (await PairsAsync(sql, Other)).Count);
            var all = await PairsAsync(sql, null);
            Assert.Equal(Foreign + 4, all.Count);
            Assert.DoesNotContain(all, p => p.IsGlobal);

            var before = await PagesAsync<Pair>(sql, PairsFromAll + ReadPairs, Project);
            var after = await PagesAsync<Pair>(sql, ColumnPathMapper.PairsOfDocument + ReadPairs, Project);
            output.WriteLine($"{Foreign} pairs of other projects, the pairs of a document: {before} pages before, {after} after ({alone} without the others)");
            output.WriteLine($"{Foreign} pairs of other projects, whether there is any: {anyBefore} pages before, {anyAfter} after");
            Assert.True(before > 100 && after <= alone + 30, $"{before} -> {after} pages, {alone} without the others");
            Assert.True(anyBefore > 100 && anyAfter <= 10, $"{anyBefore} -> {anyAfter} pages");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    /// <summary>The pairs, asked both ways.</summary>
    private static async Task<IReadOnlyList<Pair>> PairsAsync(string sql, int? project)
    {
        var before = Sorted(await AskAsync<Pair>(sql, PairsFromAll + ReadPairs, project));
        var after = Sorted(await AskAsync<Pair>(sql, ColumnPathMapper.PairsOfDocument + ReadPairs, project));
        Assert.Equal(before, after);
        return after;
    }

    private static List<Pair> Sorted(IEnumerable<Pair> rows) => [.. rows.OrderBy(p => p.FromId).ThenBy(p => p.ToId)];

    /// <summary>Whether there is any, asked both ways.</summary>
    private static async Task<bool> AnyAsync(string sql, int? project)
    {
        var before = Assert.Single(await AskAsync<bool>(sql, AnyFromAll + ReadAny, project));
        var after = Assert.Single(await AskAsync<bool>(sql, ColumnPathMapper.AnyRename + ReadAny, project));
        Assert.Equal(before, after);
        return after;
    }

    private static async Task<List<T>> AskAsync<T>(string connectionString, string text, int? project)
    {
        await using var db = Context(connectionString);
        return await RowsAsync<T>(db, text, project);
    }

    private static async Task<long> PagesAsync<T>(string connectionString, string text, int? project)
    {
        await using var db = Context(connectionString);
        return (await PagesOf.SmallestAsync(db, () => RowsAsync<T>(db, text, project))).Pages;
    }

    /// <summary>The project is a variable, as in the command that finds it by the document.</summary>
#pragma warning disable EF1003 // The joined texts are constants of the product and of this test; the project is a parameter.
    private static Task<List<T>> RowsAsync<T>(EcrDbContext db, string text, int? project)
        => db.Database
            .SqlQueryRaw<T>("DECLARE @projectId int = @asked;\n" + text, new SqlParameter("@asked", SqlDbType.Int) { Value = project is { } id ? id : DBNull.Value })
            .ToListAsync();
#pragma warning restore EF1003

    private static EcrDbContext Context(string connectionString)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString).Options);

    private static async Task ExecuteAsync(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Pair(int FromId, int ToId, bool IsGlobal);
}
