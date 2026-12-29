using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>What <see cref="PagesOf"/> counts, and what it leaves out.</summary>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class PagesOfTests(SqlServerFixture sql, ITestOutputHelper output) : IClassFixture<SqlServerFixture>
{
    private const string Seek = "SELECT COUNT(*) AS Value FROM dbo.PagesOfProof WHERE Id = 7";

    private const string Scan = "SELECT COUNT(*) AS Value FROM dbo.PagesOfProof WHERE LEN(Filler) = 1";

    /// <summary>One call read more, as when its plan had to be compiled again; one that reads more each time is told in full.</summary>
    [Fact]
    public async Task What_one_call_reads_more_is_left_out_and_what_each_call_reads_is_not()
    {
        await using var db = await ArrangeAsync();
        var number = 0;
        var (quiet, _) = await PagesOf.SmallestAsync(db, () => AskAsync(db, Seek));
        foreach (var dearer in new[] { 1, 2, 4 })
        {
            number = 0;
            var (pages, _) = await PagesOf.SmallestAsync(db, async () =>
            {
                if (++number == dearer)
                {
                    await AskAsync(db, Scan);
                }

                return await AskAsync(db, Seek);
            });
            Assert.Equal(quiet, pages);
        }

        var (slow, _) = await PagesOf.SmallestAsync(db, () => AskAsync(db, Scan));
        output.WriteLine($"Pages: a seek {quiet}, a scan {slow}.");
        Assert.InRange(quiet, 1, 5);
        Assert.True(slow >= 1_000, $"{slow} pages");
    }

    /// <summary>The plans are dropped before a call, as the server may do: the number stays that of the call.</summary>
    [Fact]
    public async Task A_dropped_plan_changes_nothing()
    {
        var chain = new TestDocumentBuilder(sql.ConnectionString);
        var document = await chain.BuildAsync();
        await using var db = chain.CreateContext();
        var store = new MethodologyStore(db);
        Task<bool> Ask() => FreshAsync(store, document);
        var (quiet, _) = await PagesOf.SmallestAsync(db, Ask);
        var number = 0;
        var (pages, _) = await PagesOf.SmallestAsync(db, async () =>
        {
            if (++number == 3)
            {
                await using var other = new SqlConnection(sql.ConnectionString);
                await other.OpenAsync();
                await using var command = new SqlCommand("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE", other);
                await command.ExecuteNonQueryAsync();
            }

            return await Ask();
        });

        Assert.Equal(quiet, pages);
    }

    /// <summary>A call that asks the database only once has no smallest number.</summary>
    [Fact]
    public async Task A_call_that_remembers_its_answer_is_refused()
    {
        await using var db = await ArrangeAsync();
        int? known = null;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => PagesOf.SmallestAsync(db, async () => known ??= await AskAsync(db, Scan)));
        Assert.Contains("remembers", error.Message, StringComparison.Ordinal);
    }

    private static async Task<bool> FreshAsync(MethodologyStore store, TestDocument document)
        => (await store.GetCalculationFreshnessAsync(document.DocumentId, document.PeriodKey.Value, [document.TableDefId], CancellationToken.None)).IsStale;

    private static Task<int> AskAsync(EcrDbContext db, string text) => db.Database.SqlQueryRaw<int>(text).SingleAsync();

    /// <summary>A table with a page for each row.</summary>
    private async Task<EcrDbContext> ArrangeAsync()
    {
        var db = sql.CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            """
            IF OBJECT_ID(N'dbo.PagesOfProof') IS NULL
            BEGIN
                CREATE TABLE dbo.PagesOfProof (Id int NOT NULL PRIMARY KEY, Filler char(5000) NOT NULL);
                INSERT INTO dbo.PagesOfProof (Id, Filler)
                SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), 'x' FROM sys.all_columns;
            END
            """);
        return db;
    }
}
